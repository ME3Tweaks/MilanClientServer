using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MilanServer.Tests;

public sealed class RelayTests : StoreTestBase
{
    static readonly IPEndPoint HostGameSocket = new(IPAddress.Parse("203.0.113.10"), 40001);
    static readonly IPEndPoint JoinerGameSocket = new(IPAddress.Parse("198.51.100.20"), 50002);
    static readonly IPEndPoint Spoofer = new(IPAddress.Parse("192.0.2.66"), 50002);

    readonly RelayPort _hostPort = new(null, 6000, RelaySide.Host);
    readonly RelayPort _joinerPort = new(null, 6001, RelaySide.Joiner);

    readonly RelaySettings _settings;

    public RelayTests()
    {
        Live.CurrentValue.Relay.Enabled = true;
        _settings = new RelaySettings(Live, NullLogger<RelaySettings>.Instance);
        // Longer than the relay's idle time, so lobbies outlive the waits below.
        Options.LobbyLeaseSeconds = 600;
        Relay = NewAllocator();
        Relay.AttachPorts([_hostPort, _joinerPort]);
    }

    RelayAllocator NewAllocator(TimeProvider? time = null) =>
        new(_settings, time ?? Time, NullLogger<RelayAllocator>.Instance);

    RelaySettings.Values Settings => _settings.Current;

    // Edits Milan:Relay in config/milan.json while the server runs.
    void ChangeRelay(Action<MilanLiveRelayOptions> change)
    {
        MilanLiveRelayOptions current = Live.CurrentValue.Relay;
        MilanLiveRelayOptions next = new()
        {
            Enabled = current.Enabled,
            IdleSeconds = current.IdleSeconds,
            MonthlyCapGigabytes = current.MonthlyCapGigabytes,
            HardCapGigabytes = current.HardCapGigabytes,
            MaxSessionBytesPerSecond = current.MaxSessionBytesPerSecond,
        };
        change(next);
        Live.Change(new MilanLiveOptions { Relay = next });
    }

    static (UInt128 Id, byte[] Secret) Decode(RelayOffer offer) =>
        (BinaryPrimitives.ReadUInt128BigEndian(Base64Url.DecodeFromChars(offer.SessionId)), Base64Url.DecodeFromChars(offer.Secret));

    static byte[] BindPacket(RelayOffer offer, RelaySide side, ulong sequence)
    {
        (UInt128 id, byte[] secret) = Decode(offer);
        byte[] packet = new byte[RelayPacket.BindLength];
        RelayPacket.WriteBind(packet, side, id, sequence, secret);
        return packet;
    }

    RelayAction Send(RelayPort port, byte[] packet, IPEndPoint from, out IPEndPoint? to, out RelayPort? via)
    {
        byte[] reply = new byte[RelayPacket.BoundLength];
        return Relay!.Handle(port, packet, from, reply, out _, out via, out to);
    }

    RelayAction Send(RelayPort port, byte[] packet, IPEndPoint from) => Send(port, packet, from, out _, out _);

    // A hosted lobby and an invited joiner that both support the relay.
    (CreateLobbyResponse Lobby, JoinReservation Reservation) RelayedJoin(bool hostRelay = true, bool joinerRelay = true)
    {
        Outcome<CreateLobbyResponse> hosted = Store.CreateLobby(new CreateLobbyRequest(Version, State(), hostRelay), HostIp);
        Assert.Null(hosted.Failure);
        Outcome<JoinReservation> redeemed = Store.RedeemInvite(new RedeemInviteRequest(hosted.Value.InviteCode, Version, joinerRelay), JoinerIp);
        Assert.Null(redeemed.Failure);
        return (hosted.Value, redeemed.Value);
    }

