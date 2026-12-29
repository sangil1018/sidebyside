using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using SideBySide.Modules.DirectConnect;

namespace SideBySide.Modules.Tests;

/// <summary>Direct Connect 화면의 동작 (창 없이 뷰모델로, 이 PC 안에서만 통신).</summary>
public sealed class DirectConnectViewModelTests
{
    private sealed class Host : IModuleHost
    {
        public DirectConnectSettings Settings { get; set; } = new();

        public List<string> Notices { get; } = [];

        public string ModuleId => "directconnect";

        public Window? Owner => null;

        public string? ActiveFolder => null;

        public IReadOnlyList<string> SelectedPaths => [];

        public void NavigateTo(string path) { }

        public void RefreshFolder(string folder) { }

        public void ShowNotice(string text) => Notices.Add(text);

        public void ShowError(string message) => throw new InvalidOperationException(message);

        public bool Confirm(string message, string title) => false;

        public string? PickFolder(string title, string? initialFolder) => null;

        public IReadOnlyList<string> PickFiles(string title) => [];

        public T LoadData<T>() where T : class, new() => (T)(object)Settings;

        public void SaveData<T>(T data) where T : class => Settings = (DirectConnectSettings)(object)data;

        public Task<ElevatedResult> RunElevatedAsync(string operation, string payloadJson, CancellationToken cancellationToken = default)
            => Task.FromResult(new ElevatedResult(true, null, null));

        public void BringToFront() { }
    }

    private static readonly string Identity = CreateIdentity();

    private static string CreateIdentity()
    {
        using var certificate = LocalSendIdentity.Create();
        return LocalSendIdentity.Save(certificate);
    }

    private static DirectConnectViewModel Create(Host host, string folder)
    {
        host.Settings.SaveFolder = folder;
        host.Settings.LocalSendIdentity ??= Identity;
        return new DirectConnectViewModel(host, Dispatcher.CurrentDispatcher, new DirectConnectOptions
        {
            AllowLoopback = true,
            Discover = false,
            TransferPort = 0,
            LocalSendPort = 0,
            WebPort = 0,
            Addresses = () => [new LanAddress(IPAddress.Loopback, "Wi-Fi", true)],
        });
    }

