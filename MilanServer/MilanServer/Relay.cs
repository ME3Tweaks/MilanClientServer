using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace MilanServer;

// UDP relay v1. Each session holds two server ports: the host binds port A and the joiner port B,
// each from its game socket. Once both are bound, every other datagram from a bound endpoint is
// forwarded raw out of the other port to the other side. All integers are big-endian.
//
// Bind, 64 bytes:
//   0  4  magic "MLNR"          4  1  version (1)       5  1  type (3)
//   6  1  side (0 host, 1 joiner)                       7  1  zero
//   8 16  session ID           24  8  sequence (higher than any accepted before for this side)
//  32 16  zero padding (keeps the reply smaller than the request)
//  48 16  HMAC-SHA256(session secret, bytes 0..47), first 16 bytes
//
// Bound, 56 bytes:
//   0  4  magic "MLNR"          4  1  version (1)       5  1  type (4)
//   6  1  side                  7  1  zero
//   8 16  session ID           24  8  echoed sequence
//  32  4  observed IPv4        36  2  observed port    38  2  zero
//  40 16  HMAC-SHA256(session secret, bytes 0..39), first 16 bytes
public static class RelayPacket
{
    public const int BindLength = 64;
    public const int BoundLength = 56;
    public const byte TypeBind = 3;
    public const byte TypeBound = 4;
    const int ProbeLength = 56;

    static ReadOnlySpan<byte> ProbeMagic => "MLNP"u8;

    public static bool IsBind(ReadOnlySpan<byte> packet) =>
        HasHeader(packet, BindLength, TypeBind);

    // Checks structure and tag; the caller checks the session ID and side.
    public static bool TryReadBind(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> secret,
        out RelaySide side, out UInt128 sessionId, out ulong sequence)
    {
        side = default;
        sessionId = default;
        sequence = default;
        if (!IsBind(packet) || packet[32..48].ContainsAnyExcept((byte)0)
            || !DiscoveryPacket.VerifyTag(packet[..48], packet[48..BindLength], secret))
        {
            return false;
        }

        side = (RelaySide)packet[6];
        sessionId = BinaryPrimitives.ReadUInt128BigEndian(packet[8..24]);
        sequence = BinaryPrimitives.ReadUInt64BigEndian(packet[24..32]);
        return true;
    }

    public static UInt128 PeekSessionId(ReadOnlySpan<byte> packet) =>
        BinaryPrimitives.ReadUInt128BigEndian(packet[8..24]);

    public static void WriteBind(Span<byte> destination, RelaySide side, UInt128 sessionId, ulong sequence, ReadOnlySpan<byte> secret)
    {
        destination = destination[..BindLength];
        destination.Clear();
        WriteHeader(destination, TypeBind, side, sessionId, sequence);
        DiscoveryPacket.ComputeTag(destination[..48], secret, destination[48..]);
    }

    public static void WriteBound(Span<byte> destination, RelaySide side, UInt128 sessionId, ulong sequence,
        IPEndPoint observed, ReadOnlySpan<byte> secret)
    {
        destination = destination[..BoundLength];
        destination.Clear();
        WriteHeader(destination, TypeBound, side, sessionId, sequence);
        observed.Address.TryWriteBytes(destination[32..36], out _);
        BinaryPrimitives.WriteUInt16BigEndian(destination[36..38], (ushort)observed.Port);
        DiscoveryPacket.ComputeTag(destination[..40], secret, destination[40..]);
    }

    public static bool TryReadBound(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> secret,
        out RelaySide side, out UInt128 sessionId, out ulong sequence, out IPEndPoint observed)
    {
        side = default;
        sessionId = default;
        sequence = default;
        observed = new IPEndPoint(IPAddress.None, 0);
        if (!HasHeader(packet, BoundLength, TypeBound) || packet[38] != 0 || packet[39] != 0
            || !DiscoveryPacket.VerifyTag(packet[..40], packet[40..BoundLength], secret))
        {
            return false;
        }

        side = (RelaySide)packet[6];
        sessionId = BinaryPrimitives.ReadUInt128BigEndian(packet[8..24]);
        sequence = BinaryPrimitives.ReadUInt64BigEndian(packet[24..32]);
        observed = new IPEndPoint(new IPAddress(packet[32..36]), BinaryPrimitives.ReadUInt16BigEndian(packet[36..38]));
        return true;
    }

