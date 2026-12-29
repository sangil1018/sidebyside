using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SideBySide.Core.Localization;

namespace SideBySide.Modules.DirectConnect;

/// <summary>휴대폰 연동: LocalSend 앱과 주고받기, 앱 없이 브라우저로 주고받기, 글·링크.</summary>
public sealed partial class DirectConnectViewModel
{
    private LocalSendService? _localSend;
    private X509Certificate2? _identity;
    private WebShareServer? _web;
    private TaskCompletionSource<string?>? _pinAnswer;
    private bool _startingLocalSend;

    internal int LocalSendPort => _localSend?.Port ?? 0;

    internal string? LocalSendFingerprint => _localSend?.SelfFingerprint;

    // ── LocalSend ───────────────────────────────────────────────

    /// <summary>인증서 준비(처음 한 번은 RSA 키 생성)가 느릴 수 있어 작업자 스레드에서 한다.</summary>
    private async Task StartLocalSendAsync()
    {
        if (_localSend is not null || _startingLocalSend || !LocalSendEnabled) return;
        _startingLocalSend = true;
        try
        {
            if (_identity is null)
            {
                var saved = _settings.LocalSendIdentity;
                var (identity, text) = await Task.Run(() =>
                {
                    if (DirectConnect.LocalSendIdentity.Load(saved) is { } known) return (known, saved);
                    var created = DirectConnect.LocalSendIdentity.Create();
                    return (created, DirectConnect.LocalSendIdentity.Save(created));
                });
                if (_cts.IsCancellationRequested)
                {
                    identity.Dispose();
                    return;
                }

                _identity = identity;
                if (text != saved)
                {
                    _settings.LocalSendIdentity = text;
                    Save();
                }
            }
        }
        finally
        {
            _startingLocalSend = false;
        }

        if (!IsRunning || !LocalSendEnabled) return; // 준비하는 사이 닫거나 껐다
        var service = new LocalSendService(_identity, new LocalSendOptions { Port = _options.LocalSendPort, AllowLoopback = _options.AllowLoopback, Discover = _options.Discover })
        {
            SelfName = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName.Trim(),
            SaveFolder = SaveFolder,
            ReceivingEnabled = ReceiveEnabled,
            Approve = ApproveAsync,
            AskPin = AskPinAsync,
        };
        service.TransferStarted += (_, item) => _dispatcher.BeginInvoke(() => AddTransfer(item));
        service.TextReceived += (_, text) => _dispatcher.BeginInvoke(() => AddText(text));
        service.PeersChanged += (_, _) => _dispatcher.BeginInvoke(RefreshPeers);
        _localSend = service;
        try
        {
            service.Start();
        }
        catch (SocketException ex)
        {
            StopLocalSend();
            Status = L.F("받기 서버를 열지 못했습니다: {0}", ex.Message);
        }
    }

    private void StopLocalSend()
    {
        _localSend?.Dispose();
        _localSend = null;
    }

    private void ApplyLocalSendReceiving()
    {
        if (_localSend is null) return;
        try
        {
            _localSend.ReceivingEnabled = ReceiveEnabled;
            _localSend.ApplyReceiving();
        }
        catch (SocketException ex)
        {
            Status = L.F("받기 서버를 열지 못했습니다: {0}", ex.Message);
        }
    }

    partial void OnLocalSendEnabledChanged(bool value)
    {
        Save();
        if (value)
        {
            if (IsRunning) _ = StartLocalSendAsync();
            return;
        }

        StopLocalSend();
        RefreshPeers();
    }

    // ── PIN ─────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPinAsked))]
    private string _pinPrompt = string.Empty;

    [ObservableProperty]
    private string _pin = string.Empty;

    public bool IsPinAsked => PinPrompt.Length > 0;