    /// <summary>앱의 UI 스레드처럼 메시지를 돌리는 STA 스레드에서 실행한다.</summary>
    private static void OnUi(Func<Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    await test();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "UI thread did not finish");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }

        Assert.Fail("Timed out waiting for: " + what);
    }

    private static async Task StartAsync(DirectConnectViewModel vm)
    {
        vm.Start();
        await Until(() => vm.LocalSendPort > 0, "LocalSend server");
    }

    private static LocalSendService Phone(string folder, bool receive = false)
    {
        var phone = new LocalSendService(LocalSendIdentity.Create(), new LocalSendOptions { Port = 0, AllowLoopback = true, Discover = false })
        {
            SelfName = "Galaxy",
            SaveFolder = folder,
            ReceivingEnabled = receive,
        };
        phone.Start();
        return phone;
    }

    private static Peer PeerFor(DirectConnectViewModel vm) =>
        LocalSendService.CreatePeer(vm.LocalSendFingerprint!, "My PC", "desktop", IPAddress.Loopback, vm.LocalSendPort, secure: true);

    [Fact]
    public void Browser_sharing_exchanges_files_and_text_until_it_is_stopped() => OnUi(async () =>
    {
        using var d = new TempDir();
        var host = new Host();
        using var vm = Create(host, d.Dir("in"));
        using var http = new HttpClient();
        vm.Start();
        Assert.False(vm.IsWebSharing);

        vm.StartWebShareCommand.Execute(null);

        Assert.True(vm.IsWebSharing);
        Assert.NotNull(vm.WebQr);
        var url = vm.WebUrl!;
        vm.QueueFiles([d.File("out/photo.jpg", "pic")]);
        vm.OutgoingText = "https://example.com";
        vm.ShowTextOnPageCommand.Execute(null);
        var state = await http.GetStringAsync(url + "state");
        Assert.Contains("photo.jpg", state);
        Assert.Contains("https://example.com", state);
        Assert.Equal(string.Empty, vm.OutgoingText);

        (await http.PostAsync(url + "upload?name=a.txt", new ByteArrayContent("abc"u8.ToArray()))).EnsureSuccessStatusCode();
        (await http.PostAsync(url + "text", new StringContent("hello"))).EnsureSuccessStatusCode();
        await Until(() => vm.ReceivedTexts.Count == 1 && host.Notices.Any(n => n.Contains("a.txt")), "text and notice");
        Assert.Equal("hello", vm.ReceivedTexts[0].Text);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(d.Path, "in", "a.txt")));

        vm.ClearPageTextCommand.Execute(null);
        vm.ClearPendingCommand.Execute(null);
        state = await http.GetStringAsync(url + "state");
        Assert.DoesNotContain("photo.jpg", state);
        Assert.DoesNotContain("example.com", state);

        vm.StopWebShareCommand.Execute(null);
        Assert.False(vm.IsWebSharing);
        Assert.Null(vm.WebQr);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync(url + "state"));

        vm.StartWebShareCommand.Execute(null);
        Assert.NotEqual(new Uri(url).AbsolutePath, new Uri(vm.WebUrl!).AbsolutePath); // 지난 링크는 다시 쓸 수 없다
    });

    [Fact]
    public void Closing_the_tool_ends_the_link_even_when_receiving_continues() => OnUi(async () =>
    {
        using var d = new TempDir();
        using var vm = Create(new Host(), d.Dir("in"));
        vm.BackgroundReceive = true;
        await StartAsync(vm);
        vm.StartWebShareCommand.Execute(null);

        vm.Close();

        Assert.False(vm.IsWebSharing);
        Assert.True(vm.LocalSendPort > 0);
        vm.BackgroundReceive = false;
        vm.Close();
        Assert.Equal(0, vm.LocalSendPort);
    });

    [Fact]
    public void Browser_sharing_explains_when_there_is_no_network() => OnUi(() =>
    {
        using var d = new TempDir();
        using var vm = new DirectConnectViewModel(new Host(), Dispatcher.CurrentDispatcher, new DirectConnectOptions { WebPort = 0, Addresses = () => [] });

        vm.StartWebShareCommand.Execute(null);

        Assert.False(vm.IsWebSharing);
        Assert.False(string.IsNullOrEmpty(vm.WebNote));
        return Task.CompletedTask;
    });

    [Fact]
    public void Localsend_phone_is_asked_about_until_always_accepted() => OnUi(async () =>
    {
        using var d = new TempDir();
        var host = new Host();
        using var vm = Create(host, d.Dir("in"));
        await StartAsync(vm);
        using var phone = Phone(d.Dir("phone"));
        var files = new[] { d.File("p/1.jpg", "1"), d.File("p/2.jpg", "22") };

        var first = phone.SendFilesAsync(PeerFor(vm), files, CancellationToken.None);
        await Until(() => vm.HasRequest, "request");
        Assert.Contains("Galaxy", vm.RequestText);
        Assert.Contains("2", vm.RequestText);
        Assert.True(vm.CanAlwaysAccept);
        vm.AlwaysAcceptCommand.Execute(null);
        await first;
        await Until(() => File.Exists(Path.Combine(d.Path, "in", "2.jpg")) && !vm.HasRequest, "files");

        await phone.SendFilesAsync(PeerFor(vm), [d.File("p/3.jpg", "3")], CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(d.Path, "in", "3.jpg")));
        Assert.Single(host.Settings.TrustedIds);
    });

    [Fact]
    public void Request_disappears_when_the_phone_gives_up() => OnUi(async () =>
    {
        using var d = new TempDir();
        using var vm = Create(new Host(), d.Dir("in"));
        await StartAsync(vm);
        using var phone = Phone(d.Dir("phone"));
        using var cancel = new CancellationTokenSource();

        var send = phone.SendFilesAsync(PeerFor(vm), [d.File("p/1.jpg", "1")], cancel.Token);
        await Until(() => vm.HasRequest, "request");
        cancel.Cancel();

        await Until(() => !vm.HasRequest, "request to go away");
        try { await send; } catch (OperationCanceledException) { }
        Assert.Empty(Directory.GetFiles(Path.Combine(d.Path, "in")));
    });

    [Fact]
    public void Text_goes_to_the_selected_localsend_device_only() => OnUi(async () =>
    {
        using var d = new TempDir();
        using var vm = Create(new Host(), d.Dir("in"));
        await StartAsync(vm);
        using var phone = Phone(d.Dir("phone"), receive: true);
        var got = new List<string>();
        phone.TextReceived += (_, t) => { lock (got) got.Add(t.Text); };

        vm.OutgoingText = "안녕";
        vm.SelectedPeer = new Peer("aaaa1111", "Old app", "android", IPAddress.Loopback, 1, DateTime.UtcNow);
        Assert.False(vm.SendTextCommand.CanExecute(null));

        vm.SelectedPeer = LocalSendService.CreatePeer(phone.SelfFingerprint, "Galaxy", "mobile", IPAddress.Loopback, phone.Port, secure: true);
        Assert.True(vm.SendTextCommand.CanExecute(null));
        await vm.SendTextCommand.ExecuteAsync(null);

        Assert.Equal(["안녕"], got);
        Assert.Equal(string.Empty, vm.OutgoingText);
    });

    [Fact]
    public void Files_go_to_a_localsend_device() => OnUi(async () =>
    {
        using var d = new TempDir();
        using var vm = Create(new Host(), d.Dir("in"));
        await StartAsync(vm);
        using var phone = Phone(d.Dir("phone"), receive: true);
        vm.QueueFiles([d.File("out/a.txt", "alpha")]);
        vm.SelectedPeer = LocalSendService.CreatePeer(phone.SelfFingerprint, "Galaxy", "mobile", IPAddress.Loopback, phone.Port, secure: true);

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal("alpha", File.ReadAllText(Path.Combine(d.Path, "phone", "a.txt")));
        Assert.Empty(vm.PendingFiles);
    });

    [Fact]
    public void Pin_is_asked_and_returned_or_given_up() => OnUi(async () =>
    {
        using var d = new TempDir();
        using var vm = Create(new Host(), d.Path);
        var peer = LocalSendService.CreatePeer("AB", "Galaxy", "mobile", IPAddress.Loopback, 1, secure: true);

        var asked = Task.Run(() => vm.AskPinAsync(peer, CancellationToken.None));
        await Until(() => vm.IsPinAsked, "pin prompt");
        Assert.Contains("Galaxy", vm.PinPrompt);
        vm.Pin = "1234";
        vm.SubmitPinCommand.Execute(null);
        Assert.Equal("1234", await asked);
        Assert.False(vm.IsPinAsked);
        Assert.Equal(string.Empty, vm.Pin);

        asked = Task.Run(() => vm.AskPinAsync(peer, CancellationToken.None));
        await Until(() => vm.IsPinAsked, "second pin prompt");
        vm.CancelPinCommand.Execute(null);
        Assert.Null(await asked);
    });

    [Fact]
    public void Localsend_identity_survives_restarts_and_can_be_turned_off() => OnUi(async () =>
    {
        using var d = new TempDir();
        var host = new Host();
        host.Settings.LocalSendIdentity = "broken";
        string? fingerprint;
        using (var vm = Create(host, d.Path))
        {
            await StartAsync(vm);
            fingerprint = vm.LocalSendFingerprint;
        }

        using var again = Create(host, d.Path);
        await StartAsync(again);
        Assert.Equal(fingerprint, again.LocalSendFingerprint);

        again.LocalSendEnabled = false;
        Assert.Equal(0, again.LocalSendPort);
        Assert.False(host.Settings.LocalSendEnabled);
        again.LocalSendEnabled = true;
        await Until(() => again.LocalSendPort > 0, "server again");

        again.ReceiveEnabled = false;
        Assert.Equal(0, again.LocalSendPort);
    });

    [Fact]
    public void Same_pc_found_both_ways_is_listed_once_as_the_encrypted_one()
    {
        var address = IPAddress.Parse("192.168.0.7");
        var old = new Peer("aaaa1111", "Office PC", "windows", address, 58733, DateTime.UtcNow);
        var other = new Peer("bbbb2222", "Tab", "android", IPAddress.Parse("192.168.0.8"), 58733, DateTime.UtcNow);
        var secure = LocalSendService.CreatePeer("AB", "Office PC", "desktop", address, 53317, secure: true);
        var plain = LocalSendService.CreatePeer("CD", "Tab", "mobile", other.Address, 53317, secure: false);

        var merged = DirectConnectViewModel.Merge([old, other], [secure, plain]);

        Assert.Equal([secure, other, plain], merged.OrderBy(p => Array.IndexOf([secure, other, plain], p)));
        Assert.Equal(3, merged.Count);
    }
}