    // MilanHost's peer probes (Rendezvous.hpp) are forwarded but are not game traffic.
    public static bool IsProbe(ReadOnlySpan<byte> packet) =>
        packet.Length == ProbeLength && packet[..4].SequenceEqual(ProbeMagic);

    static bool HasHeader(ReadOnlySpan<byte> packet, int length, byte type) =>
        packet.Length == length && packet[..4].SequenceEqual(DiscoveryPacket.Magic)
        && packet[4] == DiscoveryPacket.ProtocolVersion && packet[5] == type && packet[6] <= 1 && packet[7] == 0;

    static void WriteHeader(Span<byte> destination, byte type, RelaySide side, UInt128 sessionId, ulong sequence)
    {
        DiscoveryPacket.Magic.CopyTo(destination);
        destination[4] = DiscoveryPacket.ProtocolVersion;
        destination[5] = type;
        destination[6] = (byte)side;
        BinaryPrimitives.WriteUInt128BigEndian(destination[8..24], sessionId);
        BinaryPrimitives.WriteUInt64BigEndian(destination[24..32], sequence);
    }
}

public enum RelaySide : byte
{
    Host = 0,
    Joiner = 1,
}

// What the store knows about a session's owner, a reservation ID that becomes a member ID.
public enum RelayOwner
{
    Gone,
    Pending,
    Member,
}

public enum RelayAction
{
    Drop,
    // Send the reply back to the source from the same port.
    Reply,
    // Send the packet out of Via to Destination.
    Forward,
}

public sealed record RelayOffers(RelayOffer Host, RelayOffer Joiner);

// One bound UDP port. Session is swapped by the allocator; the port's receive loop reads it.
public sealed class RelayPort(Socket? socket, int port, RelaySide side)
{
    public Socket? Socket { get; } = socket;
    public int Port { get; } = port;
    public RelaySide Side { get; } = side;
    internal volatile RelaySession? Session;
}

// Fields of one side are written only by that side's port loop; the other loop reads Bound.
sealed class RelaySideState
{
    public volatile IPEndPoint? Bound;
    public ulong LastSequence;
    public long LastBindTicks;
    public long GamePackets;
    public double Tokens;
    public long TokenTicks;
}

sealed class RelaySession
{
    public required UInt128 Id { get; init; }
    public required byte[] Secret { get; init; }
    public required string Owner { get; init; }
    public required RelayPort HostPort { get; init; }
    public required RelayPort JoinerPort { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public RelaySideState Host { get; } = new();
    public RelaySideState Joiner { get; } = new();
    // UTC ticks of the last forwarded game packet; 0 before the first.
    public long LastGameTicks;
    public int Used;

    public RelaySideState State(RelaySide side) => side == RelaySide.Host ? Host : Joiner;
    public RelayPort PortOf(RelaySide side) => side == RelaySide.Host ? HostPort : JoinerPort;
}

// Sessions, the port pool, and the monthly byte budget. The store calls the allocation and sweep
// methods under its own lock; Handle runs on the port loops and takes no lock.
public sealed class RelayAllocator
{
    const int HeaderBytes = 28;
    const int UsedPackets = 20;
    static readonly TimeSpan ActiveWindow = TimeSpan.FromSeconds(30);
    static readonly TimeSpan BindMinInterval = TimeSpan.FromMilliseconds(200);

