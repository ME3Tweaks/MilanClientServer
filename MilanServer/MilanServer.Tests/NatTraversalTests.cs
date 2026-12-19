using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MilanServer.Tests;

public sealed class NatTraversalTests : StoreTestBase
{
    static readonly IPEndPoint HostGameSocket = new(IPAddress.Parse("203.0.113.10"), 40001);
    static readonly IPEndPoint JoinerGameSocket = new(IPAddress.Parse("198.51.100.20"), 50002);

    static byte[] Request(UdpTicket ticket, ulong sequence)
    {
        UInt128 id = BinaryPrimitives.ReadUInt128BigEndian(Base64Url.DecodeFromChars(ticket.TicketId));
        byte[] packet = new byte[DiscoveryPacket.RequestLength];
        DiscoveryPacket.WriteRequest(packet, id, sequence, Base64Url.DecodeFromChars(ticket.Secret));
        return packet;
    }

    // The endpoint the server answered with, or null when it dropped the request.
    IPEndPoint? Discover(UdpTicket ticket, ulong sequence, IPEndPoint source, DiscoveryPort port = DiscoveryPort.Primary)
    {
        byte[] response = new byte[DiscoveryPacket.ResponseLength];
        if (Store.HandleDiscovery(Request(ticket, sequence), source, response, port) == 0)
        {
            return null;
        }

        Assert.True(DiscoveryPacket.TryReadResponse(response, Base64Url.DecodeFromChars(ticket.Secret), out _, out _, out IPEndPoint observed));
        return observed;
    }

    CreateSearchResponse Search(NatMapping? mapping = null, bool portMapped = false)
    {
        Outcome<CreateSearchResponse> outcome = Store.CreateSearch(new SearchRequest
        {
            GameVersion = Version,
            NatMapping = mapping,
            PortMapped = portMapped,
        }, JoinerIp);
        Assert.Null(outcome.Failure);
        return outcome.Value;
    }

    async Task<IReadOnlyList<EndpointCandidate>> JoinerCandidates(CreateLobbyResponse lobby, JoinReservation reservation)
    {
        Outcome<IntroductionList> outcome = await Store.PollIntroductionsAsync(lobby.LobbyId, lobby.HostKey, -1, CancellationToken.None);
        Assert.Null(outcome.Failure);
        return outcome.Value.Introductions.Single(i => i.ReservationId == reservation.ReservationId).JoinerCandidates;
    }

    [Fact]
    public void NatTestPort_AnswersWithoutRecordingAndKeepsItsOwnSequence()
    {
        CreateLobbyResponse lobby = Host();
        Assert.Equal(HostGameSocket, Discover(lobby.UdpTicket, 1, HostGameSocket));

        // A symmetric NAT shows the second port another public port; only the first is a candidate.
        IPEndPoint otherMapping = new(HostGameSocket.Address, 40002);
        Assert.Equal(otherMapping, Discover(lobby.UdpTicket, 2, otherMapping, DiscoveryPort.NatTest));
        Assert.Null(Discover(lobby.UdpTicket, 2, otherMapping, DiscoveryPort.NatTest));

        JoinReservation reservation = Redeem(lobby).Value;
        EndpointCandidate observed = Assert.Single(reservation.HostCandidates, c => c.Kind == CandidateKind.PublicObserved);
        Assert.Equal(HostGameSocket.Port, observed.Port);

        // The primary port's sequence and interval are its own.
        Time.Advance(TimeSpan.FromMilliseconds(Options.DiscoveryMinIntervalMilliseconds));
        Assert.Equal(HostGameSocket, Discover(lobby.UdpTicket, 2, HostGameSocket));
    }

    [Fact]
    public void MappedPort_IsAHostCandidateAndReplacesTheSameReportedForward()
    {
        CreateLobbyResponse lobby = Host();
        Discover(lobby.UdpTicket, 1, HostGameSocket);
        Report(lobby, State(2, port: 7777) with { MappedPort = 7777 });

        JoinReservation reservation = Redeem(lobby).Value;
        Assert.Contains(new EndpointCandidate("203.0.113.10", 7777, CandidateKind.PublicMapped), reservation.HostCandidates);
        Assert.DoesNotContain(reservation.HostCandidates, c => c.Kind == CandidateKind.PublicReported);

        // A forward of the observed port itself adds nothing.
        Report(lobby, State(3, port: 7777) with { MappedPort = HostGameSocket.Port });
        Assert.DoesNotContain(Redeem(lobby, OtherJoinerIp).Value.HostCandidates, c => c.Kind == CandidateKind.PublicMapped);
    }

    [Fact]
    public async Task JoinerMappedPort_IsIntroducedToTheHost()
    {
        CreateLobbyResponse lobby = Host();
        JoinReservation reservation = Redeem(lobby).Value;
        Discover(reservation.UdpTicket, 1, JoinerGameSocket);

        Assert.Null(Store.ReportJoinerCandidates(reservation.ReservationId, reservation.JoinKey,
            new JoinerCandidatesRequest(7777, null, NatMapping.Dependent, 61000)));

        IReadOnlyList<EndpointCandidate> candidates = await JoinerCandidates(lobby, reservation);
        Assert.Contains(new EndpointCandidate("198.51.100.20", JoinerGameSocket.Port, CandidateKind.PublicObserved), candidates);
        Assert.Contains(new EndpointCandidate("198.51.100.20", 61000, CandidateKind.PublicMapped), candidates);
    }

