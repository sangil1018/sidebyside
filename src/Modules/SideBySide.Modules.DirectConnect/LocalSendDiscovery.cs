using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace SideBySide.Modules.DirectConnect;

/// <summary>
/// LocalSend 기기 찾기. UDP 멀티캐스트(224.0.0.167:53317)로 이 PC를 알리고, 알림을 들으면 HTTPS로 되걸어 확인한다.
/// 공유기가 멀티캐스트를 막는 곳을 위해, 아무도 안 보이거나 새로 고치면 같은 /24 주소를 직접 훑는다 (공식 앱과 같은 순서).
/// UDP 내용은 누구나 꾸밀 수 있으므로, 목록에는 직접 연결해 확인한 기기만 넣는다.
/// </summary>
internal sealed class LocalSendDiscovery : IDisposable
{
    public const int DefaultPort = 53317;
    public static readonly IPAddress Group = IPAddress.Parse("224.0.0.167");
    private const int MaxPeers = 256;
    private const int ScanConcurrency = 50;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecheckAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(50);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

    private readonly X509Certificate2 _identity;
    private readonly bool _allowLoopback;
    private readonly Func<LocalSendMessages.Device> _self;
    private readonly Func<bool> _visible;
    private readonly string _selfFingerprint;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Peer> _peers = [];
    private readonly HashSet<string> _probing = [];
    private readonly HashSet<IPAddress> _joined = [];
    private Socket? _listener;
    private int _scanning;

    /// <param name="visible">이 PC를 알려도 되는지 (받기가 켜져 있을 때만).</param>
    public LocalSendDiscovery(X509Certificate2 identity, bool allowLoopback, Func<LocalSendMessages.Device> self, Func<bool> visible)
    {
        _identity = identity;
        _allowLoopback = allowLoopback;
        _self = self;
        _visible = visible;
        _selfFingerprint = LocalSendIdentity.Fingerprint(identity);
    }

    public event EventHandler? PeersChanged;

    public IReadOnlyList<Peer> Peers
    {
        get
        {
            lock (_gate) return _peers.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    public void Start()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); // 같은 PC의 LocalSend 앱과 함께 듣는다
            socket.Bind(new IPEndPoint(IPAddress.Any, DefaultPort));
            _listener = socket;
            _ = ReceiveLoopAsync(socket, _cts.Token);
        }
        catch (SocketException)
        {
            socket.Dispose(); // 못 들어도 알리기·훑기로 찾을 수 있다
        }