    readonly Lock _lock = new();
    readonly RelaySettings _settings;
    readonly TimeProvider _time;
    readonly ILogger<RelayAllocator> _logger;
    readonly Queue<(RelayPort Host, RelayPort Joiner)> _free = new();
    readonly Dictionary<string, RelaySession> _byOwner = new(StringComparer.Ordinal);
    volatile int _pairs;
    string _month;
    long _monthBytes;
    // Each cap is logged once a month
    int _softCapLogged;
    int _hardCapLogged;
    long _allocated;
    long _used;
    long _deniedForCap;
    long _deniedForPorts;

    public RelayAllocator(RelaySettings settings, TimeProvider time, ILogger<RelayAllocator> logger)
    {
        _settings = settings;
        _time = time;
        _logger = logger;
        _month = MonthOf(time.GetUtcNow());
    }

    // Whether the ports are bound, so the relay has run or can run.
    public bool HasPorts => _pairs > 0;

    // Consecutive ports pair up: host side first. Called once the sockets are bound.
    public void AttachPorts(IReadOnlyList<RelayPort> ports)
    {
        lock (_lock)
        {
            for (int i = 0; i + 1 < ports.Count; i += 2)
            {
                _free.Enqueue((ports[i], ports[i + 1]));
                _pairs++;
            }
        }
    }

    public (string Month, long Bytes) Usage
    {
        get
        {
            lock (_lock)
            {
                RollMonthLocked(_time.GetUtcNow());
                return (_month, Interlocked.Read(ref _monthBytes));
            }
        }
    }

    // A count saved for another month is ignored.
    public void RestoreUsage(string month, long bytes)
    {
        lock (_lock)
        {
            RollMonthLocked(_time.GetUtcNow());
            if (month == _month && bytes > 0)
            {
                Interlocked.Exchange(ref _monthBytes, bytes);
            }
        }
    }

    // Null when the relay is off, full, or past its soft cap.
    public RelayOffers? TryAllocate(string owner, DateTimeOffset now)
    {
        RelaySettings.Values settings = _settings.Current;
        lock (_lock)
        {
            if (!settings.Enabled || _pairs == 0)
            {
                return null;
            }

            RollMonthLocked(now);
            if (Interlocked.Read(ref _monthBytes) >= settings.SoftCapBytes)
            {
                _deniedForCap++;
                if (Interlocked.Exchange(ref _softCapLogged, 1) == 0)
                {
                    _logger.LogWarning("Relay reached this month's cap of {Cap} GB; no new relay sessions until {Month} ends or the cap is raised.",
                        settings.MonthlyCapGigabytes, _month);
                }
                return null;
            }

            if (_byOwner.TryGetValue(owner, out RelaySession? existing))
            {
                FreeLocked(existing);
            }

            if (!_free.TryDequeue(out (RelayPort Host, RelayPort Joiner) pair))
            {
                _deniedForPorts++;
                return null;
            }

            (UInt128 id, byte[] secret) = Secrets.NewUdpTicket();
            RelaySession session = new()
            {
                Id = id,
                Secret = secret,
                Owner = owner,
                HostPort = pair.Host,
                JoinerPort = pair.Joiner,
                CreatedAt = now,
            };
            _byOwner.Add(owner, session);
            pair.Host.Session = session;
            pair.Joiner.Session = session;
            _allocated++;

            UdpTicket credentials = Secrets.ToContract(id, secret);
            return new RelayOffers(
                new RelayOffer(pair.Host.Port, credentials.TicketId, credentials.Secret),
                new RelayOffer(pair.Joiner.Port, credentials.TicketId, credentials.Secret));
        }
    }

    // Whether the owner's session carried game traffic both ways.
    public bool IsUsed(string owner)
    {
        lock (_lock)
        {
            return _byOwner.TryGetValue(owner, out RelaySession? session) && Volatile.Read(ref session.Used) != 0;
        }
    }

    public void Free(string owner)
    {
        lock (_lock)
        {
            if (_byOwner.TryGetValue(owner, out RelaySession? session))
            {
                FreeLocked(session);
            }
        }
    }