    // Both sides bound, as the games do once they have their offers.
    (RelayOffer Host, RelayOffer Joiner) BindBoth()
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin();
        RelayOffer joinerOffer = reservation.Relay!;
        RelayOffer hostOffer = Introductions(lobby).Single().Relay!;
        Assert.Equal(RelayAction.Reply, Send(_hostPort, BindPacket(hostOffer, RelaySide.Host, 1), HostGameSocket));
        Assert.Equal(RelayAction.Reply, Send(_joinerPort, BindPacket(joinerOffer, RelaySide.Joiner, 1), JoinerGameSocket));
        return (hostOffer, joinerOffer);
    }

    IReadOnlyList<Introduction> Introductions(CreateLobbyResponse lobby)
    {
        Outcome<IntroductionList> outcome = Store.PollIntroductionsAsync(lobby.LobbyId, lobby.HostKey, -1, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Null(outcome.Failure);
        return outcome.Value.Introductions;
    }

    static byte[] Game(int length = 200) => [.. Enumerable.Repeat((byte)0x5A, length)];

    [Fact]
    public void Packets_MatchTheFixedVectors()
    {
        // The same vectors are in MilanHost's relay tests.
        UInt128 id = BinaryPrimitives.ReadUInt128BigEndian([.. Enumerable.Range(1, 16).Select(i => (byte)i)]);
        byte[] secret = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

        byte[] bind = new byte[RelayPacket.BindLength];
        RelayPacket.WriteBind(bind, RelaySide.Joiner, id, 7, secret);
        Assert.Equal("4d4c4e52010301000102030405060708090a0b0c0d0e0f100000000000000007000000000000000000000000000000008affdd2b6a855a7eb8c093723ed9255a",
            Convert.ToHexStringLower(bind));
        RelayPacket.WriteBind(bind, RelaySide.Host, id, 7, secret);
        Assert.Equal("4d4c4e52010300000102030405060708090a0b0c0d0e0f10000000000000000700000000000000000000000000000000ab252525f2fe9221c60e81d947ed5ff5",
            Convert.ToHexStringLower(bind));

        byte[] bound = new byte[RelayPacket.BoundLength];
        RelayPacket.WriteBound(bound, RelaySide.Joiner, id, 7, JoinerGameSocket, secret);
        Assert.Equal("4d4c4e52010401000102030405060708090a0b0c0d0e0f100000000000000007c6336414c35200008c57d5b66e29460640bd66039d53a721",
            Convert.ToHexStringLower(bound));
        Assert.True(RelayPacket.TryReadBound(bound, secret, out RelaySide side, out UInt128 readId, out ulong sequence, out IPEndPoint observed));
        Assert.Equal((RelaySide.Joiner, id, 7UL, JoinerGameSocket), (side, readId, sequence, observed));
        Assert.True(RelayPacket.BoundLength < RelayPacket.BindLength);

        bind[49] ^= 1;
        Assert.False(RelayPacket.TryReadBind(bind, secret, out _, out _, out _));
    }

    [Fact]
    public async Task Offer_GoesToBothSidesWithOneSession()
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin();
        RelayOffer joiner = reservation.Relay!;
        RelayOffer host = Introductions(lobby).Single().Relay!;

        Assert.Equal((_hostPort.Port, _joinerPort.Port), (host.Port, joiner.Port));
        Assert.Equal((host.SessionId, host.Secret), (joiner.SessionId, joiner.Secret));
        Outcome<ReservationStatus> status = await Store.PollReservationAsync(reservation.ReservationId, reservation.JoinKey, -1, CancellationToken.None);
        Assert.Equal(joiner, status.Value.Relay);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Offer_NeedsBothSidesToSupportIt(bool hostRelay, bool joinerRelay)
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin(hostRelay, joinerRelay);
        Assert.Null(reservation.Relay);
        Assert.Null(Introductions(lobby).Single().Relay);
    }

    [Fact]
    public void Offer_NoneWhenThePoolIsEmpty()
    {
        Assert.NotNull(RelayedJoin().Reservation.Relay);
        Outcome<CreateLobbyResponse> second = Store.CreateLobby(new CreateLobbyRequest(Version, State(), true), OtherJoinerIp);
        Outcome<JoinReservation> redeemed = Store.RedeemInvite(new RedeemInviteRequest(second.Value.InviteCode, Version, true), JoinerIp);
        Assert.Null(redeemed.Value.Relay);
        Assert.Equal(1, Relay!.Stats(Time.GetUtcNow()).DeniedForPorts);
    }

    [Fact]
    public void Forward_BothWaysOnlyBetweenBoundEndpoints()
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin();
        RelayOffer hostOffer = Introductions(lobby).Single().Relay!;

        // Nothing forwards until both sides are bound.
        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(), HostGameSocket));
        Assert.Equal(RelayAction.Reply, Send(_hostPort, BindPacket(hostOffer, RelaySide.Host, 1), HostGameSocket));
        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(), HostGameSocket));
        Assert.Equal(RelayAction.Reply, Send(_joinerPort, BindPacket(reservation.Relay!, RelaySide.Joiner, 1), JoinerGameSocket));

        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(), HostGameSocket, out IPEndPoint? to, out RelayPort? via));
        Assert.Equal((JoinerGameSocket, _joinerPort), (to, via));
        Assert.Equal(RelayAction.Forward, Send(_joinerPort, Game(), JoinerGameSocket, out to, out via));
        Assert.Equal((HostGameSocket, _hostPort), (to, via));

        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(), Spoofer));
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, Game(), new IPEndPoint(JoinerGameSocket.Address, 50003)));
    }

    [Fact]
    public void Bind_RejectsWrongSideSessionAndOldSequences()
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin();
        RelayOffer joinerOffer = reservation.Relay!;

        Assert.Equal(RelayAction.Drop, Send(_hostPort, BindPacket(joinerOffer, RelaySide.Joiner, 1), JoinerGameSocket));
        RelayOffer forged = joinerOffer with { Secret = Base64Url.EncodeToString(new byte[32]) };
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, BindPacket(forged, RelaySide.Joiner, 1), Spoofer));

        Assert.Equal(RelayAction.Reply, Send(_joinerPort, BindPacket(joinerOffer, RelaySide.Joiner, 5), JoinerGameSocket));
        Advance(1);
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, BindPacket(joinerOffer, RelaySide.Joiner, 5), Spoofer));
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, BindPacket(joinerOffer, RelaySide.Joiner, 4), Spoofer));

        // A NAT that moves the joiner rebinds with a higher sequence.
        IPEndPoint moved = new(JoinerGameSocket.Address, 50100);
        Assert.Equal(RelayAction.Reply, Send(_joinerPort, BindPacket(joinerOffer, RelaySide.Joiner, 6), moved));
        Assert.Equal(RelayAction.Reply, Send(_hostPort, BindPacket(Introductions(lobby).Single().Relay!, RelaySide.Host, 1), HostGameSocket));
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(), HostGameSocket, out IPEndPoint? to, out _));
        Assert.Equal(moved, to);
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, Game(), JoinerGameSocket));
    }

    [Fact]
    public void Bind_IsRateLimited()
    {
        JoinReservation reservation = RelayedJoin().Reservation;
        Assert.Equal(RelayAction.Reply, Send(_joinerPort, BindPacket(reservation.Relay!, RelaySide.Joiner, 1), JoinerGameSocket));
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, BindPacket(reservation.Relay!, RelaySide.Joiner, 2), JoinerGameSocket));
        Time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(RelayAction.Reply, Send(_joinerPort, BindPacket(reservation.Relay!, RelaySide.Joiner, 3), JoinerGameSocket));
    }

    [Fact]
    public void Forward_DropsPastTheSessionRate()
    {
        ChangeRelay(r => r.MaxSessionBytesPerSecond = 4096);
        BindBoth();
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(4000), HostGameSocket));
        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(200), HostGameSocket));
        // The other direction has its own budget.
        Assert.Equal(RelayAction.Forward, Send(_joinerPort, Game(4000), JoinerGameSocket));
        Time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(1500), HostGameSocket));
    }

    [Fact]
    public void Sweep_KeepsPendingReservationsAndFreesExpiredOnes()
    {
        JoinReservation reservation = RelayedJoin().Reservation;
        Advance(Options.ReservationSeconds - 1);
        Store.Sweep();
        Assert.Equal(1, Relay!.Stats(Time.GetUtcNow()).Sessions);

        Advance(2);
        Store.Sweep();
        RelayStats stats = Relay.Stats(Time.GetUtcNow());
        Assert.Equal((0, 1), (stats.Sessions, stats.FreeSessions));
        Assert.Null(_joinerPort.Session);
        Assert.Equal(RelayAction.Drop, Send(_joinerPort, BindPacket(reservation.Relay!, RelaySide.Joiner, 1), JoinerGameSocket));
    }

    [Fact]
    public void Sweep_KeepsAMemberWhileGameTrafficFlows()
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin();
        RelayOffer hostOffer = Introductions(lobby).Single().Relay!;
        Send(_hostPort, BindPacket(hostOffer, RelaySide.Host, 1), HostGameSocket);
        Send(_joinerPort, BindPacket(reservation.Relay!, RelaySide.Joiner, 1), JoinerGameSocket);
        for (int i = 0; i < 25; i++)
        {
            Send(_hostPort, Game(), HostGameSocket);
            Send(_joinerPort, Game(), JoinerGameSocket);
        }

        Report(lobby, State(2, players: 2) with { MemberIds = [reservation.ReservationId] });
        StatsTotals totals = Store.GetStats().Details!.Totals;
        Assert.Equal((1L, 1L, 1L), (totals.RelaySessionsAllocated, totals.RelaySessionsUsed, totals.JoinsCompletedViaRelay));

        for (int i = 0; i < 4; i++)
        {
            Advance(Settings.IdleSeconds / 2);
            Send(_hostPort, Game(), HostGameSocket);
            Report(lobby, State(3 + i, players: 2) with { MemberIds = [reservation.ReservationId] });
            Store.Sweep();
        }
        Assert.Equal(1, Relay!.Stats(Time.GetUtcNow()).ActiveSessions);

        Advance(Settings.IdleSeconds);
        Report(lobby, State(10, players: 2) with { MemberIds = [reservation.ReservationId] });
        Store.Sweep();
        Assert.Equal(0, Relay.Stats(Time.GetUtcNow()).Sessions);
    }

    [Fact]
    public void Sweep_FreesADirectJoinAfterTheIdleTime()
    {
        (CreateLobbyResponse lobby, JoinReservation reservation) = RelayedJoin();
        Report(lobby, State(2, players: 2) with { MemberIds = [reservation.ReservationId] });
        Assert.Equal(0, Store.GetStats().Details!.Totals.JoinsCompletedViaRelay);
        Store.Sweep();
        Assert.Equal(1, Relay!.Stats(Time.GetUtcNow()).Sessions);

        Advance(Settings.IdleSeconds);
        Report(lobby, State(3, players: 2) with { MemberIds = [reservation.ReservationId] });
        Store.Sweep();
        Assert.Equal(0, Relay.Stats(Time.GetUtcNow()).Sessions);
    }

    [Fact]
    public void Probes_AreForwardedButAreNotGameTraffic()
    {
        BindBoth();
        byte[] probe = new byte[56];
        "MLNP"u8.CopyTo(probe);
        for (int i = 0; i < 25; i++)
        {
            Assert.Equal(RelayAction.Forward, Send(_hostPort, probe, HostGameSocket));
            Assert.Equal(RelayAction.Forward, Send(_joinerPort, probe, JoinerGameSocket));
        }
        Assert.Equal(0L, Relay!.Totals.Used);
        Assert.Equal(0, Relay.Stats(Time.GetUtcNow()).ActiveSessions);
    }

    [Fact]
    public void Caps_SoftStopsNewSessionsAndHardStopsForwarding()
    {
        BindBoth();
        (string month, _) = Relay!.Usage;
        Relay.RestoreUsage(month, (long)(Settings.MonthlyCapGigabytes * 1e9));

        Outcome<CreateLobbyResponse> second = Store.CreateLobby(new CreateLobbyRequest(Version, State(), true), OtherJoinerIp);
        Assert.Null(Store.RedeemInvite(new RedeemInviteRequest(second.Value.InviteCode, Version, true), JoinerIp).Value.Relay);
        Assert.Equal(1, Relay.Stats(Time.GetUtcNow()).DeniedForCap);
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(), HostGameSocket));

        Relay.RestoreUsage(month, (long)(Settings.HardCapGigabytes * 1e9));
        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(), HostGameSocket));
    }

    [Fact]
    public void Caps_ResetWhenTheMonthRollsOver()
    {
        BindBoth();
        (string month, _) = Relay!.Usage;
        Relay.RestoreUsage(month, (long)(Settings.HardCapGigabytes * 1e9));
        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(), HostGameSocket));

        // The clock starts on 25 September.
        Time.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, Relay.Usage.Bytes);
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(100), HostGameSocket));
        Assert.Equal(128, Relay.Usage.Bytes);
    }

    [Fact]
    public void Usage_FromAnotherMonthIsIgnored()
    {
        Relay!.RestoreUsage("2026-08", 5_000);
        Assert.Equal(0, Relay.Usage.Bytes);
        Relay.RestoreUsage("2026-09", 5_000);
        Assert.Equal(("2026-09", 5_000L), Relay.Usage);
    }

    [Fact]
    public void Stats_ShowTheRelayOnceItHasPorts()
    {
        Assert.True(Store.GetStats().Details!.Relay!.Enabled);
        Assert.Null(new MatchmakingStore(Microsoft.Extensions.Options.Options.Create(Options), Time,
            NullLogger<MatchmakingStore>.Instance, relay: NewAllocator()).GetStats().Details!.Relay);

        ChangeRelay(r => r.Enabled = false);
        Assert.False(Relay!.Stats(Time.GetUtcNow()).Enabled);
    }

    [Fact]
    public void Live_TurningItOffStopsNewOffersButKeepsRunningSessions()
    {
        BindBoth();
        ChangeRelay(r => r.Enabled = false);
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(), HostGameSocket));
        Assert.Null(Relay!.TryAllocate("another", Time.GetUtcNow()));
    }

    [Fact]
    public void Live_CapChangesApplyAtOnce()
    {
        BindBoth();
        (string month, _) = Relay!.Usage;
        Relay.RestoreUsage(month, 10_000_000_000);
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(), HostGameSocket));

        ChangeRelay(r => (r.MonthlyCapGigabytes, r.HardCapGigabytes) = (5, 9));
        Assert.Equal(RelayAction.Drop, Send(_hostPort, Game(), HostGameSocket));
        Assert.Equal(9_000_000_000, Relay.Stats(Time.GetUtcNow()).HardCapBytes);

        ChangeRelay(r => (r.MonthlyCapGigabytes, r.HardCapGigabytes) = (5, 20));
        Assert.Equal(RelayAction.Forward, Send(_hostPort, Game(), HostGameSocket));
    }

    [Fact]
    public void Live_BadValuesKeepTheLastGoodOnes()
    {
        ChangeRelay(r => (r.IdleSeconds, r.MaxSessionBytesPerSecond) = (120, 8192));
        ChangeRelay(r => (r.IdleSeconds, r.MonthlyCapGigabytes, r.HardCapGigabytes, r.MaxSessionBytesPerSecond) = (5, 800, 100, 10));
        Assert.Equal(new RelaySettings.Values(true, 120, 700, 735, 8192), Settings);
    }

    [Fact]
    public async Task Migration_OffersTheNewHostsJoinersARelay()
    {
        Outcome<CreateLobbyResponse> hosted = Store.CreateLobby(new CreateLobbyRequest(Version, State(), true), HostIp);
        CreateLobbyResponse lobby = hosted.Value;
        JoinReservation first = Store.RedeemInvite(new RedeemInviteRequest(lobby.InviteCode, Version, true), JoinerIp).Value;
        JoinReservation second = Store.RedeemInvite(new RedeemInviteRequest(lobby.InviteCode, Version, true), OtherJoinerIp).Value;
        Assert.NotNull(first.Relay);
        Assert.Null(second.Relay);  // One pair of ports in this pool.
        Report(lobby, State(2, players: 3) with { MemberIds = [first.ReservationId, second.ReservationId] });

        // The first member's session goes idle once it is a member, freeing the pair.
        Advance(Settings.IdleSeconds);
        Report(lobby, State(3, players: 3) with { MemberIds = [first.ReservationId, second.ReservationId] });
        Store.Sweep();

        Store.ReportHostLost(first.ReservationId, first.JoinKey, new HostLostReport());
        Store.ReportHostLost(second.ReservationId, second.JoinKey, new HostLostReport());
        Advance(Options.HostChallengeSeconds + Options.MigrationReportSeconds + 1);
        Store.Sweep();

        // Either may be elected: they joined at the same instant.
        MigrationStatus[] outcomes =
        [
            (await Store.PollMemberAsync(first.ReservationId, first.JoinKey, -1, CancellationToken.None)).Value,
            (await Store.PollMemberAsync(second.ReservationId, second.JoinKey, -1, CancellationToken.None)).Value,
        ];
        MigrationStatus joiner = Assert.Single(outcomes, o => o.State == MigrationState.JoinNewHost);
        Assert.NotNull(joiner.Reservation!.Relay);
    }

    [Fact]
    public async Task Service_ForwardsRealDatagramsAndKeepsUsage()
    {
        string folder = Path.Combine(Path.GetTempPath(), "milan-relay-" + Guid.NewGuid().ToString("N"));
        Options.Relay.PortRangeStart = 0;
        Options.Relay.PortRangeEnd = 2;
        Options.Relay.UsageFile = Path.Combine(folder, "relay-usage.txt");
        ChangeRelay(r => r.Enabled = false);
        try
        {
            RelayAllocator allocator = NewAllocator(TimeProvider.System);
            using RelayService service = new(allocator, _settings, Microsoft.Extensions.Options.Options.Create(Options), new TestEnvironment(folder),
                TimeProvider.System, NullLogger<RelayService>.Instance);
            await service.StartAsync(CancellationToken.None);
            Assert.Empty(service.Ports);

            // Turning it on in config/milan.json binds the ports, with no restart.
            ChangeRelay(r => r.Enabled = true);
            for (int i = 0; i < 100 && service.Ports.Count == 0; i++)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            Assert.Equal(2, service.Ports.Count);
            RelayOffers offers = allocator.TryAllocate("owner", DateTimeOffset.UtcNow)!;

            using Socket host = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            using Socket joiner = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            host.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            joiner.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            IPEndPoint hostRelay = new(IPAddress.Loopback, offers.Host.Port);
            IPEndPoint joinerRelay = new(IPAddress.Loopback, offers.Joiner.Port);

            await BindAsync(host, hostRelay, offers.Host, RelaySide.Host);
            await BindAsync(joiner, joinerRelay, offers.Joiner, RelaySide.Joiner);

            await host.SendToAsync(Game(300), hostRelay);
            Assert.Equal(300, await ReceiveAsync(joiner));
            await joiner.SendToAsync(Game(120), joinerRelay);
            Assert.Equal(120, await ReceiveAsync(host));

            await service.StopAsync(CancellationToken.None);
            long expected = 2 * (RelayPacket.BoundLength + 28) + 300 + 28 + 120 + 28;
            Assert.Equal(expected, allocator.Usage.Bytes);

            RelayAllocator restarted = NewAllocator(TimeProvider.System);
            using RelayService again = new(restarted, _settings, Microsoft.Extensions.Options.Options.Create(Options), new TestEnvironment(folder),
                TimeProvider.System, NullLogger<RelayService>.Instance);
            await again.StartAsync(CancellationToken.None);
            Assert.Equal(2, again.Ports.Count);
            Assert.Equal(expected, restarted.Usage.Bytes);
            await again.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        static async Task BindAsync(Socket socket, IPEndPoint relay, RelayOffer offer, RelaySide side)
        {
            await socket.SendToAsync(BindPacket(offer, side, 1), relay);
            byte[] reply = new byte[128];
            int length = await ReceiveIntoAsync(socket, reply);
            (_, byte[] secret) = Decode(offer);
            Assert.True(RelayPacket.TryReadBound(reply.AsSpan(0, length), secret, out RelaySide readSide, out _, out _, out IPEndPoint observed));
            Assert.Equal(side, readSide);
            Assert.Equal(socket.LocalEndPoint, observed);
        }

        static Task<int> ReceiveAsync(Socket socket) => ReceiveIntoAsync(socket, new byte[2048]);

        static async Task<int> ReceiveIntoAsync(Socket socket, byte[] buffer)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
            return result.ReceivedBytes;
        }
    }

    sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MilanServer.Tests";
        public string ContentRootPath { get; set; } = root;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