    /// <summary>받는 휴대폰에 PIN이 걸려 있을 때 (작업자 스레드에서 호출). 보내기는 한 번에 하나라 겹치지 않는다.</summary>
    internal async Task<string?> AskPinAsync(Peer peer, CancellationToken token)
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _dispatcher.InvokeAsync(() =>
        {
            _pinAnswer = answer;
            Pin = string.Empty;
            PinPrompt = L.F("{0}에 설정된 PIN을 입력하세요.", peer.Name);
            _host.BringToFront();
        });
        await using var gone = token.Register(() => answer.TrySetResult(null));
        await using var stopped = _cts.Token.Register(() => answer.TrySetResult(null));
        var pin = await answer.Task;
        await _dispatcher.InvokeAsync(() =>
        {
            _pinAnswer = null;
            PinPrompt = string.Empty;
            Pin = string.Empty;
        });
        return pin;
    }

    [RelayCommand]
    private void SubmitPin() => _pinAnswer?.TrySetResult(Pin.Trim());

    [RelayCommand]
    private void CancelPin() => _pinAnswer?.TrySetResult(null);

    // ── 글·링크 ─────────────────────────────────────────────────

    public ObservableCollection<IncomingText> ReceivedTexts { get; } = [];

    public bool HasReceivedTexts => ReceivedTexts.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendTextCommand), nameof(ShowTextOnPageCommand))]
    private string _outgoingText = string.Empty;

    private void AddText(IncomingText text)
    {
        ReceivedTexts.Insert(0, text);
        while (ReceivedTexts.Count > MaxTexts) ReceivedTexts.RemoveAt(ReceivedTexts.Count - 1);
        _host.ShowNotice(L.F("{0}에서 글을 받았습니다.", text.SenderName));
    }

    [RelayCommand]
    private void RemoveText(IncomingText? text)
    {
        if (text is not null) ReceivedTexts.Remove(text);
    }

    [RelayCommand]
    private void CopyText(IncomingText? text)
    {
        if (text is not null) Copy(text.Text);
    }

    private void Copy(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true);
            _host.ShowNotice(L.T("클립보드에 복사했습니다."));
        }
        catch (ExternalException ex) // 다른 프로그램이 클립보드를 잡고 있다
        {
            _host.ShowError(ex.Message);
        }
    }

    private bool CanSendText() => SelectedPeer?.Kind == PeerKind.LocalSend && !string.IsNullOrWhiteSpace(OutgoingText);

    [RelayCommand(CanExecute = nameof(CanSendText))]
    private async Task SendText()
    {
        if (SelectedPeer is not { } peer || _localSend is not { } localSend) return;
        var text = OutgoingText;
        try
        {
            var item = await Task.Run(() => localSend.SendTextAsync(peer, text, _cts.Token));
            if (item.State == TransferState.Completed && OutgoingText == text) OutgoingText = string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ── 휴대폰 브라우저 ─────────────────────────────────────────

    public ObservableCollection<LanAddress> WebAddresses { get; } = [];

    public bool HasManyWebAddresses => WebAddresses.Count > 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WebUrl), nameof(WebQr))]
    private LanAddress? _webAddress;

    [ObservableProperty]
    private string _webNote = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPageText), nameof(PageTextLabel))]
    private string _pageText = string.Empty;

    public bool IsWebSharing => _web is not null;

    public string? WebUrl => _web is { } web && WebAddress is { } a ? web.UrlFor(a.Address).ToString() : null;

    public ImageSource? WebQr => WebUrl is { } url ? QrImage.Create(url) : null;

    public bool HasPageText => PageText.Length > 0;

    public string PageTextLabel => HasPageText ? L.F("페이지에 표시 중: {0}", LocalSendService.TextLabel(PageText)) : string.Empty;

    [RelayCommand]
    private void StartWebShare()
    {
        if (_web is not null) return;
        WebNote = string.Empty;
        RefreshWebAddresses();
        if (WebAddresses.Count == 0)
        {
            WebNote = L.T("연결된 네트워크가 없습니다. 휴대폰과 같은 Wi-Fi에 연결하거나 이 PC의 모바일 핫스팟을 켜세요.");
            return;
        }

        var web = new WebShareServer(_options.WebPort, _options.AllowLoopback)
        {
            SelfName = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName.Trim(),
            SaveFolder = SaveFolder,
        };
        web.TransferStarted += (_, item) => _dispatcher.BeginInvoke(() => AddTransfer(item));
        web.TextReceived += (_, text) => _dispatcher.BeginInvoke(() => AddText(text));
        web.SetFiles(PendingFiles.ToList());
        try
        {
            web.Start();
        }
        catch (SocketException ex)
        {
            web.Dispose();
            WebNote = L.F("받기 서버를 열지 못했습니다: {0}", ex.Message);
            return;
        }

        _web = web;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NotifyWebShare();
    }

    [RelayCommand]
    public void StopWebShare()
    {
        if (_web is null) return;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _web.Dispose();
        _web = null;
        PageText = string.Empty;
        NotifyWebShare();
    }

    private void NotifyWebShare()
    {
        OnPropertyChanged(nameof(IsWebSharing));
        OnPropertyChanged(nameof(WebUrl));
        OnPropertyChanged(nameof(WebQr));
        ShowTextOnPageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>공유 중에 핫스팟을 켜거나 Wi-Fi를 바꾸면 주소가 달라진다.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(() =>
    {
        if (_web is not null) RefreshWebAddresses();
    });

    private void RefreshWebAddresses()
    {
        var selected = WebAddress;
        var found = _options.Addresses();
        if (found.SequenceEqual(WebAddresses)) return;
        WebAddresses.Clear();
        foreach (var a in found) WebAddresses.Add(a);
        WebAddress = found.FirstOrDefault(a => a.Equals(selected)) ?? found.FirstOrDefault();
        OnPropertyChanged(nameof(HasManyWebAddresses));
    }

    [RelayCommand]
    private void CopyWebUrl()
    {
        if (WebUrl is { } url) Copy(url);
    }

    private bool CanShowTextOnPage() => _web is not null && !string.IsNullOrWhiteSpace(OutgoingText);

    [RelayCommand(CanExecute = nameof(CanShowTextOnPage))]
    private void ShowTextOnPage()
    {
        PageText = OutgoingText;
        _web?.SetText(PageText);
        OutgoingText = string.Empty;
    }

    [RelayCommand]
    private void ClearPageText()
    {
        PageText = string.Empty;
        _web?.SetText(string.Empty);
    }
}