    // A pending reservation keeps its session. A member keeps it while game traffic flows.
    public void Sweep(DateTimeOffset now, Func<string, RelayOwner> ownerState)
    {
        lock (_lock)
        {
            RollMonthLocked(now);
            TimeSpan idle = TimeSpan.FromSeconds(_settings.Current.IdleSeconds);
            foreach (RelaySession session in _byOwner.Values.ToList())
            {
                RelayOwner state = ownerState(session.Owner);
                long lastGame = Volatile.Read(ref session.LastGameTicks);
                DateTimeOffset lastActive = lastGame > session.CreatedAt.UtcTicks ? new DateTimeOffset(lastGame, TimeSpan.Zero) : session.CreatedAt;
                bool keep = state == RelayOwner.Pending || (state == RelayOwner.Member && now - lastActive < idle);
                if (!keep)
                {
                    FreeLocked(session);
                }
            }
        }
    }

    public RelayStats Stats(DateTimeOffset now)
    {
        RelaySettings.Values settings = _settings.Current;
        lock (_lock)
        {
            RollMonthLocked(now);
            long activeAfter = (now - ActiveWindow).UtcTicks;
            int active = _byOwner.Values.Count(s => Volatile.Read(ref s.Used) != 0 && Volatile.Read(ref s.LastGameTicks) > activeAfter);
            return new RelayStats(settings.Enabled, _byOwner.Count, active, _free.Count, Interlocked.Read(ref _monthBytes),
                settings.SoftCapBytes, settings.HardCapBytes, _deniedForCap, _deniedForPorts);
        }
    }

    public (long Allocated, long Used) Totals
    {
        get
        {
            lock (_lock)
            {
                return (_allocated, Interlocked.Read(ref _used));
            }
        }
    }

    // One datagram that arrived on @p port. Runs on that port's loop only.
    public RelayAction Handle(RelayPort port, ReadOnlySpan<byte> packet, IPEndPoint source, Span<byte> reply,
        out int replyLength, out RelayPort? via, out IPEndPoint? destination)
    {
        replyLength = 0;
        via = null;
        destination = null;
        RelaySession? session = port.Session;
        if (session is null)
        {
            return RelayAction.Drop;
        }

        RelaySettings.Values settings = _settings.Current;
        RelaySideState mine = session.State(port.Side);
        long nowTicks = _time.GetUtcNow().UtcTicks;
        bool hardCapped = Interlocked.Read(ref _monthBytes) >= settings.HardCapBytes;
        if (RelayPacket.IsBind(packet))
        {
            if (RelayPacket.PeekSessionId(packet) != session.Id
                || !RelayPacket.TryReadBind(packet, session.Secret, out RelaySide side, out _, out ulong sequence)
                || side != port.Side || sequence <= mine.LastSequence
                || nowTicks - mine.LastBindTicks < BindMinInterval.Ticks
                || hardCapped)
            {
                return RelayAction.Drop;
            }

            mine.LastSequence = sequence;
            mine.LastBindTicks = nowTicks;
            mine.Bound = source;
            RelayPacket.WriteBound(reply, side, session.Id, sequence, source, session.Secret);
            replyLength = RelayPacket.BoundLength;
            Count(replyLength, settings);
            return RelayAction.Reply;
        }

        RelaySide otherSide = port.Side == RelaySide.Host ? RelaySide.Joiner : RelaySide.Host;
        RelaySideState other = session.State(otherSide);
        if (hardCapped || mine.Bound is not { } bound || !bound.Equals(source) || other.Bound is not { } target
            || !TakeTokens(mine, packet.Length, nowTicks, settings.MaxSessionBytesPerSecond))
        {
            return RelayAction.Drop;
        }

        if (!RelayPacket.IsProbe(packet))
        {
            Volatile.Write(ref session.LastGameTicks, nowTicks);
            if (Interlocked.Increment(ref mine.GamePackets) >= UsedPackets && Interlocked.Read(ref other.GamePackets) >= UsedPackets
                && Interlocked.CompareExchange(ref session.Used, 1, 0) == 0)
            {
                Interlocked.Increment(ref _used);
            }
        }

        Count(packet.Length, settings);
        via = session.PortOf(otherSide);
        destination = target;
        return RelayAction.Forward;
    }