        _ = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            JoinGroups();
            await BurstAsync(token);
            if (Peers.Count == 0) _ = ScanAsync(token);
            var announced = DateTime.UtcNow;
            while (true)
            {
                await Task.Delay(Tick, token);
                JoinGroups(); // 핫스팟을 켜거나 Wi-Fi를 바꾼 경우
                if (DateTime.UtcNow - announced >= AnnounceInterval)
                {
                    SendAnnouncement();
                    announced = DateTime.UtcNow;
                }

                Prune();
                foreach (var peer in Peers.Where(p => DateTime.UtcNow - p.LastSeenUtc > RecheckAfter)) _ = ProbeAsync(peer.Address, peer.TcpPort, peer.Secure, announceSelf: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>UDP는 쉽게 잃어버리므로 몇 번 되풀이한다 (공식 앱과 같은 간격).</summary>
    private async Task BurstAsync(CancellationToken token)
    {
        foreach (var delay in (int[])[100, 500, 2000])
        {
            await Task.Delay(delay, token);
            SendAnnouncement();
        }
    }

    public void Announce() => _ = Task.Run(async () =>
    {
        try { await BurstAsync(_cts.Token); }
        catch (OperationCanceledException) { }
    });

    public void RefreshNow()
    {
        Announce();
        _ = Task.Run(() => ScanAsync(_cts.Token));
    }

    private static List<IPAddress> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => Protocol.IsLocalNetwork(a, allowLoopback: false))
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private void JoinGroups()
    {
        if (_listener is not { } socket) return;
        var current = LocalAddresses();
        lock (_gate)
        {
            _joined.IntersectWith(current); // 사라진 주소는 다시 나타나면 새로 가입
            foreach (var address in current.Where(a => !_joined.Contains(a)))
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, address));
                    _joined.Add(address);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.InvalidArgument)
                {
                    _joined.Add(address); // 이미 가입됨
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }
        }
    }

    private void SendAnnouncement()
    {
        if (!_visible()) return;
        var self = _self();
        var payload = LocalSendMessages.Announcement(self.Alias!, self.Fingerprint!, self.Port!.Value);
        foreach (var address in LocalAddresses())
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(address, 0));
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                socket.SendTo(payload, new IPEndPoint(Group, DefaultPort));
            }
            catch (SocketException)
            {
                // 멀티캐스트를 못 보내는 어댑터
            }
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        var buffer = new byte[8 * 1024];
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token);
                if (result.RemoteEndPoint is IPEndPoint remote) _ = HandleDatagramAsync(buffer[..result.ReceivedBytes], remote.Address);
            }
            catch (SocketException)
            {
                if (token.IsCancellationRequested) return;
                await Task.Delay(100, CancellationToken.None);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    public Task HandleDatagramAsync(byte[] data, IPAddress from)
    {
        if (LocalSendMessages.Decode<LocalSendMessages.Device>(data) is not { } device) return Task.CompletedTask;
        return VerifyAsync(device, from, announceSelf: device.Announce == true && _visible());
    }

    /// <summary>스스로 알린 기기를 그 주소로 직접 연결해 확인하고 목록에 넣는다.</summary>
    public Task VerifyAsync(LocalSendMessages.Device device, IPAddress address, bool announceSelf)
    {
        if (string.IsNullOrEmpty(device.Fingerprint) || device.Fingerprint.Equals(_selfFingerprint, StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        var port = device.Port ?? DefaultPort;
        if (port is <= 0 or > 65535 || !Protocol.IsLocalNetwork(address, _allowLoopback)) return Task.CompletedTask;
        return ProbeAsync(address, port, secure: device.Protocol != "http", announceSelf);
    }

    private async Task ProbeAsync(IPAddress address, int port, bool secure, bool announceSelf)
    {
        var key = $"{address}:{port}:{announceSelf}";
        lock (_gate)
        {
            if (_probing.Count >= MaxPeers || !_probing.Add(key)) return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(ProbeTimeout);
            using var client = new LocalSendClient(_identity, address, port, secure, expectedFingerprint: null, ProbeTimeout);
            var device = await client.IdentifyAsync(announceSelf ? _self() : null, timeout.Token);
            var fingerprint = secure ? client.ServerFingerprint : device?.Fingerprint;
            if (device is null || string.IsNullOrEmpty(fingerprint) || fingerprint.Equals(_selfFingerprint, StringComparison.OrdinalIgnoreCase)) return;
            Add(LocalSendService.CreatePeer(fingerprint, LocalSendMessages.DisplayName(device.Alias, address.ToString()), device.DeviceType?.ToLowerInvariant(), address, port, secure));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            // 응답 없음 → 목록에 넣지 않는다 (있던 기기는 시간이 지나면 빠진다)
        }
        finally
        {
            lock (_gate) _probing.Remove(key);
        }
    }

    private void Add(Peer peer)
    {
        bool changed;
        lock (_gate)
        {
            if (_cts.IsCancellationRequested) return;
            changed = !_peers.TryGetValue(peer.Id, out var old) || old with { LastSeenUtc = peer.LastSeenUtc } != peer;
            if (_peers.Count >= MaxPeers && old is null) return;
            _peers[peer.Id] = peer;
        }

        if (changed) PeersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Prune()
    {
        bool removed;
        lock (_gate)
        {
            var stale = _peers.Values.Where(p => DateTime.UtcNow - p.LastSeenUtc > PeerTimeout).Select(p => p.Id).ToList();
            foreach (var id in stale) _peers.Remove(id);
            removed = stale.Count > 0;
        }

        if (removed) PeersChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>같은 /24의 LocalSend 포트에 직접 연결해 본다. 열려 있는 주소에만 신원을 묻는다.</summary>
    private async Task ScanAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            var own = LocalAddresses();
            var targets = own.Select(a => a.GetAddressBytes())
                .DistinctBy(b => (b[0], b[1], b[2]))
                .SelectMany(b => Enumerable.Range(1, 254).Select(i => new IPAddress([b[0], b[1], b[2], (byte)i])))
                .Where(a => !own.Contains(a));
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = ScanConcurrency, CancellationToken = token }, async (address, t) =>
            {
                if (!await IsOpenAsync(address, t)) return;
                await ProbeAsync(address, DefaultPort, secure: true, announceSelf: _visible());
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    private static async Task<bool> IsOpenAsync(IPAddress address, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(700);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, DefaultPort), timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener?.Dispose();
        lock (_gate) _peers.Clear();
        PeersChanged = null;
    }
}