    [Fact]
    public void Search_SkipsSymmetricHostsForSymmetricPlayersWithoutAForward()
    {
        Host(State() with { NatMapping = NatMapping.Dependent });

        Assert.Equal(SearchState.Searching, Search(NatMapping.Dependent).Status.State);
        Assert.Equal(SearchState.Matched, Search(NatMapping.Dependent, portMapped: true).Status.State);

        // That lobby now holds an unproven join; a symmetric host whose router forwards a port is open to anyone.
        CreateLobbyResponse forwarded = Host(State() with { NatMapping = NatMapping.Dependent, MappedPort = 61000 },
            from: IPAddress.Parse("203.0.113.11"));
        Assert.Equal(forwarded.LobbyId, Search(NatMapping.Dependent).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void Search_PrefersHostsLessLikelyToFail()
    {
        Host(State() with { NatMapping = NatMapping.Dependent });
        Advance(1);
        CreateLobbyResponse independent = Host(State() with { NatMapping = NatMapping.Independent }, from: IPAddress.Parse("203.0.113.11"));

        // The symmetric host has waited longer, but a player is more likely to reach the other.
        Assert.Equal(independent.LobbyId, Search().Status.Reservation!.Lobby.LobbyId);
    }

    [Fact]
    public void NatFields_AreValidated()
    {
        CreateLobbyResponse lobby = Host();
        Assert.Equal(400, Store.ReportLobbyState(lobby.LobbyId, lobby.HostKey, State(2) with { MappedPort = 0 }, HostIp).Failure?.StatusCode);
        Assert.Equal(400, Store.ReportLobbyState(lobby.LobbyId, lobby.HostKey, State(2) with { NatMapping = (NatMapping)7 }, HostIp).Failure?.StatusCode);

        JoinReservation reservation = Redeem(lobby).Value;
        Assert.Equal(400, Store.ReportJoinerCandidates(reservation.ReservationId, reservation.JoinKey,
            new JoinerCandidatesRequest(7777, null, null, 70000))?.StatusCode);
        Assert.Equal(400, Store.CreateSearch(new SearchRequest { GameVersion = Version, NatMapping = (NatMapping)7 }, JoinerIp).Failure?.StatusCode);
    }

    [Fact]
    public async Task Election_PrefersAMemberOthersCanReach()
    {
        CreateLobbyResponse lobby = Host();
        JoinReservation first = Redeem(lobby).Value;
        Assert.Null(Store.MarkReservationJoined(first.ReservationId, first.JoinKey));
        Advance(1);
        JoinReservation second = Redeem(lobby, OtherJoinerIp).Value;
        Assert.Null(Store.MarkReservationJoined(second.ReservationId, second.JoinKey));
        Report(lobby, State(2, players: 3) with { MemberIds = [first.ReservationId, second.ReservationId] });

        // Members keep reporting what they learn; the later one has a forwarded port.
        Assert.Null(Store.ReportJoinerCandidates(first.ReservationId, first.JoinKey, new JoinerCandidatesRequest(7777, null, NatMapping.Dependent)));
        Assert.Null(Store.ReportJoinerCandidates(second.ReservationId, second.JoinKey, new JoinerCandidatesRequest(7777, null, null, 61000)));

        Assert.Null(Store.ReportHostLost(first.ReservationId, first.JoinKey, new HostLostReport()).Failure);
        Assert.Null(Store.ReportHostLost(second.ReservationId, second.JoinKey, new HostLostReport()).Failure);
        Advance(Options.HostChallengeSeconds);

        Outcome<MigrationStatus> status = await Store.PollMemberAsync(second.ReservationId, second.JoinKey, -1, CancellationToken.None);
        Assert.Equal(MigrationState.NewHost, status.Value.State);
    }

    [Fact]
    public void Stats_CountNatMappingsOfHostsJoinersAndSearches()
    {
        CreateLobbyResponse symmetric = Host(State() with { NatMapping = NatMapping.Dependent, MappedPort = 61000 });
        CreateLobbyResponse independent = Host(State() with { NatMapping = NatMapping.Independent }, from: IPAddress.Parse("203.0.113.11"));
        CreateLobbyResponse unknown = Host(from: IPAddress.Parse("203.0.113.12"));

        JoinReservation reservation = Redeem(symmetric).Value;
        Assert.Null(Store.ReportJoinerCandidates(reservation.ReservationId, reservation.JoinKey,
            new JoinerCandidatesRequest(7777, null, NatMapping.Dependent)));
        Report(symmetric, State(2, players: 2) with { NatMapping = NatMapping.Dependent, MappedPort = 61000, MemberIds = [reservation.ReservationId] });
        // Excluding every lobby keeps the search waiting.
        Assert.Equal(SearchState.Searching, StartSearch(from: IPAddress.Parse("198.51.100.40"),
            exclude: [symmetric.LobbyId, independent.LobbyId, unknown.LobbyId]).Status.State);

        NatStats nat = Store.GetStats().Details!.Nat!;
        Assert.Equal(new NatCounts(1, 1, 1, 1), nat.Hosts);
        Assert.Equal(new NatCounts(0, 1, 0, 0), nat.Joiners);
        Assert.Equal(new NatCounts(0, 0, 1, 0), nat.Searching);
    }

    [Fact]
    public void Stats_SplitJoinOutcomesByNatPairing()
    {
        // Completed: both symmetric, nothing forwarded.
        CreateLobbyResponse lobby = Host(State() with { NatMapping = NatMapping.Dependent });
        JoinReservation joined = Redeem(lobby).Value;
        Assert.Null(Store.ReportJoinerCandidates(joined.ReservationId, joined.JoinKey, new JoinerCandidatesRequest(7777, null, NatMapping.Dependent)));
        Report(lobby, State(2, players: 2) with { NatMapping = NatMapping.Dependent, MemberIds = [joined.ReservationId] });

        // Failed: the joiner's NAT keeps one port, so only the host is symmetric.
        JoinReservation expired = Redeem(lobby, OtherJoinerIp).Value;
        Assert.Null(Store.ReportJoinerCandidates(expired.ReservationId, expired.JoinKey, new JoinerCandidatesRequest(7777, null, NatMapping.Independent)));
        // Failed: this joiner never reported a mapping.
        Redeem(lobby, IPAddress.Parse("198.51.100.40"));
        Advance(Options.ReservationSeconds + 1);
        Store.Sweep();

        StatsTotals totals = Store.GetStats().Details!.Totals;
        Assert.Equal((1, 0), (totals.JoinsCompletedBothDependent, totals.JoinsFailedBothDependent));
        Assert.Equal((0, 1), (totals.JoinsCompletedOneDependent, totals.JoinsFailedOneDependent));
        Assert.Equal((0, 1), (totals.JoinsCompletedNatUnknown, totals.JoinsFailedNatUnknown));
        Assert.Equal((1, 2), (totals.JoinsCompleted, totals.JoinsFailed));
    }
}

// Over the real sockets and the trimmed server's JSON metadata.
public sealed class NatTestHttpTests(MilanFactory factory) : IClassFixture<MilanFactory>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<IPEndPoint> Bind(UdpClient socket, UdpTicket ticket, ulong sequence, int port)
    {
        byte[] secret = Base64Url.DecodeFromChars(ticket.Secret);
        byte[] request = new byte[DiscoveryPacket.RequestLength];
        DiscoveryPacket.WriteRequest(request, BinaryPrimitives.ReadUInt128BigEndian(Base64Url.DecodeFromChars(ticket.TicketId)), sequence, secret);
        await socket.SendAsync(request, new IPEndPoint(IPAddress.Loopback, port), Ct);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        UdpReceiveResult received = await socket.ReceiveAsync(timeout.Token);
        Assert.Equal(port, received.RemoteEndPoint.Port);
        Assert.True(DiscoveryPacket.TryReadResponse(received.Buffer, secret, out _, out ulong echoed, out IPEndPoint observed));
        Assert.Equal(sequence, echoed);
        return observed;
    }

    [Fact]
    public async Task NatTestPort_AnswersTheGameSocket_AndMappedPortsReachJoiners()
    {
        HttpClient client = factory.CreateClient();
        ServerInfo info = (await client.GetFromJsonAsync<ServerInfo>("/v1/info", Ct))!;
        LobbySnapshot state = new()
        {
            Revision = 1,
            IsPrivate = false,
            Joinable = true,
            MapId = 5,
            EnemyModeId = 3,
            DifficultyId = 2,
            PlayerCount = 1,
            MaxPlayers = 4,
            Phase = MatchPhase.Lobby,
            WaveNumber = 0,
            GamePort = 7777,
            NatMapping = NatMapping.Independent,
            MappedPort = 61000,
        };
        HttpResponseMessage created = await client.PostAsJsonAsync("/v1/lobbies", new CreateLobbyRequest("milan-1.0.0", state), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        CreateLobbyResponse lobby = (await created.Content.ReadFromJsonAsync<CreateLobbyResponse>(Ct))!;

        // Both ports see the same socket the same way on loopback.
        using UdpClient gameSocket = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint primary = await Bind(gameSocket, lobby.UdpTicket, 1, info.UdpPort);
        Assert.Equal(primary, await Bind(gameSocket, lobby.UdpTicket, 2, info.NatTestPort));

        HttpResponseMessage redeemed = await client.PostAsJsonAsync("/v1/invites/redeem",
            new RedeemInviteRequest(lobby.InviteCode, "milan-1.0.0"), Ct);
        JoinReservation reservation = (await redeemed.Content.ReadFromJsonAsync<JoinReservation>(Ct))!;
        Assert.Contains(new EndpointCandidate("127.0.0.1", 61000, CandidateKind.PublicMapped), reservation.HostCandidates);
    }
}