    static bool TakeTokens(RelaySideState side, int bytes, long nowTicks, double rate)
    {
        if (side.TokenTicks == 0)
        {
            side.Tokens = rate;
        }
        else
        {
            side.Tokens = Math.Min(rate, side.Tokens + (nowTicks - side.TokenTicks) / (double)TimeSpan.TicksPerSecond * rate);
        }

        side.TokenTicks = nowTicks;
        if (side.Tokens < bytes)
        {
            return false;
        }

        side.Tokens -= bytes;
        return true;
    }

    void Count(int payload, RelaySettings.Values settings)
    {
        if (Interlocked.Add(ref _monthBytes, payload + HeaderBytes) >= settings.HardCapBytes && Interlocked.Exchange(ref _hardCapLogged, 1) == 0)
        {
            _logger.LogWarning("Relay reached the hard cap of {Cap} GB; forwarding stops until the month ends or the cap is raised.", settings.HardCapGigabytes);
        }
    }

    void FreeLocked(RelaySession session)
    {
        _byOwner.Remove(session.Owner);
        session.HostPort.Session = null;
        session.JoinerPort.Session = null;
        _free.Enqueue((session.HostPort, session.JoinerPort));
    }

    void RollMonthLocked(DateTimeOffset now)
    {
        string month = MonthOf(now);
        if (month == _month)
        {
            return;
        }

        _month = month;
        Interlocked.Exchange(ref _monthBytes, 0);
        Interlocked.Exchange(ref _softCapLogged, 0);
        Interlocked.Exchange(ref _hardCapLogged, 0);
    }

    static string MonthOf(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
}

// Binds the relay ports, runs one receive loop per port, and keeps the month's byte count in Relay:UsageFile.
// The ports are bound at startup when the relay is on, or the first time it is turned on.
public sealed class RelayService : BackgroundService
{
    static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(60);

    readonly RelayAllocator _relay;
    readonly RelaySettings _settings;
    readonly MilanRelayOptions _options;
    readonly TimeProvider _time;
    readonly ILogger<RelayService> _logger;
    readonly List<RelayPort> _ports = [];
    readonly string _usagePath;
    readonly SemaphoreSlim _turnedOn = new(0);

    public RelayService(RelayAllocator relay, RelaySettings settings, IOptions<MilanServerOptions> options, IHostEnvironment environment,
        TimeProvider time, ILogger<RelayService> logger)
    {
        _relay = relay;
        _settings = settings;
        _options = options.Value.Relay;
        _time = time;
        _logger = logger;
        _usagePath = _options.UsageFile.Length == 0 ? "" : Path.GetFullPath(_options.UsageFile, environment.ContentRootPath);
        _settings.Changed += OnSettingsChanged;
    }

    // The ports bound, host side first in each pair; for tests.
    public IReadOnlyList<RelayPort> Ports => _ports;

    // At startup a port conflict fails startup; later it is logged and retried at the next change.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        LoadUsage();
        if (_settings.Current.Enabled)
        {
            BindPorts();
        }

        return base.StartAsync(cancellationToken);
    }

    void OnSettingsChanged(RelaySettings.Values values)
    {
        if (values.Enabled && _ports.Count == 0)
        {
            _turnedOn.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (_ports.Count == 0)
            {
                await _turnedOn.WaitAsync(stoppingToken);
                if (!_settings.Current.Enabled || _ports.Count > 0)
                {
                    continue;
                }

                try
                {
                    BindPorts();
                }
                catch (SocketException ex)
                {
                    _logger.LogError(ex, "Relay could not bind its ports {First}-{Last}; it stays off until its settings change again.",
                        _options.PortRangeStart, _options.PortRangeEnd);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await Task.WhenAll(_ports.Select(p => ServeAsync(p, stoppingToken)).Append(SaveLoopAsync(stoppingToken)));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_ports.Count > 0)
        {
            SaveUsage();
        }
    }

    void BindPorts()
    {
        List<RelayPort> ports = [];
        try
        {
            if (_options.PortRangeStart == 0)
            {
                for (int i = 0; i < _options.PortRangeEnd; i++)
                {
                    Add(UdpDiscoveryService.Bind(0), i);
                }
            }
            else
            {
                for (int port = _options.PortRangeStart; port + 1 <= _options.PortRangeEnd; port += 2)
                {
                    Add(UdpDiscoveryService.Bind(port), 0);
                    Add(UdpDiscoveryService.Bind(port + 1), 1);
                }
            }
        }
        catch
        {
            foreach (RelayPort port in ports)
            {
                port.Socket?.Dispose();
            }
            throw;
        }

        _ports.AddRange(ports);
        _relay.AttachPorts(_ports);
        (string month, long bytes) = _relay.Usage;
        _logger.LogInformation("UDP relay listening on {Count} ports ({First}-{Last}); {Gigabytes:0.00} GB relayed in {Month}.",
            _ports.Count, _ports[0].Port, _ports[^1].Port, bytes / 1e9, month);

        void Add(Socket socket, int index) =>
            ports.Add(new RelayPort(socket, ((IPEndPoint)socket.LocalEndPoint!).Port, index % 2 == 0 ? RelaySide.Host : RelaySide.Joiner));
    }

    async Task ServeAsync(RelayPort port, CancellationToken stoppingToken)
    {
        Socket socket = port.Socket!;
        byte[] buffer = new byte[2048];
        byte[] reply = new byte[RelayPacket.BoundLength];
        EndPoint anyRemote = new IPEndPoint(IPAddress.Any, 0);

        while (!stoppingToken.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, anyRemote, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Relay receive failed on port {Port}.", port.Port);
                continue;
            }

            IPEndPoint source = (IPEndPoint)received.RemoteEndPoint;
            RelayAction action = _relay.Handle(port, buffer.AsSpan(0, received.ReceivedBytes), source, reply,
                out int replyLength, out RelayPort? via, out IPEndPoint? destination);
            try
            {
                if (action == RelayAction.Reply)
                {
                    await socket.SendToAsync(reply.AsMemory(0, replyLength), SocketFlags.None, source, stoppingToken);
                }
                else if (action == RelayAction.Forward)
                {
                    await via!.Socket!.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, destination!, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Relay send failed from port {Port}.", port.Port);
            }
        }
    }

    async Task SaveLoopAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(SaveInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                SaveUsage();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // One line: "yyyy-MM bytes".
    void LoadUsage()
    {
        if (_usagePath.Length == 0 || !File.Exists(_usagePath))
        {
            return;
        }

        try
        {
            string[] parts = File.ReadAllText(_usagePath).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
            {
                _relay.RestoreUsage(parts[0], bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read relay usage from {Path}; counting from zero.", _usagePath);
        }
    }

    void SaveUsage()
    {
        if (_usagePath.Length == 0)
        {
            return;
        }

        (string month, long bytes) = _relay.Usage;
        string temporary = _usagePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_usagePath)!);
            File.WriteAllText(temporary, string.Create(CultureInfo.InvariantCulture, $"{month} {bytes}"));
            File.Move(temporary, _usagePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save relay usage to {Path}.", _usagePath);
        }
    }

    void DisposeSockets()
    {
        foreach (RelayPort port in _ports)
        {
            port.Socket?.Dispose();
        }
    }

    public override void Dispose()
    {
        _settings.Changed -= OnSettingsChanged;
        DisposeSockets();
        _turnedOn.Dispose();
        base.Dispose();
    }
}
