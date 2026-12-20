using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Extensions.Options;

namespace MilanServer;

// In-memory lobby, search, and reservation state. Every public member runs under a
// single lock, so host state reports, search decisions, and capacity reservations are
// atomic with respect to each other. State is deliberately ephemeral: after a restart
// hosts get lobby_not_found on their next report and must create a new lobby.
public sealed class MatchmakingStore
{
    const int MaxGameVersionLength = 64;
    const int MaxLanAddresses = 4;
    const int MaxExcludedLobbies = 16;
    const int MaxWaveNumber = 10_000;
    const int StandardLobbySize = 4;
    const int MaxTrackedPerRecord = 64;
    const int MaxTrackedAddresses = 50_000;
    static readonly TimeSpan SearchRetention = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How long an aborted join is excluded from the next result set
    /// </summary>
    static readonly TimeSpan AbandonedWindow = TimeSpan.FromSeconds(120);

    const int MinInstallLength = 32;
    const int MaxInstallLength = 128;
    const int MaxTrackedInstalls = 100_000;
    static readonly TimeSpan InstallMemory = TimeSpan.FromDays(14);
    static readonly TimeSpan InstallSweepInterval = TimeSpan.FromHours(1);
    static readonly TimeSpan KickReportGrace = TimeSpan.FromSeconds(60);

    readonly Lock _lock = new();
    readonly MilanServerOptions _options;
    readonly ServerNotice? _notice;
    readonly GalaxySettings? _galaxy;
    readonly SearchSettings? _search;

    // Read once per request, so one evaluation sees one set of timings.
    SearchSettings.Values Timings => _search?.Current ?? SearchSettings.DefaultValues;
    readonly TimeProvider _time;
    readonly ILogger<MatchmakingStore> _logger;

    readonly Dictionary<string, Lobby> _lobbies = new(StringComparer.Ordinal);
    readonly Dictionary<string, Lobby> _lobbiesByInvite = new(StringComparer.Ordinal);
    readonly Dictionary<string, Search> _searches = new(StringComparer.Ordinal);
    readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    readonly Dictionary<string, Member> _members = new(StringComparer.Ordinal);
    readonly Dictionary<UInt128, UdpTicketRecord> _udpTickets = [];
    readonly HashSet<string> _activePolls = new(StringComparer.Ordinal);
    readonly DiscoveryWorkBudget _discoveryWork;
    long _nextLobbySequence;
    // Cancelled by StopForRestart, which releases waiting long-polls
    readonly CancellationTokenSource _stopping = new();
    volatile bool _stopped;

    /// <summary>
    /// IP -> joiner information
    /// </summary>
    readonly Dictionary<string, JoinerRecord> _joiners = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _hostFailures = new(StringComparer.Ordinal);

    // Install key -> when this server first and last saw it. Kept across a restart in Milan:StateFile.
    readonly Dictionary<string, InstallRecord> _installs = new(StringComparer.Ordinal);
    DateTimeOffset _nextInstallSweep;

    // Statistics (GetStats): presence reports, the cached snapshot, and counters since the start.
    readonly Dictionary<string, PresenceRecord> _presence = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _presenceBySource = new(StringComparer.Ordinal);
    readonly DateTimeOffset _startedAt;
    ServerStats? _stats;
    GalaxySnapshot? _galaxyStats;
    int _peakPlayers;
    int _peakLobbies;
    long _lobbiesCreated;
    long _lobbiesExpired;
    long _searchesStarted;
    long _searchesMatched;
    long _invitesRedeemed;
    long _joinsCompleted;
    long _hostMigrationsStarted;
    long _hostMigrationsCompleted;
    long _hostMigrationsFailed;
    long _joinsFailed;
    long _blockedVersionRequests;
    // Indexed by NatPair
    readonly long[] _joinsCompletedByNat = new long[4];
    readonly long[] _joinsFailedByNat = new long[4];
    long _joinsCompletedViaRelay;
    readonly RelayAllocator? _relay;

    // Each search's in-progress roll - reassigned by tests
    internal Func<double> InProgressRoll { get; set; } = Random.Shared.NextDouble;

    public MatchmakingStore(IOptions<MilanServerOptions> options, TimeProvider time, ILogger<MatchmakingStore> logger,
        ServerNotice? notice = null, GalaxySettings? galaxy = null, RelayAllocator? relay = null, SearchSettings? search = null)
    {
        _options = options.Value;
        _relay = relay;
        _notice = notice;
        _galaxy = galaxy;
        _search = search;
        _time = time;
        _logger = logger;
        _startedAt = time.GetUtcNow();
        _discoveryWork = new DiscoveryWorkBudget(_options, time);
    }

    #region Hosts

    public Outcome<CreateLobbyResponse> CreateLobby(CreateLobbyRequest request, IPAddress? source, string? install = null)
    {
        if (ValidateGameVersion(request.GameVersion) is { } versionFailure)
        {
            return versionFailure;
        }

        if (BlockedVersionFailure(request.GameVersion) is { } blockedFailure)
        {
            return blockedFailure;
        }

        if (ValidateSnapshot(request.State, out LobbySnapshot state) is { } stateFailure)
        {
            return stateFailure;
        }

        if (state.MemberIds!.Count != 0)
        {
            return Failures.Invalid("A new lobby cannot have admitted reservation IDs.");
        }

        DateTimeOffset now = _time.GetUtcNow();
        string sourceKey = NetworkAddresses.AccountingKey(source);
        string hostKey = Secrets.NewKey();
        Lobby lobby;
        UdpTicket udpTicket;

        lock (_lock)
        {
            if (_lobbies.Count >= _options.MaxLobbies)
            {
                SweepLocked(now);
                if (_lobbies.Count >= _options.MaxLobbies)
                {
                    return Failures.ServerFull;
                }
            }
            if (_lobbies.Values.Count(l => l.SourceKey == sourceKey && l.ExpiresAt > now) >= _options.MaxLobbiesPerAddress)
            {
                return Failures.AddressLimit;
            }

            RequesterLocked(sourceKey, install, now);
            lobby = new Lobby
            {
                Id = NewUniqueId(_lobbies),
                Sequence = ++_nextLobbySequence,
                HostKeyHash = Secrets.Hash(hostKey),
                GameVersion = request.GameVersion,
                SourceKey = sourceKey,
                HostInstall = install,
                InviteCode = NewUniqueInviteCode(),
                State = state,
                WaitingSince = now,
                InProgressSince = state.Phase == MatchPhase.InProgress ? now : null,
                PublicAddress = NetworkAddresses.PublicIPv4(source),
                ExpiresAt = now.AddSeconds(_options.LobbyLeaseSeconds),
                Relay = request.Relay,
            };
            _lobbies.Add(lobby.Id, lobby);
            _lobbiesByInvite.Add(lobby.InviteCode, lobby);
            _lobbiesCreated++;
            udpTicket = NewUdpTicketLocked(lobby, null, out UInt128 ticketId);
            lobby.UdpTicketId = ticketId;
            InheritHostFailuresLocked(lobby, now);
        }

        _logger.LogInformation("Created lobby {LobbyId} ({Privacy}, {Phase}, {Joinable}, {Players}/{MaxPlayers}), game version {GameVersion}.",
            lobby.Id, state.IsPrivate ? "private" : "public", state.Phase, state.Joinable ? "joinable" : "not joinable",
            state.PlayerCount, state.MaxPlayers, request.GameVersion);

        return new CreateLobbyResponse
        {
            LobbyId = lobby.Id,
            HostKey = hostKey,
            InviteCode = Secrets.FormatInviteCode(lobby.InviteCode),
            Revision = state.Revision,
            ExpiresAt = lobby.ExpiresAt,
            HeartbeatSeconds = _options.HeartbeatSeconds,
            UdpTicket = udpTicket,
        };
    }

    // Both prompt setting changes and the periodic heartbeat use this full-state report.
    public Outcome<LobbyStateResponse> ReportLobbyState(string lobbyId, string? hostKey, LobbySnapshot snapshot, IPAddress? source)
    {
        if (ValidateSnapshot(snapshot, out LobbySnapshot state) is { } stateFailure)
        {
            return stateFailure;
        }

        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetHostLobby(lobbyId, hostKey, now, arrived: true, out Lobby? lobby, out Failure failure))
            {
                return failure;
            }

            // Tooling may omit the roster to leave it unchanged. An explicit [] revokes
            // all members; protocol-2 game clients always report their complete roster.
            if (snapshot.MemberIds is null)
            {
                state = state with { MemberIds = lobby.State.MemberIds };
            }

            bool stale = state.Revision < lobby.State.Revision;
            if (state.Revision == lobby.State.Revision && !SameContent(state, lobby.State))
            {
                return Failures.RevisionConflict;
            }

            if (!stale)
            {
                if (!SameContent(state, lobby.State))
                {
                    SignalLocked(lobby);
                }
                // Back in the lobby after a match: it queues behind lobbies already waiting.
                if (state.Phase == MatchPhase.Lobby && lobby.State.Phase != MatchPhase.Lobby)
                {
                    lobby.WaitingSince = now;
                }
                if (state.Phase == MatchPhase.InProgress && lobby.State.Phase != MatchPhase.InProgress)
                {
                    lobby.InProgressSince = now;
                }

                if (state.Phase != lobby.State.Phase || state.Joinable != lobby.State.Joinable || state.IsPrivate != lobby.State.IsPrivate)
                {
                    _logger.LogInformation("Lobby {LobbyId} is now {Phase}, {Joinable}, {Privacy} ({Players}/{MaxPlayers}).",
                        lobby.Id, state.Phase, state.Joinable ? "joinable" : "not joinable", state.IsPrivate ? "private" : "public",
                        state.PlayerCount, state.MaxPlayers);
                }
                lobby.State = state;

                // Only the listen host's explicit roster admits joiners and releases
                // their pending slots; omitted/removed IDs cannot gain privileges.
                ReconcileMembersLocked(lobby, state.MemberIds!, now);

                // The new host's first report brings its own game port and LAN addresses,
                // so the members it is waiting for can now be sent to it.
                if (lobby.Migration is { Stage: MigrationStage.Handoff })
                {
                    lobby.Migration = null;
                    _hostMigrationsCompleted++;
                    SignalLocked(lobby);
                    _logger.LogInformation("Lobby {LobbyId}: the new host is up.", lobby.Id);
                }
            }

            IPAddress? publicAddress = NetworkAddresses.PublicIPv4(source);
            if (publicAddress is not null && !publicAddress.Equals(lobby.PublicAddress))
            {
                lobby.PublicAddress = publicAddress;
                SignalLocked(lobby);
            }
            lobby.ExpiresAt = now.AddSeconds(_options.LobbyLeaseSeconds);
            LobbyReachability reachability = ReachabilityOf(lobby, now, out int failedJoins);
            return new LobbyStateResponse(lobby.State.Revision, stale, lobby.ExpiresAt, reachability, failedJoins);
        }
    }

    // A host leaving a lobby that still has members hands it to one of them instead: they
    // lose the connection at the same moment and report it.
    public Failure? DeleteLobby(string lobbyId, string? hostKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetHostLobby(lobbyId, hostKey, now, arrived: false, out Lobby? lobby, out Failure failure))
            {
                return failure;
            }

            if (PossibleReporters(lobby) > 0)
            {
                // Notify player is leaving
                RecordDepartureLocked(lobby, new Departure { MemberId = null, Install = lobby.HostInstall, SourceKey = lobby.SourceKey, At = now });
                if (lobby.Migration is null)
                {
                    StartCheckLocked(lobby, now);
                }

                DeclareHostLostLocked(lobby, now, "left");
                AdvanceMigrationLocked(lobby, now);
                return null;
            }

            RemoveLobbyLocked(lobby);
        }

        _logger.LogInformation("Deleted lobby {LobbyId}.", lobbyId);
        return null;
    }

    public Outcome<InviteResponse> RotateInviteCode(string lobbyId, string? hostKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetHostLobby(lobbyId, hostKey, now, arrived: true, out Lobby? lobby, out Failure failure))
            {
                return failure;
            }

            _lobbiesByInvite.Remove(lobby.InviteCode);
            lobby.InviteCode = NewUniqueInviteCode();
            _lobbiesByInvite.Add(lobby.InviteCode, lobby);
            return new InviteResponse(Secrets.FormatInviteCode(lobby.InviteCode));
        }
    }

    #endregion

    #region Quick match

    public Outcome<CreateSearchResponse> CreateSearch(SearchRequest request, IPAddress? source, string? install = null)
    {
        if (ValidateGameVersion(request.GameVersion) is { } versionFailure)
        {
            return versionFailure;
        }

        if (BlockedVersionFailure(request.GameVersion) is { } blockedFailure)
        {
            return blockedFailure;
        }

        if (request.MapId < GameSettingIds.AnyMap || request.EnemyModeId < 0 || request.DifficultyId < 0)
        {
            return Failures.Invalid("Search filters must be a setting ID or the matching Any sentinel.");
        }

        if (request.ExcludeLobbyIds is { Count: > MaxExcludedLobbies })
        {
            return Failures.Invalid($"At most {MaxExcludedLobbies} lobbies may be excluded.");
        }

        if (request.ExcludeLobbyIds?.Any(id => !Secrets.IsId(id)) == true)
        {
            return Failures.Invalid("Excluded lobby IDs must be valid 22-character lobby IDs.");
        }

        if (ValidateNat(request.NatMapping, null) is { } natFailure)
        {
            return natFailure;
        }

        DateTimeOffset now = _time.GetUtcNow();
        string sourceKey = NetworkAddresses.AccountingKey(source);
        string searchKey = Secrets.NewKey();

        lock (_lock)
        {
            if (_searches.Count >= _options.MaxSearches)
            {
                SweepLocked(now);
                if (_searches.Count >= _options.MaxSearches)
                {
                    return Failures.ServerFull;
                }
            }
            if (_searches.Values.Count(s => s.SourceKey == sourceKey && s.State == SearchState.Searching)
                >= _options.MaxSearchesPerAddress)
            {
                return Failures.AddressLimit;
            }

            Search search = new()
            {
                Id = NewUniqueId(_searches),
                KeyHash = Secrets.Hash(searchKey),
                Request = request,
                Excluded = request.ExcludeLobbyIds?.ToHashSet(StringComparer.Ordinal) ?? [],
                Player = RequesterLocked(sourceKey, install, now),
                SourceKey = sourceKey,
                PublicAddress = NetworkAddresses.PublicIPv4(source),
                CreatedAt = now,
                Deadline = now.AddSeconds(_options.SearchSeconds),
                InProgressRoll = InProgressRoll(),
            };
            // With no open lobby at the player's difficulty, matches in progress qualify at
            // once. Otherwise the lobbies get the hold first, even if their map or enemy does not fit yet.
            int hold = Timings.InProgressAfter(request);
            search.InProgressFrom = _lobbies.Values.Any(l => l.State.Phase == MatchPhase.Lobby && IsOpenTo(l, search, now))
                ? now.AddSeconds(hold)
                : now;
            _searches.Add(search.Id, search);
            _searchesStarted++;
            // MilanHost sends lobbies to exclude which we can use to determine
            // failed joins
            foreach (string excludedId in search.Excluded)
            {
                if (_lobbies.TryGetValue(excludedId, out Lobby? excluded) && excluded.Abandoned.Remove(sourceKey, out DateTimeOffset at) && now - at <= AbandonedWindow)
                {
                    if (RecordJoinFailureLocked(excluded, sourceKey, now, "the host did not answer"))
                    {
                        _joinsFailedByNat[(int)PairOf(excluded, request.NatMapping, request.PortMapped)]++;
                    }
                }
            }
            string current = _notice?.ExpectedGameVersion ?? _options.ExpectedGameVersion;
            string? expectedVersion = current.Length > 0 && current != request.GameVersion ? current : null;
            _logger.LogInformation(
                "Search {SearchId} started: game version {GameVersion}{VersionNote}, map {MapId}, enemy {EnemyModeId}, difficulty {DifficultyId}, widen {Widen}, expanded lobbies {ExpandedLobbies}, matches in progress {InProgress}, in-progress roll {Roll:F2}.",
                search.Id, request.GameVersion, expectedVersion is null ? "" : $" (server expects {expectedVersion})",
                request.MapId, request.EnemyModeId, request.DifficultyId, request.Widen,
                request.ExpandedLobbies switch { true => "included", false => "excluded", null => "not sent" },
                search.InProgressFrom == now ? "allowed now (no open lobby)" : $"allowed after {hold} s (lobbies open)",
                search.InProgressRoll);

            Outcome<SearchStatus> status = EvaluateSearchLocked(search, now);
            if (status.Failure is { } failure)
            {
                _searches.Remove(search.Id);
                return failure;
            }
            return new CreateSearchResponse(search.Id, searchKey, status.Value, expectedVersion);
        }
    }

    public Outcome<SearchStatus> PollSearch(string searchId, string? searchKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetSearch(searchId, searchKey, now, out Search? search))
            {
                return Failures.SearchNotFound;
            }

            return EvaluateSearchLocked(search, now);
        }
    }

    // Cancelling a matched search also releases its reservation unless the joiner
    // already reported success.
    public Failure? CancelSearch(string searchId, string? searchKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetSearch(searchId, searchKey, now, out Search? search))
            {
                return Failures.SearchNotFound;
            }

            _searches.Remove(search.Id);
            if (search.Reservation is { } reservation && _reservations.ContainsKey(reservation.Id))
            {
                if (CouldBeFailedJoin(reservation))
                {
                    reservation.Lobby.Abandoned[reservation.SourceKey] = now;
                    TrimOldest(reservation.Lobby.Abandoned);
                }
                RemoveReservationLocked(reservation);
            }
        }

        _logger.LogInformation("Search {SearchId} cancelled.", searchId);
        return null;
    }

    public static SearchStage StageAt(TimeSpan elapsed, bool widen, SearchSettings.Values timings)
    {
        if (!widen || elapsed < TimeSpan.FromSeconds(timings.MapWidenSeconds))
        {
            return SearchStage.Exact;
        }

        return elapsed < TimeSpan.FromSeconds(timings.EnemyWidenSeconds) ? SearchStage.AnyMap : SearchStage.AnyMapAndEnemy;
    }

    // SearchPollMilliseconds, cut short so the next poll lands when the hold on matches in progress ends or the search widens.
    int PollAfterMilliseconds(Search search, SearchSettings.Values timings, DateTimeOffset now)
    {
        TimeSpan wait = TimeSpan.FromMilliseconds(_options.SearchPollMilliseconds);
        void Before(DateTimeOffset at)
        {
            if (at > now && at - now < wait)
            {
                wait = at - now;
            }
        }

        Before(search.InProgressFrom);
        if (search.Request.Widen)
        {
            Before(search.CreatedAt.AddSeconds(timings.MapWidenSeconds));
            Before(search.CreatedAt.AddSeconds(timings.EnemyWidenSeconds));
        }
        return Math.Max(100, (int)Math.Ceiling(wait.TotalMilliseconds));
    }

    Outcome<SearchStatus> EvaluateSearchLocked(Search search, DateTimeOffset now)
    {
        if (search.State != SearchState.Searching)
        {
            return search.Result!;
        }

        SearchSettings.Values timings = Timings;
        SearchStage stage = StageAt(now - search.CreatedAt, search.Request.Widen, timings);
        if (now >= search.Deadline)
        {
            // No automatic lobby creation: the client reports "no match found".
            search.State = SearchState.NoMatch;
            search.Result = new SearchStatus(SearchState.NoMatch, stage, search.Deadline, 0);
            _logger.LogInformation("Search {SearchId} found no match.", search.Id);
            return search.Result;
        }
        if (stage != search.Stage)
        {
            search.Stage = stage;
            _logger.LogInformation("Search {SearchId} widened to {Stage}.", search.Id, stage);
        }

        Lobby? best = null;
        LobbyReachability bestReachability = LobbyReachability.Unknown;
        (int, int, int, int, int, int, int, DateTimeOffset, long) bestRank = default;
        foreach (Lobby lobby in _lobbies.Values)
        {
            if (!IsSearchCandidate(lobby, search, stage, now))
            {
                continue;
            }

            LobbyReachability reachability = ReachabilityOf(lobby, now, out _);
            if (!AcceptsSearchJoiner(lobby, reachability, now))
            {
                continue;
            }

            (int, int, int, int, int, int, int, DateTimeOffset, long) rank = Rank(lobby, search, reachability, now);
            if (best is null || rank.CompareTo(bestRank) < 0)
            {
                best = lobby;
                bestReachability = reachability;
                bestRank = rank;
            }
        }

        if (best is null)
        {
            return new SearchStatus(SearchState.Searching, stage, search.Deadline, PollAfterMilliseconds(search, timings, now));
        }

        if (CountReservationsFrom(search.SourceKey, now) >= _options.MaxReservationsPerAddress)
        {
            return Failures.AddressLimit;
        }

        // Rolled before reservation as it changes match chances
        bool rolledInProgress = PrefersInProgress(best, search, now);
        JoinReservation reservation = CreateReservationLocked(new NewReservation
        {
            Lobby = best,
            SourceKey = search.SourceKey,
            Install = search.Player.Install,
            JoinerPublicAddress = search.PublicAddress,
            JoinerRelay = search.Request.Relay,
        }, now, out Reservation record);
        search.Reservation = record;
        search.State = SearchState.Matched;
        search.Result = new SearchStatus(SearchState.Matched, stage, reservation.ExpiresAt, 0, reservation);
        _searchesMatched++;
        if (bestReachability == LobbyReachability.Unreachable)
        {
            best.LastProbeAt = now;
            _logger.LogInformation("Search {SearchId} matched lobby {LobbyId} at stage {Stage}, player matched to determine if suspect lobby is actually reachable", search.Id, best.Id, stage);
        }
        else if (rolledInProgress)
        {
            _logger.LogInformation("Search {SearchId} matched lobby {LobbyId} at stage {Stage}, a match in progress on wave {Wave} that the in-progress roll put first.", search.Id, best.Id, stage, WaveOf(best, now));
        }
        else
        {
            _logger.LogInformation("Search {SearchId} matched lobby {LobbyId} at stage {Stage}.", search.Id, best.Id, stage);
        }
        return search.Result;
    }

    // Whether this player could ever be matched to the lobby, before the map and enemy
    // filters that widen. Private lobbies never appear in search, extraction is
    // invite-only, difficulty never widens, a lobby changing hosts waits for its own,
    // expanded lobbies need the player's consent, and a lobby the player just left or was
    // kicked from is left out.
    bool IsOpenTo(Lobby lobby, Search search, DateTimeOffset now)
    {
        LobbySnapshot state = lobby.State;
        SearchRequest request = search.Request;
        return lobby.ExpiresAt > now
            && lobby.Migration is null
            && !state.IsPrivate
            && state.Joinable
            && IsSearchableSize(state)
            && (request.ExpandedLobbies != false || !IsExpanded(state))
            && state.Phase is (MatchPhase.Lobby or MatchPhase.InProgress)
            && (request.DifficultyId == GameSettingIds.AnyDifficulty || state.DifficultyId == request.DifficultyId)
            && lobby.GameVersion == request.GameVersion
            && !search.Excluded.Contains(lobby.Id)
            && Occupancy(lobby, now) < state.MaxPlayers
            && !HasLeftRecently(lobby, search.Player, now)
            && NatRisk(lobby, request) is not null;
    }

    /// <summary>
    /// How likely a direct connection between client and host is to fail, using lobby's known state and request mappings.
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="request"></param>
    /// <returns></returns>
    static int? NatRisk(Lobby lobby, SearchRequest request)
    {
        LobbySnapshot state = lobby.State;
        if (state.MappedPort is not null)
        {
            // We're good
            return 0;
        }

        bool host = state.NatMapping == NatMapping.Dependent;
        bool player = request.NatMapping == NatMapping.Dependent;
        if (host && player)
        {
            // Not so good
            return request.PortMapped ? 2 : null;
        }
        return host || player ? 1 : 0;
    }

    /// <summary>
    /// Returns true if the player has recently left the given lobby
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="player"></param>
    /// <param name="now"></param>
    /// <returns></returns>
    bool HasLeftRecently(Lobby lobby, Requester player, DateTimeOffset now)
    {
        foreach (Departure departure in lobby.Departures)
        {
            int seconds = departure.Kicked ? Math.Max(_options.KickBlockSeconds, _options.LeaveBlockSeconds) : _options.LeaveBlockSeconds;
            if (now - departure.At < TimeSpan.FromSeconds(seconds) && IsSamePlayer(departure, player))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns true if the given player was kicked recently from the given lobby
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="player"></param>
    /// <param name="now"></param>
    /// <returns></returns>
    bool WasKickedRecently(Lobby lobby, Requester player, DateTimeOffset now)
    {
        TimeSpan block = TimeSpan.FromSeconds(_options.KickBlockSeconds);
        return lobby.Departures.Any(d => d.Kicked && now - d.At < block && IsSamePlayer(d, player));
    }

    /// <summary>
    /// Determines if the departing player record is the same one
    /// </summary>
    /// <param name="departure"></param>
    /// <param name="player"></param>
    /// <returns></returns>
    static bool IsSamePlayer(Departure departure, Requester player) => (departure.Install is not null && departure.Install == player.Install) || (departure.SourceKey == player.SourceKey && (player.Install is null || player.InstallFirstSeen >= departure.At));

    bool IsSearchCandidate(Lobby lobby, Search search, SearchStage stage, DateTimeOffset now)
    {
        LobbySnapshot state = lobby.State;
        SearchRequest request = search.Request;

        // A match the roll put first skips the hold that gives open lobbies the first chance.
        if (!IsOpenTo(lobby, search, now) || (state.Phase == MatchPhase.InProgress && now < search.InProgressFrom && !PrefersInProgress(lobby, search, now)))
        {
            return false;
        }

        // Filters compare the selected setting, so a Random map lobby never satisfies a
        // specific map, and Random Faction or Coalition match by mode ID rather than the
        // faction currently in play.
        bool mapMatches = stage >= SearchStage.AnyMap || request.MapId == GameSettingIds.AnyMap || state.MapId == request.MapId;
        bool enemyMatches = stage >= SearchStage.AnyMapAndEnemy || request.EnemyModeId == GameSettingIds.AnyEnemy
            || state.EnemyModeId == request.EnemyModeId;
        return mapMatches && enemyMatches;
    }

    // Lower sorts first: lobbies players could not connect to last, then hosts whose NAT is less
    // likely to let this player in (see NatRisk), then matches in progress the roll put first (fewest players first),
    // open lobbies, other matches in progress, closer matches to the player's original filters, a lobby someone
    // has joined before one nobody has, earlier waves, and then the lobby that has waited longest
    (int Demoted, int NatRisk, int Phase, int Crew, int NegativeSpecificity, int Unproven, int Wave, DateTimeOffset WaitingSince, long Sequence) Rank(Lobby lobby, Search search, LobbyReachability reachability, DateTimeOffset now)
    {
        LobbySnapshot state = lobby.State;
        SearchRequest request = search.Request;
        bool rolled = PrefersInProgress(lobby, search, now);
        int phase = rolled ? 0 : state.Phase == MatchPhase.Lobby ? 1 : 2;
        int specificity = 0;
        if (request.MapId != GameSettingIds.AnyMap && state.MapId == request.MapId)
        {
            specificity++;
        }

        if (request.EnemyModeId != GameSettingIds.AnyEnemy && state.EnemyModeId == request.EnemyModeId)
        {
            specificity++;
        }

        bool enabled = _options.Reachability.Enabled;
        int demoted = !enabled ? 0 : reachability switch
        {
            LobbyReachability.Suspect => 1,
            LobbyReachability.Unreachable => 2,
            _ => 0,
        };
        int unproven = enabled && reachability != LobbyReachability.Proven ? 1 : 0;
        return (demoted, NatRisk(lobby, request) ?? 3, phase, rolled ? Occupancy(lobby, now) : 0, -specificity, unproven, WaveOf(lobby, now), lobby.WaitingSince, lobby.Sequence);
    }

    /// <summary>
    /// Gets the wave the lobby is on
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="now"></param>
    /// <returns></returns>
    int WaveOf(Lobby lobby, DateTimeOffset now)
    {
        LobbySnapshot state = lobby.State;
        if (state.Phase != MatchPhase.InProgress)
        {
            // In lobby
            return 0;
        }
        if (state.WaveNumber > 0)
        {
            // Lobby has reported its wave number
            return state.WaveNumber;
        }

        // Estimate based on in porgress time
        TimeSpan running = now - (lobby.InProgressSince ?? lobby.WaitingSince);
        return 1 + (int)Math.Max(0, running.TotalSeconds / _options.EstimatedWaveSeconds);
    }

    /// <summary>
    /// Chance that the given lobby is offered up early for matchmaking 
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="now"></param>
    /// <returns></returns>
    double InProgressChance(Lobby lobby, DateTimeOffset now)
    {
        if (lobby.State.Phase != MatchPhase.InProgress)
        {
            return 0;
        }

        long points = _options.InProgressChancePercent - (long)_options.InProgressChanceDropPerWave * (WaveOf(lobby, now) - 1);
        double crew = Math.Clamp((StandardLobbySize - Occupancy(lobby, now)) / 2.0, 0, 1);
        return Math.Max(0, points) / 100.0 * crew;
    }

    bool PrefersInProgress(Lobby lobby, Search search, DateTimeOffset now) => search.InProgressRoll < InProgressChance(lobby, now);

    // Lobbies with more slots than MaxSearchLobbySize are reachable by invite only.
    bool IsSearchableSize(LobbySnapshot state) => _options.MaxSearchLobbySize == 0 || state.MaxPlayers <= _options.MaxSearchLobbySize;

    static bool IsExpanded(LobbySnapshot state) => state.MaxPlayers > StandardLobbySize;

    // A lobby nobody from another network has joined takes one quick-match joiner at a time, so a
    // host that cannot be reached costs one player rather than several. An unreachable lobby only
    // takes one now and then, to see whether its host was fixed
    bool AcceptsSearchJoiner(Lobby lobby, LobbyReachability reachability, DateTimeOffset now)
    {
        MilanReachabilityOptions options = _options.Reachability;
        if (!options.Enabled || reachability == LobbyReachability.Proven)
        {
            // We're good
            return true;
        }
        if (lobby.Reservations.Count(r => r.ExpiresAt > now && r.JoinedAt is null && !r.Migration) >= options.UnprovenPendingJoins)
        {
            return false;
        }
        return reachability != LobbyReachability.Unreachable || now - lobby.LastProbeAt >= TimeSpan.FromSeconds(options.ProbeSeconds);
    }

    #endregion

    #region Invites and reservations

    public Outcome<JoinReservation> RedeemInvite(RedeemInviteRequest request, IPAddress? source, string? install = null)
    {
        if (ValidateGameVersion(request.GameVersion) is { } versionFailure)
        {
            return versionFailure;
        }

        if (BlockedVersionFailure(request.GameVersion) is { } blockedFailure)
        {
            return blockedFailure;
        }

        if (!Secrets.TryNormalizeInviteCode(request.InviteCode, out string code))
        {
            return Failures.InviteNotFound;
        }

        DateTimeOffset now = _time.GetUtcNow();
        string sourceKey = NetworkAddresses.AccountingKey(source);
        JoinReservation reservation;

        lock (_lock)
        {
            if (!_lobbiesByInvite.TryGetValue(code, out Lobby? lobby) || !IsLive(lobby, now))
            {
                return Failures.InviteNotFound;
            }

            LobbySnapshot state = lobby.State;
            if (lobby.GameVersion != request.GameVersion)
            {
                return Failures.VersionMismatch;
            }

            Requester player = RequesterLocked(sourceKey, install, now);
            if (WasKickedRecently(lobby, player, now))
            {
                _logger.LogInformation("Invite for lobby {LobbyId} refused - the player was kicked from it recently", lobby.Id);
                return Failures.Kicked;
            }
            // Invites work for private lobbies and during extraction, but not while the
            // lobby is changing hosts.
            if (!state.Joinable || state.Phase == MatchPhase.Complete || lobby.Migration is not null)
            {
                return Failures.LobbyNotJoinable;
            }

            if (Occupancy(lobby, now) >= state.MaxPlayers)
            {
                return Failures.LobbyFull;
            }

            if (CountReservationsFrom(sourceKey, now) >= _options.MaxReservationsPerAddress)
            {
                return Failures.AddressLimit;
            }

            reservation = CreateReservationLocked(new NewReservation
            {
                Lobby = lobby,
                SourceKey = sourceKey,
                Install = install,
                JoinerPublicAddress = NetworkAddresses.PublicIPv4(source),
                JoinerRelay = request.Relay,
            }, now, out _);
            _invitesRedeemed++;
        }

        _logger.LogInformation("Invite redeemed for lobby {LobbyId}.", reservation.Lobby.LobbyId);
        return reservation;
    }

    // The joiner reports that the host admitted it. The slot stays held until the
    // host's next current state report, which then includes the joiner in PlayerCount.
    public Failure? MarkReservationJoined(string reservationId, string? joinKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetReservation(reservationId, joinKey, now, out Reservation? reservation))
            {
                return TryGetActiveMember(reservationId, joinKey, now, out _) ? null : Failures.ReservationNotFound;
            }

            if (reservation.JoinedAt is null)
            {
                reservation.JoinedAt = now;
                SignalLocked(reservation.Lobby);
            }
            return null;
        }
    }

    public Failure? ReportJoinerCandidates(string reservationId, string? joinKey, JoinerCandidatesRequest request)
    {
        if (request.GamePort is < 1 or > 65535)
        {
            return Failures.Invalid("GamePort must be between 1 and 65535.");
        }

        if (ValidateLanAddresses(request.LanAddresses, out List<string> lanAddresses) is { } lanFailure)
        {
            return lanFailure;
        }

        if (ValidateNat(request.NatMapping, request.MappedPort) is { } natFailure)
        {
            return natFailure;
        }

        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetReservation(reservationId, joinKey, now, out Reservation? reservation))
            {
                // A member keeps reporting what it learns, for host elections.
                if (TryGetActiveMember(reservationId, joinKey, now, out Member? member))
                {
                    member.NatMapping = request.NatMapping;
                    member.PortMapped = request.MappedPort is not null;
                    return null;
                }
                return Failures.ReservationNotFound;
            }

            reservation.NatMapping = request.NatMapping;
            if (reservation.GamePort != request.GamePort || !reservation.LanAddresses.SequenceEqual(lanAddresses) || reservation.MappedPort != request.MappedPort)
            {
                reservation.GamePort = request.GamePort;
                reservation.LanAddresses = lanAddresses;
                reservation.MappedPort = request.MappedPort;
                SignalLocked(reservation.Lobby);
            }
            return null;
        }
    }

    #endregion

    #region Introductions

    // Host long-poll. Returns at once when the lobby's event version differs from
    // "after", otherwise when something changes or LongPollSeconds pass.
    public async Task<Outcome<IntroductionList>> PollIntroductionsAsync(string lobbyId, string? hostKey, long after,
        CancellationToken cancellationToken)
    {
        Task changed;
        lock (_lock)
        {
            if (!TryGetHostLobby(lobbyId, hostKey, _time.GetUtcNow(), arrived: true, out Lobby? lobby, out Failure failure))
            {
                return failure;
            }

            if (lobby.EventVersion != after)
            {
                return BuildIntroductionsLocked(lobby, _time.GetUtcNow());
            }

            changed = lobby.Changed.Task;
            if (!_activePolls.Add("host:" + lobbyId))
            {
                return Failures.PollBusy;
            }
        }

        await WaitForPollAsync("host:" + lobbyId, changed, TimeSpan.FromSeconds(_options.LongPollSeconds), cancellationToken);

        lock (_lock)
        {
            if (!TryGetHostLobby(lobbyId, hostKey, _time.GetUtcNow(), arrived: false, out Lobby? lobby, out Failure failure))
            {
                return failure;
            }

            return BuildIntroductionsLocked(lobby, _time.GetUtcNow());
        }
    }

    // Joiner long-poll for host candidate changes, with the same semantics.
    public async Task<Outcome<ReservationStatus>> PollReservationAsync(string reservationId, string? joinKey, long after,
        CancellationToken cancellationToken)
    {
        Task changed;
        lock (_lock)
        {
            if (!TryGetReservation(reservationId, joinKey, _time.GetUtcNow(), out Reservation? reservation))
            {
                return TryGetActiveMember(reservationId, joinKey, _time.GetUtcNow(), out Member? confirmed)
                    ? BuildConfirmedReservationStatus(confirmed) : Failures.ReservationNotFound;
            }

            if (reservation.Lobby.EventVersion != after)
            {
                return BuildReservationStatusLocked(reservation);
            }

            changed = reservation.Lobby.Changed.Task;
            if (!_activePolls.Add("reservation:" + reservationId))
            {
                return Failures.PollBusy;
            }
        }

        await WaitForPollAsync("reservation:" + reservationId, changed, TimeSpan.FromSeconds(_options.LongPollSeconds), cancellationToken);

        lock (_lock)
        {
            if (!TryGetReservation(reservationId, joinKey, _time.GetUtcNow(), out Reservation? reservation))
            {
                return TryGetActiveMember(reservationId, joinKey, _time.GetUtcNow(), out Member? confirmed)
                    ? BuildConfirmedReservationStatus(confirmed) : Failures.ReservationNotFound;
            }

            return BuildReservationStatusLocked(reservation);
        }
    }

    async Task WaitForChangeAsync(Task changed, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        try
        {
            await changed.WaitAsync(timeout, _time, wait.Token);
        }
        catch (TimeoutException)
        {
        }
        // On server shutdown, the poll answers immediately instead of holding up the web server stopping
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
    }

    async Task WaitForPollAsync(string key, Task changed, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try { await WaitForChangeAsync(changed, timeout, cancellationToken); }
        finally { lock (_lock)
            {
                _activePolls.Remove(key);
            }
        }
    }

    IntroductionList BuildIntroductionsLocked(Lobby lobby, DateTimeOffset now)
    {
        List<Introduction> introductions = [];
        foreach (Reservation reservation in lobby.Reservations)
        {
            if (reservation.ExpiresAt <= now)
            {
                continue;
            }

            List<EndpointCandidate> candidates = [];
            if (reservation.ObservedEndpoint is { } observed)
            {
                candidates.Add(new EndpointCandidate(observed.Address.ToString(), observed.Port, CandidateKind.PublicObserved));
                if (reservation.MappedPort is int mapped && mapped != observed.Port)
                {
                    candidates.Add(new EndpointCandidate(observed.Address.ToString(), mapped, CandidateKind.PublicMapped));
                }
            }

            if (reservation.GamePort is int port && CanShareLanCandidates(lobby, reservation))
            {
                foreach (string lanAddress in reservation.LanAddresses)
                {
                    candidates.Add(new EndpointCandidate(lanAddress, port, CandidateKind.Lan));
                }
            }

            introductions.Add(new Introduction
            {
                ReservationId = reservation.Id,
                TraversalKey = reservation.TraversalKey,
                JoinerCandidates = candidates,
                SamePublicAddress = SamePublicAddress(lobby, reservation),
                Joined = reservation.JoinedAt is not null,
                ExpiresAt = reservation.ExpiresAt,
                Relay = reservation.RelayOffers?.Host,
            });
        }
        return new IntroductionList(lobby.EventVersion, introductions);
    }

    ReservationStatus BuildReservationStatusLocked(Reservation reservation) =>
        new(reservation.Lobby.EventVersion, HostCandidates(reservation.Lobby, reservation), SamePublicAddress(reservation.Lobby, reservation),
            reservation.JoinedAt is not null, reservation.ExpiresAt, reservation.RelayOffers?.Joiner);

    // Host confirmation may arrive before the joiner finishes loading its map. A
    // pending poll must complete as joined, rather than making a real join look expired.
    static ReservationStatus BuildConfirmedReservationStatus(Member member) =>
        new(member.Lobby.EventVersion, HostCandidates(member.Lobby, member.PublicAddress),
            Equals(member.Lobby.ObservedEndpoint?.Address ?? member.Lobby.PublicAddress, member.PublicAddress),
            true, member.Lobby.ExpiresAt);

    #endregion

    #region Members and host migration

    // A member lost its connection to the host. The first report starts a check: the host
    // is woken from its long-poll and has HostChallengeSeconds to send anything. If it does,
    // the reporters lost their own connection. If not, or if the host has already left, the
    // server waits for the other members and hands the lobby to one of them.
    public Outcome<MigrationStatus> ReportHostLost(string memberId, string? memberKey, HostLostReport report)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetMember(memberId, memberKey, now, out Member? member))
            {
                return Failures.MemberNotFound;
            }

            Lobby lobby = member.Lobby;
            AdvanceMigrationLocked(lobby, now);
            // Too late: the lobby closed, or moved on without this member.
            if (lobby.Removed || (member.Outcome is null && !lobby.Members.Contains(member)))
            {
                return Failures.MemberNotFound;
            }

            if (member.Outcome is null && member.ReportedLostAt is null)
            {
                // A report while waiting for a new host's first report checks that host.
                if (lobby.Migration is null or { Stage: MigrationStage.Handoff })
                {
                    // The host proved itself moments ago, so there is nothing to check again.
                    if (lobby.HostConfirmedAliveAt is { } alive && now - alive < TimeSpan.FromSeconds(_options.HostChallengeSeconds))
                    {
                        SettleLocked(member, MigrationState.HostAlive, now);
                        return BuildMigrationStatusLocked(member);
                    }
                    StartCheckLocked(lobby, now);
                    _logger.LogInformation("Lobby {LobbyId}: a member lost the host; checking whether the host still answers.", lobby.Id);
                }
                member.ReportedLostAt = now;
                member.CanHost = report.CanHost;
                AdvanceMigrationLocked(lobby, now);
            }
            return BuildMigrationStatusLocked(member);
        }
    }

    // Member long-poll during a migration. It also returns when the current check or report
    // window ends, so the next step does not wait for another request.
    public async Task<Outcome<MigrationStatus>> PollMemberAsync(string memberId, string? memberKey, long after,
        CancellationToken cancellationToken)
    {
        Task changed;
        TimeSpan wait;
        lock (_lock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (!TryGetMember(memberId, memberKey, now, out Member? member))
            {
                return Failures.MemberNotFound;
            }

            AdvanceMigrationLocked(member.Lobby, now);
            if (member.Lobby.EventVersion != after)
            {
                return BuildMigrationStatusLocked(member);
            }

            changed = member.Lobby.Changed.Task;
            if (!_activePolls.Add("member:" + memberId))
            {
                return Failures.PollBusy;
            }

            wait = TimeSpan.FromSeconds(_options.LongPollSeconds);
            if (member.Lobby.Migration is { } migration && migration.Stage != MigrationStage.Handoff)
            {
                DateTimeOffset deadline = migration.Stage == MigrationStage.Checking ? migration.ChallengeDeadline : migration.ReportDeadline;
                wait = TimeSpan.FromTicks(Math.Clamp((deadline - now).Ticks, 0, wait.Ticks));
            }
        }

        await WaitForPollAsync("member:" + memberId, changed, wait, cancellationToken);

        lock (_lock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (!TryGetMember(memberId, memberKey, now, out Member? member))
            {
                return Failures.MemberNotFound;
            }
            AdvanceMigrationLocked(member.Lobby, now);
            return BuildMigrationStatusLocked(member);
        }
    }

    public Failure? LeaveLobby(string memberId, string? memberKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetMember(memberId, memberKey, now, out Member? member))
            {
                // An early disconnect can release its own unconfirmed reservation.
                if (!TryGetReservation(memberId, memberKey, now, out Reservation? pending))
                {
                    return Failures.MemberNotFound;
                }

                RemoveReservationLocked(pending);
                return null;
            }

            RecordDepartureLocked(member.Lobby, Departure.Of(member, now));
            RemoveMemberLocked(member);
            // A migration waiting for this member's report can go ahead without it.
            AdvanceMigrationLocked(member.Lobby, now);
            return null;
        }
    }

    /// <summary>
    /// Lobby is reporting a player has been kicked
    /// </summary>
    /// <param name="lobbyId"></param>
    /// <param name="hostKey"></param>
    /// <param name="request"></param>
    /// <returns></returns>
    public Failure? ReportKick(string lobbyId, string? hostKey, KickRequest request)
    {
        if (request.MemberId is { } requested && !Secrets.IsId(requested))
        {
            return Failures.Invalid("MemberId must be a reservation ID, or null when the host itself was kicked");
        }

        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            // A kicked host stops answering right after this report - it won't respond to host migration check
            if (!TryGetHostLobby(lobbyId, hostKey, now, arrived: request.MemberId is not null, out Lobby? lobby, out Failure failure))
            {
                return failure;
            }

            if (request.MemberId is not { } memberId)
            {
                RecordDepartureLocked(lobby, new Departure { MemberId = null, Install = lobby.HostInstall, SourceKey = lobby.SourceKey, At = now, Kicked = true });
                _logger.LogInformation("Lobby {LobbyId}: the host was kicked, it cannot rejoin for {Seconds}s", lobby.Id, _options.KickBlockSeconds);
                return null;
            }

            if (_members.TryGetValue(memberId, out Member? member) && member.Lobby == lobby)
            {
                RecordDepartureLocked(lobby, Departure.Of(member, now, kicked: true));
                RemoveMemberLocked(member);
                AdvanceMigrationLocked(lobby, now);
            }
            else if (_reservations.TryGetValue(memberId, out Reservation? reservation) && reservation.Lobby == lobby)
            {
                RecordDepartureLocked(lobby, new Departure { MemberId = reservation.Id, Install = reservation.Install, SourceKey = reservation.SourceKey, At = now, Kicked = true });
                RemoveReservationLocked(reservation);
            }
            else if (lobby.Departures.Find(d => d.MemberId == memberId) is { } departed)
            {
                departed.Kicked = true;
                departed.At = now;
            }
            else
            {
                return Failures.MemberNotFound;
            }

            _logger.LogInformation("Lobby {LobbyId}: the host kicked member {MemberId}, it cannot rejoin for {Seconds}s", lobby.Id, memberId, _options.KickBlockSeconds);
            return null;
        }
    }

    // A member asks for the invite code, to invite someone itself. The host's state says whether
    // members may (MemberInvites); the code is read each time, so a rotated code is never stale.
    public Outcome<InviteResponse> GetMemberInvite(string memberId, string? memberKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetMember(memberId, memberKey, now, out Member? member))
            {
                return Failures.MemberNotFound;
            }

            if (!member.Lobby.Members.Contains(member))
            {
                return Failures.MemberNotFound;
            }

            if (!member.Lobby.State.MemberInvites)
            {
                return Failures.InvitesHostOnly;
            }

            return new InviteResponse(Secrets.FormatInviteCode(member.Lobby.InviteCode));
        }
    }

    MigrationStatus BuildMigrationStatusLocked(Member member)
    {
        long version = member.Lobby.EventVersion;
        if (member.Outcome is { } outcome)
        {
            return new MigrationStatus(version, outcome, member.Handoff, member.Reservation);
        }

        return member.Lobby.Migration?.Stage switch
        {
            MigrationStage.Checking => new MigrationStatus(version, MigrationState.Checking),
            MigrationStage.Electing => new MigrationStatus(version, MigrationState.Electing),
            // A member that never reported only asks while the host is fine.
            _ => new MigrationStatus(version, MigrationState.HostAlive),
        };
    }

    // Only an authenticated host roster grants membership; joiner notices are provisional.
    void ReconcileMembersLocked(Lobby lobby, IReadOnlyList<string> ids, DateTimeOffset now)
    {
        HashSet<string> roster = new(ids, StringComparer.Ordinal);
        foreach (Member member in lobby.Members.Concat(lobby.SettledMembers.Where(m => m.Outcome == MigrationState.HostAlive))
            .Where(m => !roster.Contains(m.Id)).ToList())
        {
            RecordDepartureLocked(lobby, Departure.Of(member, now));
            RemoveMemberLocked(member);
        }

        foreach (string id in roster)
        {
            if (_members.TryGetValue(id, out Member? current) && current.Lobby == lobby)
            {
                continue;
            }

            if (_reservations.TryGetValue(id, out Reservation? admitted) && admitted.Lobby == lobby && admitted.ExpiresAt > now)
            {
                RecordJoinSuccessLocked(admitted, now);
                if (_relay?.IsUsed(admitted.Id) == true)
                {
                    _joinsCompletedViaRelay++;
                }
                AdmitMemberLocked(admitted);
                _joinsCompleted++;
                _joinsCompletedByNat[(int)PairOf(lobby, admitted.NatMapping, admitted.MappedPort is not null)]++;
            }
            // Unknown, expired, and foreign IDs never confer authority. A delayed
            // disconnect report must not prevent the rest of a valid heartbeat.
        }
    }

    /// <summary>
    /// 0 for a forwarded port or a NAT that keeps one public port, 1 when unknown, 2 for a symmetric NAT
    /// </summary>
    /// <param name="member"></param>
    /// <returns></returns>
    static int HostingRisk(Member member) => member.PortMapped || member.NatMapping == NatMapping.Independent ? 0 : member.NatMapping == NatMapping.Dependent ? 2 : 1;

    // Member records stay small: no ticket and no candidates.
    Member AdmitMemberLocked(Reservation reservation)
    {
        Lobby lobby = reservation.Lobby;
        Member member = new()
        {
            Id = reservation.Id,
            KeyHash = reservation.JoinKeyHash,
            Lobby = lobby,
            SourceKey = reservation.SourceKey,
            Install = reservation.Install,
            PublicAddress = reservation.ObservedEndpoint?.Address ?? reservation.PublicAddress,
            JoinedAt = reservation.JoinedAt ?? _time.GetUtcNow(),
            NatMapping = reservation.NatMapping,
            PortMapped = reservation.MappedPort is not null,
            Relay = reservation.Relay,
        };
        RemoveReservationLocked(reservation);

        // Members that disconnect without saying so are only dropped by a migration or when
        // the lobby closes, so a long-lived lobby keeps at most this many.
        int maxMembers = 2 * _options.MaxPlayersCeiling;
        if (lobby.Members.Count >= maxMembers)
        {
            RemoveMemberLocked(lobby.Members[0]);
        }

        lobby.Members.Add(member);
        _members[member.Id] = member;
        return member;
    }

    void RemoveMemberLocked(Member member)
    {
        _members.Remove(member.Id);
        member.Lobby.Members.Remove(member);
        member.Lobby.SettledMembers.Remove(member);
    }

    // Only host-confirmed members can report a lost host.
    static int PossibleReporters(Lobby lobby) =>
        lobby.Members.Count;

    void StartCheckLocked(Lobby lobby, DateTimeOffset now)
    {
        lobby.Migration = new Migration
        {
            StartedAt = now,
            ChallengeDeadline = now.AddSeconds(_options.HostChallengeSeconds),
        };
        // The lobby must outlive the check and the report window, whatever its lease says.
        DateTimeOffset needed = lobby.Migration.ChallengeDeadline.AddSeconds(_options.MigrationReportSeconds + 1);
        if (lobby.ExpiresAt < needed)
        {
            lobby.ExpiresAt = needed;
        }
        // Completes the host's pending long-poll: a host that is still there polls again at once.
        SignalLocked(lobby);
    }

    // The old host key stops working, and a later request with it gets host_replaced.
    void DeclareHostLostLocked(Lobby lobby, DateTimeOffset now, string how)
    {
        Migration migration = lobby.Migration!;
        migration.Stage = MigrationStage.Electing;
        migration.ReportDeadline = now.AddSeconds(_options.MigrationReportSeconds);
        DateTimeOffset needed = migration.ReportDeadline.AddSeconds(1);
        if (lobby.ExpiresAt < needed)
        {
            lobby.ExpiresAt = needed;
        }

        lobby.ReplacedHostKeyHashes.Add(lobby.HostKeyHash);
        if (lobby.ReplacedHostKeyHashes.Count > 4)
        {
            lobby.ReplacedHostKeyHashes.RemoveAt(0);
        }

        lobby.HostKeyHash = Secrets.Hash(Secrets.NewKey());
        SignalLocked(lobby);
        _logger.LogInformation("Lobby {LobbyId}: the host {How}; waiting for {Count} member(s) to report.",
            lobby.Id, how, PossibleReporters(lobby));
    }

    void AdvanceMigrationLocked(Lobby lobby, DateTimeOffset now)
    {
        if (lobby.Migration is not { } migration)
        {
            return;
        }

        if (migration.Stage == MigrationStage.Checking)
        {
            if (lobby.HostLastSeen > migration.StartedAt)
            {
                foreach (Member reporter in lobby.Members.Where(m => m.ReportedLostAt is not null).ToList())
                {
                    SettleLocked(reporter, MigrationState.HostAlive, now);
                }

                lobby.Migration = null;
                lobby.HostConfirmedAliveAt = now;
                SignalLocked(lobby);
                _logger.LogInformation("Lobby {LobbyId}: the host answered; the reporting member(s) lost their own connection.", lobby.Id);
                return;
            }
            if (now < migration.ChallengeDeadline)
            {
                return;
            }

            DeclareHostLostLocked(lobby, now, "stopped answering");
        }

        if (migration.Stage == MigrationStage.Electing
            && (now >= migration.ReportDeadline || lobby.Members.Count(m => m.ReportedLostAt is not null) >= PossibleReporters(lobby)))
        {
            ElectLocked(lobby, now);
        }
    }

    // Picks the new host among the members that reported: one that can host, then one whose NAT
    // lets others in most easily, then the one that joined first. Members that did not report are
    // gone, and so are reservations that were heading to the old host.
    void ElectLocked(Lobby lobby, DateTimeOffset now)
    {
        List<Member> reporters = [.. lobby.Members
            .Where(m => m.ReportedLostAt is not null)
            .OrderByDescending(m => m.CanHost)
            .ThenBy(HostingRisk)
            .ThenBy(m => m.JoinedAt)
            .ThenBy(m => m.Id, StringComparer.Ordinal)];
        foreach (Member silent in lobby.Members.Except(reporters).ToList())
        {
            RemoveMemberLocked(silent);
        }

        foreach (Reservation stale in lobby.Reservations.ToList())
        {
            RemoveReservationLocked(stale);
        }

        if (reporters.Count == 0)
        {
            RemoveLobbyLocked(lobby);
            _hostMigrationsFailed++;
            _logger.LogInformation("Lobby {LobbyId}: no member reported, so the lobby closed.", lobby.Id);
            return;
        }

        Member newHost = reporters[0];
        string hostKey = Secrets.NewKey();
        lobby.HostKeyHash = Secrets.Hash(hostKey);
        lobby.SourceKey = newHost.SourceKey;
        lobby.HostInstall = newHost.Install;
        lobby.Relay = newHost.Relay;
        lobby.PublicAddress = newHost.PublicAddress;
        lobby.ObservedEndpoint = null;
        _udpTickets.Remove(lobby.UdpTicketId);
        UdpTicket udpTicket = NewUdpTicketLocked(lobby, null, out UInt128 ticketId);
        lobby.UdpTicketId = ticketId;
        lobby.ExpiresAt = now.AddSeconds(_options.LobbyLeaseSeconds);
        lobby.Migration!.Stage = MigrationStage.Handoff;
        //Clear out lobby info
        lobby.JoinFailures.Clear();
        lobby.Abandoned.Clear();
        lobby.LastJoinedAt = null;
        lobby.LastProbeAt = DateTimeOffset.MinValue;
        InheritHostFailuresLocked(lobby, now);

        // Settling takes the reporters off the member list; each joins the new host as a new member.
        newHost.Handoff = new HostHandoff
        {
            LobbyId = lobby.Id,
            HostKey = hostKey,
            InviteCode = Secrets.FormatInviteCode(lobby.InviteCode),
            Revision = lobby.State.Revision,
            ExpiresAt = lobby.ExpiresAt,
            HeartbeatSeconds = _options.HeartbeatSeconds,
            UdpTicket = udpTicket,
            ExpectedPlayers = reporters.Count,
            State = lobby.State,
        };
        SettleLocked(newHost, MigrationState.NewHost, now);
        foreach (Member joiner in reporters.Skip(1))
        {
            joiner.Reservation = CreateReservationLocked(new NewReservation
            {
                Lobby = lobby,
                SourceKey = joiner.SourceKey,
                Install = joiner.Install,
                JoinerPublicAddress = joiner.PublicAddress,
                JoinerRelay = joiner.Relay,
                LifetimeSeconds = _options.MigrationJoinSeconds,
                Migration = true,
            }, now, out _);
            SettleLocked(joiner, MigrationState.JoinNewHost, now);
        }
        SignalLocked(lobby);
        _hostMigrationsStarted++;
        _logger.LogInformation("Lobby {LobbyId}: member {MemberId} is the new host; {Count} member(s) will join it.",
            lobby.Id, newHost.Id, reporters.Count - 1);
    }

    // The member keeps answering polls with this outcome until it is swept.
    void SettleLocked(Member member, MigrationState outcome, DateTimeOffset now)
    {
        member.Outcome = outcome;
        member.SettledAt = now;
        member.ReportedLostAt = null;
        member.Lobby.Members.Remove(member);
        if (member.Lobby.SettledMembers.Count >= 2 * _options.MaxPlayersCeiling)
        {
            RemoveMemberLocked(member.Lobby.SettledMembers[0]);
        }

        member.Lobby.SettledMembers.Add(member);
    }

    #endregion

    #region UDP endpoint discovery

    // Returns the response length to send back, or 0 to drop the datagram silently. The NAT test
    // port only answers: the endpoint it sees is for the client to compare, not a candidate.
    public int HandleDiscovery(ReadOnlySpan<byte> packet, IPEndPoint source, Span<byte> response, DiscoveryPort port = DiscoveryPort.Primary)
    {
        if (!DiscoveryPacket.TryReadRequest(packet, out DiscoveryPacket.BindingRequest request)
            || NetworkAddresses.PublicIPv4(source.Address) is not { } sourceAddress)
        {
            return 0;
        }

        IPEndPoint observed = new(sourceAddress, source.Port);
        if (!_discoveryWork.TryEnter(NetworkAddresses.AccountingKey(sourceAddress)))
        {
            return 0;
        }

        DateTimeOffset now = _time.GetUtcNow();
        UdpTicketRecord? ticket;
        lock (_lock)
        {
            if (!_udpTickets.TryGetValue(request.TicketId, out ticket) || !CanAcceptDiscovery(ticket, request.Sequence, now, port))
            {
                return 0;
            }
        }
        // The secret is immutable. Expiry/removal/another packet may race verification,
        // so recheck the record and all acceptance conditions before committing it.
        if (!DiscoveryPacket.VerifyRequestTag(packet, ticket.Secret))
        {
            return 0;
        }

        lock (_lock)
        {
            now = _time.GetUtcNow();
            if (!_udpTickets.TryGetValue(request.TicketId, out UdpTicketRecord? current) || current != ticket
                || !CanAcceptDiscovery(ticket, request.Sequence, now, port))
            {
                return 0;
            }

            if (port == DiscoveryPort.NatTest)
            {
                ticket.NatTestLastSequence = request.Sequence;
                ticket.NatTestLastAcceptedAt = now;
            }
            else
            {
                ticket.LastSequence = request.Sequence;
                ticket.LastAcceptedAt = now;
                RecordObservedLocked(ticket, observed);
            }
        }
        DiscoveryPacket.WriteResponse(response, request.TicketId, request.Sequence, observed, ticket.Secret);
        return DiscoveryPacket.ResponseLength;
    }

    void RecordObservedLocked(UdpTicketRecord ticket, IPEndPoint observed)
    {
        if (ticket.Reservation is { } reservation)
        {
            if (!observed.Equals(reservation.ObservedEndpoint))
            {
                reservation.ObservedEndpoint = observed;
                SignalLocked(ticket.Lobby);
            }
        }
        else if (!observed.Equals(ticket.Lobby.ObservedEndpoint))
        {
            ticket.Lobby.ObservedEndpoint = observed;
            SignalLocked(ticket.Lobby);
        }
    }

    bool CanAcceptDiscovery(UdpTicketRecord ticket, ulong sequence, DateTimeOffset now, DiscoveryPort port) =>
        sequence > (port == DiscoveryPort.NatTest ? ticket.NatTestLastSequence : ticket.LastSequence)
        && now - (port == DiscoveryPort.NatTest ? ticket.NatTestLastAcceptedAt : ticket.LastAcceptedAt)
            >= TimeSpan.FromMilliseconds(_options.DiscoveryMinIntervalMilliseconds)
        && !ticket.Lobby.Removed && ticket.Lobby.ExpiresAt > now
        && (ticket.Reservation is null || ticket.Reservation.ExpiresAt > now);

    public Failure? CancelReservation(string reservationId, string? joinKey)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!TryGetReservation(reservationId, joinKey, now, out Reservation? reservation))
            {
                return Failures.ReservationNotFound;
            }

            RemoveReservationLocked(reservation);
            return null;
        }
    }

    // What CreateReservationLocked needs to know about the joiner and the reservation it gets.
    sealed class NewReservation
    {
        public required Lobby Lobby { get; init; }
        public required string SourceKey { get; init; }
        public string? Install { get; init; }
        public required IPAddress? JoinerPublicAddress { get; init; }
        // ReservationSeconds when null.
        public int? LifetimeSeconds { get; init; }
        public bool Migration { get; init; }
        // If the joiner's game can use a relay offer
        public bool JoinerRelay { get; init; }
    }

    JoinReservation CreateReservationLocked(NewReservation request, DateTimeOffset now, out Reservation record)
    {
        Lobby lobby = request.Lobby;
        string joinKey = Secrets.NewKey();
        record = new Reservation
        {
            Id = NewUniqueId(_reservations),
            JoinKeyHash = Secrets.Hash(joinKey),
            Lobby = lobby,
            SourceKey = request.SourceKey,
            Install = request.Install,
            PublicAddress = request.JoinerPublicAddress,
            TraversalKey = Secrets.NewKey(),
            ExpiresAt = now.AddSeconds(request.LifetimeSeconds ?? _options.ReservationSeconds),
            Migration = request.Migration,
            Relay = request.JoinerRelay,
        };
        if (lobby.Relay && request.JoinerRelay && _relay is not null)
        {
            record.RelayOffers = _relay.TryAllocate(record.Id, now);
        }
        _reservations.Add(record.Id, record);
        lobby.Reservations.Add(record);
        UdpTicket udpTicket = NewUdpTicketLocked(lobby, record, out UInt128 ticketId);
        record.UdpTicketId = ticketId;
        SignalLocked(lobby);

        LobbySnapshot state = lobby.State;
        LobbySummary summary = new()
        {
            LobbyId = lobby.Id,
            MapId = state.MapId,
            EnemyModeId = state.EnemyModeId,
            DifficultyId = state.DifficultyId,
            PlayerCount = state.PlayerCount,
            MaxPlayers = state.MaxPlayers,
            Phase = state.Phase,
            WaveNumber = state.WaveNumber,
        };
        return new JoinReservation
        {
            ReservationId = record.Id,
            JoinKey = joinKey,
            Lobby = summary,
            HostCandidates = HostCandidates(lobby, record),
            SamePublicAddress = SamePublicAddress(lobby, record),
            ExpiresAt = record.ExpiresAt,
            UdpTicket = udpTicket,
            TraversalKey = record.TraversalKey,
            Relay = record.RelayOffers?.Joiner,
        };
    }

    // Observed mapping first, then the router's forward and the unverified forward guess if they
    // differ, then LAN. None while the lobby changes hosts: until the new host reports, they are the old one's.
    static List<EndpointCandidate> HostCandidates(Lobby lobby, Reservation reservation)
        => HostCandidates(lobby, reservation.ObservedEndpoint?.Address ?? reservation.PublicAddress);

    static List<EndpointCandidate> HostCandidates(Lobby lobby, IPAddress? peerAddress)
    {
        LobbySnapshot state = lobby.State;
        List<EndpointCandidate> candidates = [];
        if (lobby.Migration is not null)
        {
            return candidates;
        }

        int? mappedPort = null;
        if (lobby.ObservedEndpoint is { } observed)
        {
            candidates.Add(new EndpointCandidate(observed.Address.ToString(), observed.Port, CandidateKind.PublicObserved));
            if (state.MappedPort is int mapped && mapped != observed.Port)
            {
                mappedPort = mapped;
                candidates.Add(new EndpointCandidate(observed.Address.ToString(), mapped, CandidateKind.PublicMapped));
            }
        }

        if (lobby.PublicAddress is not null
            && !(lobby.PublicAddress.Equals(lobby.ObservedEndpoint?.Address)
                && (state.GamePort == lobby.ObservedEndpoint.Port || state.GamePort == mappedPort)))
        {
            candidates.Add(new EndpointCandidate(lobby.PublicAddress.ToString(), state.GamePort, CandidateKind.PublicReported));
        }
        if (CanShareLanCandidates(lobby.ObservedEndpoint?.Address ?? lobby.PublicAddress, peerAddress))
        {
            foreach (string lanAddress in state.LanAddresses ?? [])
            {
                candidates.Add(new EndpointCandidate(lanAddress, state.GamePort, CandidateKind.Lan));
            }
        }

        return candidates;
    }

    static bool CanShareLanCandidates(Lobby lobby, Reservation reservation) =>
        CanShareLanCandidates(lobby.ObservedEndpoint?.Address ?? lobby.PublicAddress,
            reservation.ObservedEndpoint?.Address ?? reservation.PublicAddress);

    static bool CanShareLanCandidates(IPAddress? host, IPAddress? peer) =>
        host is not null && peer is not null
        && (host.Equals(peer) || (NetworkAddresses.IsLanAddress(host) && NetworkAddresses.IsLanAddress(peer)));

    // Compares the best-known public IPv4 of each side: the UDP-observed address when
    // present, otherwise the address of the control request.
    static bool SamePublicAddress(Lobby lobby, Reservation reservation)
    {
        IPAddress? host = lobby.ObservedEndpoint?.Address ?? lobby.PublicAddress;
        IPAddress? joiner = reservation.ObservedEndpoint?.Address ?? reservation.PublicAddress;
        return host is not null && host.Equals(joiner);
    }

    #endregion

    #region Reachability
    /// <summary>
    /// Returns the probable reachability of a lobby
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="now"></param>
    /// <param name="failures"></param>
    /// <returns></returns>
    LobbyReachability ReachabilityOf(Lobby lobby, DateTimeOffset now, out int failures)
    {
        MilanReachabilityOptions options = _options.Reachability;
        failures = CountJoinFailures(lobby, now);
        if (failures >= options.UnreachableAfterFailures)
        {
            return LobbyReachability.Unreachable;
        }
        if (failures >= options.SuspectAfterFailures)
        {
            return LobbyReachability.Suspect;
        }
        return lobby.LastJoinedAt is null ? LobbyReachability.Unknown : LobbyReachability.Proven;
    }

    int CountJoinFailures(Lobby lobby, DateTimeOffset now)
    {
        TimeSpan memory = TimeSpan.FromSeconds(_options.Reachability.FailureSeconds);
        int count = 0;
        foreach ((string joiner, DateTimeOffset at) in lobby.JoinFailures)
        {
            if (now - at < memory && !IsDiscountedJoiner(joiner, now))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// A player who fails to join a bunch of lobbies shouldn't count against lobbies who have people failing to join
    /// as it could be due to their crappy internet
    /// </summary>
    /// <param name="joiner"></param>
    /// <param name="now"></param>
    /// <returns></returns>
    bool IsDiscountedJoiner(string joiner, DateTimeOffset now)
    {
        if (!_joiners.TryGetValue(joiner, out JoinerRecord? record))
        {
            return false;
        }
        TimeSpan memory = TimeSpan.FromSeconds(_options.Reachability.FailureSeconds);
        if (record.LastJoinedAt is { } joined && now - joined < memory)
        {
            return false;
        }
        return record.FailedLobbies.Values.Count(at => now - at < memory) >= _options.Reachability.JoinerFailureLimit;
    }

    /// <summary>
    /// Is the given reservation a failed join?
    /// </summary>
    /// <param name="reservation"></param>
    /// <returns></returns>
    static bool CouldBeFailedJoin(Reservation reservation) =>
        // Not a migration
        !reservation.Migration
        // Reservation has no join time
        && reservation.JoinedAt is null
        // The lobby still exists
        && !reservation.Lobby.Removed
        // The lobby is not migrating
        && reservation.Lobby.Migration is null
        // Not the same public address (likely LAN)
        && !SamePublicAddress(reservation.Lobby, reservation);

    enum NatPair
    {
        NeitherDependent,
        OneDependent,
        BothDependent,
        Unknown,
    }

    // A forwarded port makes that side reachable whatever its mapping.
    static NatPair PairOf(Lobby lobby, NatMapping? joiner, bool joinerPortMapped)
    {
        bool hostForwarded = lobby.State.MappedPort is not null;
        if ((lobby.State.NatMapping is null && !hostForwarded) || (joiner is null && !joinerPortMapped))
        {
            return NatPair.Unknown;
        }

        int dependent = (!hostForwarded && lobby.State.NatMapping == NatMapping.Dependent ? 1 : 0)
            + (!joinerPortMapped && joiner == NatMapping.Dependent ? 1 : 0);
        return (NatPair)dependent;
    }

    sealed class NatTally
    {
        public int Independent, Dependent, Unknown, PortMapped;

        public void Add(NatMapping? mapping, bool portMapped)
        {
            switch (mapping)
            {
                case NatMapping.Independent:
                    Independent++;
                    break;
                case NatMapping.Dependent:
                    Dependent++;
                    break;
                default:
                    Unknown++;
                    break;
            }
            if (portMapped)
            {
                PortMapped++;
            }
        }

        public NatCounts ToCounts() => new(Independent, Dependent, Unknown, PortMapped);
    }

    // False when the failure was not counted.
    bool RecordJoinFailureLocked(Lobby lobby, string joiner, DateTimeOffset now, string how)
    {
        if (lobby.Removed)
        {
            // Lobby is gone, joins don't count here
            return false;
        }

        LobbyReachability before = ReachabilityOf(lobby, now, out _);
        lobby.JoinFailures[joiner] = now;
        TrimOldest(lobby.JoinFailures);
        if (!_joiners.TryGetValue(joiner, out JoinerRecord? record) && _joiners.Count < MaxTrackedAddresses)
        {
            record = new JoinerRecord();
            _joiners.Add(joiner, record);
        }
        if (record is not null)
        {
            record.FailedLobbies[lobby.Id] = now;
            TrimOldest(record.FailedLobbies);
        }
        _joinsFailed++;

        LobbyReachability after = ReachabilityOf(lobby, now, out int failures);
        // The first test of an unreachable lobby waits a full ProbeSeconds.
        if (after == LobbyReachability.Unreachable && before != LobbyReachability.Unreachable)
        {
            lobby.LastProbeAt = now;
        }
        if (after != before && after >= LobbyReachability.Suspect)
        {
            _logger.LogWarning("Lobby {LobbyId} is now {Reachability}: {Count} players from other networks could not connect since its last successful join ({How}).", lobby.Id, after, failures, how);
        }
        else
        {
            _logger.LogInformation("Lobby {LobbyId}: a player could not connect ({How}); {Count} counted since its last successful join.", lobby.Id, how, failures);
        }
        return true;
    }

    /// <summary>
    /// Record a succesful join to a lobby
    /// </summary>
    /// <param name="reservation"></param>
    /// <param name="now"></param>
    void RecordJoinSuccessLocked(Reservation reservation, DateTimeOffset now)
    {
        Lobby lobby = reservation.Lobby;
        if (SamePublicAddress(lobby, reservation))
        {
            return;
        }

        if (lobby.JoinFailures.Count > 0)
        {
            _logger.LogInformation("Lobby {LobbyId}: a player joined, so its earlier failed joins no longer count.", lobby.Id);
        }
        lobby.LastJoinedAt = now;
        lobby.JoinFailures.Clear();
        lobby.Abandoned.Clear();
        _hostFailures.Remove(lobby.SourceKey);
        if (!_joiners.TryGetValue(reservation.SourceKey, out JoinerRecord? record) && _joiners.Count < MaxTrackedAddresses)
        {
            record = new JoinerRecord();
            _joiners.Add(reservation.SourceKey, record);
        }
        if (record is not null)
        {
            record.LastJoinedAt = now;
        }
    }

    /// <summary>
    /// Transfer hosting keeps failed joins so you don't open a new poisoning lobby
    /// </summary>
    /// <param name="lobby"></param>
    void KeepHostFailuresLocked(Lobby lobby)
    {
        if (lobby.JoinFailures.Count == 0)
        {
            return;
        }
        if (!_hostFailures.TryGetValue(lobby.SourceKey, out Dictionary<string, DateTimeOffset>? kept))
        {
            if (_hostFailures.Count >= MaxTrackedAddresses)
            {
                return;
            }
            kept = new(StringComparer.Ordinal);
            _hostFailures.Add(lobby.SourceKey, kept);
        }
        foreach ((string joiner, DateTimeOffset at) in lobby.JoinFailures)
        {
            if (!kept.TryGetValue(joiner, out DateTimeOffset existing) || existing < at)
            {
                kept[joiner] = at;
            }
        }
        TrimOldest(kept);
    }

    void InheritHostFailuresLocked(Lobby lobby, DateTimeOffset now)
    {
        if (!_hostFailures.TryGetValue(lobby.SourceKey, out Dictionary<string, DateTimeOffset>? kept))
        {
            return;
        }
        TimeSpan memory = TimeSpan.FromSeconds(_options.Reachability.FailureSeconds);
        foreach ((string joiner, DateTimeOffset at) in kept)
        {
            if (now - at < memory)
            {
                lobby.JoinFailures[joiner] = at;
            }
        }
        if (lobby.JoinFailures.Count > 0)
        {
            LobbyReachability reachability = ReachabilityOf(lobby, now, out int failures);
            _logger.LogInformation("Lobby {LobbyId} starts {Reachability}: {Count} players could not connect to this host's earlier lobbies.",
                lobby.Id, reachability, failures);
        }
    }

    void SweepReachabilityLocked(DateTimeOffset now)
    {
        TimeSpan memory = TimeSpan.FromSeconds(_options.Reachability.FailureSeconds);
        foreach (Lobby lobby in _lobbies.Values)
        {
            RemoveOlderThan(lobby.JoinFailures, now - memory);
            RemoveOlderThan(lobby.Abandoned, now - AbandonedWindow);
        }
        foreach ((string joiner, JoinerRecord record) in _joiners.ToList())
        {
            RemoveOlderThan(record.FailedLobbies, now - memory);
            if (record.FailedLobbies.Count == 0 && (record.LastJoinedAt is not { } joined || now - joined >= memory))
            {
                _joiners.Remove(joiner);
            }
        }
        foreach ((string host, Dictionary<string, DateTimeOffset> kept) in _hostFailures.ToList())
        {
            RemoveOlderThan(kept, now - memory);
            if (kept.Count == 0)
            {
                _hostFailures.Remove(host);
            }
        }
    }

    static void RemoveOlderThan(Dictionary<string, DateTimeOffset> times, DateTimeOffset cutoff)
    {
        if (times.Count == 0)
        {
            return;
        }
        foreach (string key in times.Where(t => t.Value <= cutoff).Select(t => t.Key).ToList())
        {
            times.Remove(key);
        }
    }

    static void TrimOldest(Dictionary<string, DateTimeOffset> times)
    {
        while (times.Count > MaxTrackedPerRecord)
        {
            times.Remove(times.MinBy(t => t.Value).Key);
        }
    }

    #endregion

    #region Departures and installs

    public static string? NormalizeInstall(string? value) => value is { Length: >= MinInstallLength and <= MaxInstallLength } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')) ? value : null;


    /// <summary>
    /// Generates requester from given source key/install
    /// </summary>
    /// <param name="sourceKey"></param>
    /// <param name="install"></param>
    /// <param name="now"></param>
    /// <returns></returns>
    Requester RequesterLocked(string sourceKey, string? install, DateTimeOffset now)
    {
        if (install == null)
        {
            return new Requester(sourceKey, null, now);
        }

        if (_installs.TryGetValue(install, out InstallRecord? record))
        {
            record.LastSeen = now;
            return new Requester(sourceKey, install, record.FirstSeen);
        }

        if (_installs.Count < MaxTrackedInstalls)
        {
            _installs.Add(install, new InstallRecord { FirstSeen = now, LastSeen = now });
        }
        return new Requester(sourceKey, install, now);
    }


    /// <summary>
    /// Records a player leaving a lobby
    /// </summary>
    /// <param name="lobby"></param>
    /// <param name="departure"></param>
    static void RecordDepartureLocked(Lobby lobby, Departure departure)
    {
        if (departure.MemberId is not null && lobby.Departures.Find(d => d.MemberId == departure.MemberId) is { } earlier)
        {
            lobby.Departures.Remove(earlier);
            departure.Kicked |= earlier.Kicked;
        }

        lobby.Departures.Add(departure);
        // Added in time order, so the first is the oldest.
        if (lobby.Departures.Count > MaxTrackedPerRecord)
        {
            lobby.Departures.RemoveAt(0);
        }
    }

    /// <summary>
    /// Cleans up the departures list
    /// </summary>
    /// <param name="now"></param>
    void SweepDeparturesLocked(DateTimeOffset now)
    {
        TimeSpan left = TimeSpan.FromSeconds(_options.LeaveBlockSeconds);
        TimeSpan kicked = TimeSpan.FromSeconds(Math.Max(_options.KickBlockSeconds, _options.LeaveBlockSeconds));
        left = left > KickReportGrace ? left : KickReportGrace;
        kicked = kicked > KickReportGrace ? kicked : KickReportGrace;
        foreach (Lobby lobby in _lobbies.Values)
        {
            if (lobby.Departures.Count > 0)
            {
                lobby.Departures.RemoveAll(d => now - d.At >= (d.Kicked ? kicked : left));
            }
        }

        if (now < _nextInstallSweep)
        {
            return;
        }
        _nextInstallSweep = now + InstallSweepInterval;
        foreach (string install in _installs.Where(i => now - i.Value.LastSeen >= InstallMemory).Select(i => i.Key).ToList())
        {
            _installs.Remove(install);
        }
    }

    #endregion

    #region Statistics

    // Served from a snapshot at most Stats.CacheSeconds old, so polling costs one pass over the
    // lobbies per interval however many clients ask.
    public ServerStats GetStats()
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_stats is null || now - _stats.GeneratedAt >= TimeSpan.FromSeconds(_options.Stats.CacheSeconds))
            {
                _stats = BuildStatsLocked(now);
            }

            return _stats;
        }
    }

    /// <summary>
    /// Snapshot of lobby data for a specific game version
    /// </summary>
    sealed record GalaxySnapshot(DateTimeOffset GeneratedAt, GalaxySettings.Values Settings, IReadOnlyDictionary<string, GalaxyStats> Versions, GalaxyStats Empty);

    /// <summary>
    /// Gets the galaxy stats for one game version, rebuilding them when stale or the live settings changed,
    /// otherwise returning the cached version
    /// </summary>
    public GalaxyStats GetGalaxyStats(string gameVersion)
    {
        DateTimeOffset now = _time.GetUtcNow();
        GalaxySettings.Values options = _galaxy?.Current ?? GalaxySettings.DefaultValues;
        lock (_lock)
        {
            if (_galaxyStats is null || _galaxyStats.Settings != options || now - _galaxyStats.GeneratedAt >= TimeSpan.FromSeconds(options.CacheSeconds))
            {
                _galaxyStats = BuildGalaxyStatsLocked(now, options);
            }

            return _galaxyStats.Versions.GetValueOrDefault(gameVersion) ?? _galaxyStats.Empty;
        }
    }

    /// <summary>
    /// Builds galaxy stats. Must run within a lock so we don't get a race condition
    /// </summary>
    GalaxySnapshot BuildGalaxyStatsLocked(DateTimeOffset now, GalaxySettings.Values options)
    {
        Dictionary<string, (int Players, SortedDictionary<int, (int Lobbies, int Players)> Maps)> versions = new(StringComparer.Ordinal);
        foreach (Lobby lobby in _lobbies.Values)
        {
            // Ignore removed or expired lobbies
            if (lobby.Removed || lobby.ExpiresAt <= now)
            {
                continue;
            }

            if (!versions.TryGetValue(lobby.GameVersion, out var version))
            {
                version = (0, []);
            }

            LobbySnapshot state = lobby.State;
            version.Players += state.PlayerCount;
            // Random map doesn't have a zone until match becomes in-progress
            int mapId = PlayedMapId(state);
            if (mapId > 0)
            {
                (int Lobbies, int Players) count = version.Maps.GetValueOrDefault(mapId);
                version.Maps[mapId] = (count.Lobbies + 1, count.Players + state.PlayerCount);
            }

            versions[lobby.GameVersion] = version;
        }

        GalaxyTint? tint = options.FullPopulation > 0 ? new GalaxyTint(options.FullPopulation, options.MaxBaseTint) : null;
        GalaxyStats Stats(int players, IEnumerable<KeyValuePair<int, (int Lobbies, int Players)>> maps) => new()
        {
            GeneratedAt = now,
            RefreshSeconds = options.CacheSeconds,
            Players = players,
            Maps = maps.Select(m => new GalaxyMapStats(m.Key, m.Value.Lobbies, m.Value.Players)).ToArray(),
            Tint = tint,
        };

        return new GalaxySnapshot(now, options, versions.ToDictionary(v => v.Key, v => Stats(v.Value.Players, v.Value.Maps), StringComparer.Ordinal), Stats(0, []));
    }

    static int PlayedMapId(LobbySnapshot state) => state.ResolvedMapId is > 0 ? state.ResolvedMapId.Value : state.MapId;

    static int PlayedEnemyId(LobbySnapshot state) => state.ResolvedEnemyId is > 0 ? state.ResolvedEnemyId.Value : state.EnemyModeId;

    // Reported waves only - WaveOf's time-based guess is fine for ranking but not for showing players
    static int ReportedWave(LobbySnapshot state) => state.Phase == MatchPhase.Lobby ? 0 : Math.Max(0, state.WaveNumber);

    ServerStats BuildStatsLocked(DateTimeOffset now)
    {
        int lobbies = 0, players = 0, capacity = 0;
        int publicLobbies = 0, friendsLobbies = 0, privateLobbies = 0, openLobbies = 0, openExpandedLobbies = 0;
        int waiting = 0, inProgress = 0, migrations = 0, suspect = 0, unreachable = 0;
        Dictionary<string, int> versions = new(StringComparer.Ordinal);
        Dictionary<int, int> sizes = [];
        Dictionary<int, int> difficulties = [];
        Dictionary<int, int> maps = [];
        Dictionary<int, int> enemies = [];
        Dictionary<int, int> waves = [];
        Dictionary<int, (int Lobbies, int Players)> publicFill = [];
        Dictionary<LobbyGroup, int> groups = [];
        NatTally natHosts = new(), natJoiners = new(), natSearching = new();
        foreach (Lobby lobby in _lobbies.Values)
        {
            // Not IsLive: that removes an expired lobby, which this loop cannot allow.
            if (lobby.Removed || lobby.ExpiresAt <= now)
            {
                continue;
            }

            LobbySnapshot state = lobby.State;
            lobbies++;
            natHosts.Add(state.NatMapping, state.MappedPort is not null);
            foreach (Member member in lobby.Members)
            {
                natJoiners.Add(member.NatMapping, member.PortMapped);
            }
            players += state.PlayerCount;
            sizes[state.PlayerCount] = sizes.GetValueOrDefault(state.PlayerCount) + 1;
            difficulties[state.DifficultyId] = difficulties.GetValueOrDefault(state.DifficultyId) + 1;
            int mapId = PlayedMapId(state);
            int enemyId = PlayedEnemyId(state);
            maps[mapId] = maps.GetValueOrDefault(mapId) + 1;
            enemies[enemyId] = enemies.GetValueOrDefault(enemyId) + 1;
            int wave = ReportedWave(state);
            if (state.Phase != MatchPhase.Lobby)
            {
                waves[wave] = waves.GetValueOrDefault(wave) + 1;
            }
            capacity += state.MaxPlayers;
            // What a search can match
            bool open = !state.IsPrivate && state.Joinable && lobby.Migration is null && IsSearchableSize(state) && Occupancy(lobby, now) < state.MaxPlayers;
            LobbyGroup group = new()
            {
                Privacy = !state.IsPrivate ? LobbyPrivacy.Public : state.MemberInvites ? LobbyPrivacy.Friends : LobbyPrivacy.Private,
                InProgress = state.Phase != MatchPhase.Lobby,
                Open = open,
                DifficultyId = state.DifficultyId,
                MapId = mapId,
                EnemyId = enemyId,
                Wave = wave,
                MaxPlayers = state.MaxPlayers,
                PlayerCount = state.PlayerCount,
            };
            groups[group] = groups.GetValueOrDefault(group) + 1;
            if (!state.IsPrivate)
            {
                publicLobbies++;
                (int Lobbies, int Players) fill = publicFill.GetValueOrDefault(state.MaxPlayers);
                publicFill[state.MaxPlayers] = (fill.Lobbies + 1, fill.Players + state.PlayerCount);
                if (open)
                {
                    if (IsExpanded(state))
                    {
                        openExpandedLobbies++;
                    }
                    else
                    {
                        openLobbies++;
                    }
                }
            }
            else if (state.MemberInvites)
            {
                friendsLobbies++;
            }
            else
            {
                privateLobbies++;
            }
            if (state.Phase == MatchPhase.Lobby)
            {
                waiting++;
            }
            else
            {
                inProgress++;
            }

            if (lobby.Migration is not null)
            {
                migrations++;
            }

            LobbyReachability reachability = ReachabilityOf(lobby, now, out _);
            if (reachability == LobbyReachability.Suspect)
            {
                suspect++;
            }
            else if (reachability == LobbyReachability.Unreachable)
            {
                unreachable++;
            }
            versions[lobby.GameVersion] = versions.GetValueOrDefault(lobby.GameVersion) + 1;
        }

        _peakPlayers = Math.Max(_peakPlayers, players);
        _peakLobbies = Math.Max(_peakLobbies, lobbies);

        int searching = 0;
        foreach (Search search in _searches.Values.Where(s => s.State == SearchState.Searching && s.Deadline > now))
        {
            searching++;
            natSearching.Add(search.Request.NatMapping, search.Request.PortMapped);
        }
        int? idle = _options.Stats.Presence ? _presence.Values.Count(p => p.ExpiresAt > now) : null;
        StatsTotals totals = new()
        {
            LobbiesCreated = _lobbiesCreated,
            LobbiesExpired = _lobbiesExpired,
            SearchesStarted = _searchesStarted,
            SearchesMatched = _searchesMatched,
            InvitesRedeemed = _invitesRedeemed,
            JoinsCompleted = _joinsCompleted,
            HostMigrationsStarted = _hostMigrationsStarted,
            HostMigrationsCompleted = _hostMigrationsCompleted,
            HostMigrationsFailed = _hostMigrationsFailed,
            JoinsFailed = _joinsFailed,
            BlockedVersionRequests = Interlocked.Read(ref _blockedVersionRequests),
            JoinsCompletedOneDependent = _joinsCompletedByNat[(int)NatPair.OneDependent],
            JoinsFailedOneDependent = _joinsFailedByNat[(int)NatPair.OneDependent],
            JoinsCompletedBothDependent = _joinsCompletedByNat[(int)NatPair.BothDependent],
            JoinsFailedBothDependent = _joinsFailedByNat[(int)NatPair.BothDependent],
            JoinsCompletedNatUnknown = _joinsCompletedByNat[(int)NatPair.Unknown],
            JoinsFailedNatUnknown = _joinsFailedByNat[(int)NatPair.Unknown],
            RelaySessionsAllocated = _relay?.Totals.Allocated ?? 0,
            RelaySessionsUsed = _relay?.Totals.Used ?? 0,
            JoinsCompletedViaRelay = _joinsCompletedViaRelay,
        };
        StatsDetails details = new()
        {
            StartedAt = _startedAt,
            UptimeSeconds = (long)(now - _startedAt).TotalSeconds,
            Lobbies = lobbies,
            FriendsLobbies = friendsLobbies,
            PrivateLobbies = privateLobbies,
            LobbiesWaiting = waiting,
            LobbiesInProgress = inProgress,
            PlayerCapacity = capacity,
            PendingJoins = _reservations.Values.Count(r => r.JoinedAt is null && r.ExpiresAt > now),
            HostMigrations = migrations,
            PeakPlayers = _peakPlayers,
            PeakLobbies = _peakLobbies,
            Totals = totals,
            GameVersions = versions.OrderByDescending(v => v.Value).ThenBy(v => v.Key, StringComparer.Ordinal).Take(20)
                .ToDictionary(v => v.Key, v => v.Value),
            SuspectLobbies = suspect,
            UnreachableLobbies = unreachable,
            LobbiesByPlayers = sizes.OrderBy(s => s.Key).ToDictionary(s => s.Key, s => s.Value),
            LobbiesByDifficulty = difficulties.OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value),
            LobbiesByMap = maps.OrderBy(m => m.Key).ToDictionary(m => m.Key, m => m.Value),
            LobbiesByEnemy = enemies.OrderBy(e => e.Key).ToDictionary(e => e.Key, e => e.Value),
            LobbiesByWave = waves.OrderBy(w => w.Key).ToDictionary(w => w.Key, w => w.Value),
            PublicFillBySize = publicFill.OrderBy(f => f.Key).ToDictionary(f => f.Key, f => new LobbySizeFill(f.Value.Lobbies,
                f.Value.Players, f.Key * f.Value.Lobbies, Math.Round(100.0 * f.Value.Players / (f.Key * f.Value.Lobbies), 1))),
            LobbyGroups = groups.Select(g => g.Key with { Lobbies = g.Value }).ToArray(),
            Nat = new NatStats
            {
                Hosts = natHosts.ToCounts(),
                Joiners = natJoiners.ToCounts(),
                Searching = natSearching.ToCounts(),
            },
            Relay = _relay is { HasPorts: true } ? _relay.Stats(now) : null,
        };
        return new ServerStats
        {
            GeneratedAt = now,
            Players = players,
            Searching = searching,
            PublicLobbies = publicLobbies,
            OpenLobbies = openLobbies,
            OpenExpandedLobbies = openExpandedLobbies,
            Idle = idle,
            Online = idle is null ? null : players + searching + idle,
            Details = details,
        };
    }

    // Peaks are sampled with the sweep, so they do not depend on anyone asking for statistics.
    void SamplePeaksLocked(DateTimeOffset now)
    {
        int lobbies = 0, players = 0;
        foreach (Lobby lobby in _lobbies.Values)
        {
            if (lobby.Removed || lobby.ExpiresAt <= now)
            {
                continue;
            }

            lobbies++;
            players += lobby.State.PlayerCount;
        }
        _peakPlayers = Math.Max(_peakPlayers, players);
        _peakLobbies = Math.Max(_peakLobbies, lobbies);
    }

    // A game in no lobby and no search says it is still running. All the server keeps is the ID
    // the game made up for this run and its address group, for the per-address cap. A report
    // lasts two intervals and a little more, so one lost report does not drop the game.
    public Failure? ReportPresence(string clientId, IPAddress? source)
    {
        if (!_options.Stats.Presence)
        {
            return Failures.PresenceDisabled;
        }

        if (!IsPresenceId(clientId))
        {
            return Failures.Invalid("The presence ID must be 16 to 64 characters of A-Z, a-z, 0-9, '-' and '_'.");
        }

        DateTimeOffset now = _time.GetUtcNow();
        DateTimeOffset expiresAt = now.AddSeconds(2 * _options.Stats.PresenceSeconds + 30);
        string sourceKey = NetworkAddresses.AccountingKey(source);
        lock (_lock)
        {
            if (_presence.TryGetValue(clientId, out PresenceRecord? record))
            {
                record.ExpiresAt = expiresAt;
                return null;
            }

            // Past a cap the report is dropped without an error: the count is best effort, and
            // the game could do nothing about it.
            if (_presence.Count >= _options.Stats.MaxPresence
                || _presenceBySource.GetValueOrDefault(sourceKey) >= _options.Stats.MaxPresencePerAddress)
            {
                return null;
            }
            _presence.Add(clientId, new PresenceRecord { SourceKey = sourceKey, ExpiresAt = expiresAt });
            _presenceBySource[sourceKey] = _presenceBySource.GetValueOrDefault(sourceKey) + 1;
            return null;
        }
    }

    // The game entered a lobby or a search, which count it from here on.
    public void ClearPresence(string clientId)
    {
        lock (_lock)
        {
            if (_presence.Remove(clientId, out PresenceRecord? record))
            {
                ReleasePresenceSourceLocked(record.SourceKey);
            }
        }
    }

    void SweepPresenceLocked(DateTimeOffset now)
    {
        foreach ((string clientId, PresenceRecord record) in _presence.Where(p => p.Value.ExpiresAt <= now).ToList())
        {
            _presence.Remove(clientId);
            ReleasePresenceSourceLocked(record.SourceKey);
        }
    }

    void ReleasePresenceSourceLocked(string sourceKey)
    {
        int left = _presenceBySource.GetValueOrDefault(sourceKey) - 1;
        if (left > 0)
        {
            _presenceBySource[sourceKey] = left;
        }
        else
        {
            _presenceBySource.Remove(sourceKey);
        }
    }

    static bool IsPresenceId(string clientId) =>
        clientId.Length is >= 16 and <= 64 && clientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    #endregion

    #region Expiry

    public void Sweep()
    {
        DateTimeOffset now = _time.GetUtcNow();
        int expiredLobbies;
        lock (_lock)
        {
            expiredLobbies = SweepLocked(now);
            _lobbiesExpired += expiredLobbies;
            SweepPresenceLocked(now);
            SamplePeaksLocked(now);
            _relay?.Sweep(now, id => _reservations.ContainsKey(id) ? RelayOwner.Pending
                : _members.ContainsKey(id) ? RelayOwner.Member : RelayOwner.Gone);
        }

        if (expiredLobbies > 0)
        {
            _logger.LogInformation("Expired {Count} lobbies after missed heartbeats.", expiredLobbies);
        }
    }

    int SweepLocked(DateTimeOffset now)
    {
        // Checks and report windows end on time even when no member is polling.
        foreach (Lobby lobby in _lobbies.Values.Where(l => l.Migration is not null).ToList())
        {
            AdvanceMigrationLocked(lobby, now);
        }

        List<Lobby> expiredLobbies = [.. _lobbies.Values.Where(l => l.ExpiresAt <= now)];
        foreach (Lobby lobby in expiredLobbies)
        {
            RemoveLobbyLocked(lobby);
        }

        // Unconfirmed reservations expire regardless of a joiner's claimed success. One that never
        // claimed it is a failed join
        foreach (Reservation reservation in _reservations.Values.Where(r => r.ExpiresAt <= now).ToList())
        {
            if (CouldBeFailedJoin(reservation))
            {
                if (RecordJoinFailureLocked(reservation.Lobby, reservation.SourceKey, now, "its reservation ran out"))
                {
                    _joinsFailedByNat[(int)PairOf(reservation.Lobby, reservation.NatMapping, reservation.MappedPort is not null)]++;
                }
            }

            RemoveReservationLocked(reservation);
        }
        SweepReachabilityLocked(now);
        SweepDeparturesLocked(now);

        // Settled members only need to answer polls until their next step is under way.
        TimeSpan settledRetention = TimeSpan.FromSeconds(_options.MigrationJoinSeconds);
        foreach (Member member in _members.Values.Where(m => (m.Outcome is not null && now - m.SettledAt >= settledRetention)
            || m.Lobby.Removed).ToList())
        {
            RemoveMemberLocked(member);
        }

        foreach (Search search in _searches.Values.Where(s => s.Deadline + SearchRetention <= now).ToList())
        {
            _searches.Remove(search.Id);
        }

        return expiredLobbies.Count;
    }

    #endregion

    #region Restart state (StoreStateFile)

    // True once StopForRestart ran; Program.cs then refuses /v1 requests with server_restarting.
    public bool IsStopped => _stopped;

    // Takes the lobbies to carry across a restart and releases waiting long-polls. Lobbies changing
    // hosts are left out, because the handoff holds the new host's key in plain form.
    internal SavedStore StopForRestart()
    {
        SavedStore saved;
        lock (_lock)
        {
            _stopped = true;
            DateTimeOffset now = _time.GetUtcNow();
            List<SavedLobby> lobbies = [];
            foreach (Lobby lobby in _lobbies.Values)
            {
                if (!lobby.Removed && lobby.ExpiresAt > now && lobby.Migration is null)
                {
                    lobbies.Add(SaveLobbyLocked(lobby, now));
                }
            }
            saved = new SavedStore(SavedStore.CurrentFormat, now, _nextLobbySequence, lobbies)
            {
                Installs = [.. _installs.Select(i => new SavedInstall(i.Key, i.Value.FirstSeen, i.Value.LastSeen))],
            };
        }
        _stopping.Cancel();
        return saved;
    }

    SavedLobby SaveLobbyLocked(Lobby lobby, DateTimeOffset now)
    {
        return new SavedLobby
        {
            Id = lobby.Id,
            Sequence = lobby.Sequence,
            HostKeyHash = lobby.HostKeyHash,
            ReplacedHostKeyHashes = [.. lobby.ReplacedHostKeyHashes],
            GameVersion = lobby.GameVersion,
            SourceKey = lobby.SourceKey,
            HostInstall = lobby.HostInstall,
            InviteCode = lobby.InviteCode,
            State = lobby.State,
            WaitingSince = lobby.WaitingSince,
            InProgressSince = lobby.InProgressSince,
            PublicAddress = lobby.PublicAddress?.ToString(),
            ExpiresAt = lobby.ExpiresAt,
            UdpTicket = SaveTicketLocked(lobby.UdpTicketId),
            ObservedEndpoint = lobby.ObservedEndpoint?.ToString(),
            EventVersion = lobby.EventVersion,
            HostLastSeen = lobby.HostLastSeen,
            HostConfirmedAliveAt = lobby.HostConfirmedAliveAt,
            JoinFailures = new Dictionary<string, DateTimeOffset>(lobby.JoinFailures, StringComparer.Ordinal),
            Abandoned = new Dictionary<string, DateTimeOffset>(lobby.Abandoned, StringComparer.Ordinal),
            LastJoinedAt = lobby.LastJoinedAt,
            LastProbeAt = lobby.LastProbeAt,
            Members = [.. lobby.Members.Select(SaveMember)],
            // Other outcomes belong to a migration, and migrations are not saved.
            SettledMembers = [.. lobby.SettledMembers.Where(m => m.Outcome == MigrationState.HostAlive).Select(SaveMember)],
            Reservations = [.. lobby.Reservations.Where(r => r.ExpiresAt > now).Select(SaveReservationLocked)],
            Departures = [.. lobby.Departures.Select(d => new SavedDeparture(d.MemberId, d.Install, d.SourceKey, d.At, d.Kicked))],
            Relay = lobby.Relay,
        };
    }

    SavedReservation SaveReservationLocked(Reservation reservation)
    {
        return new SavedReservation
        {
            Id = reservation.Id,
            JoinKeyHash = reservation.JoinKeyHash,
            SourceKey = reservation.SourceKey,
            Install = reservation.Install,
            PublicAddress = reservation.PublicAddress?.ToString(),
            TraversalKey = reservation.TraversalKey,
            ExpiresAt = reservation.ExpiresAt,
            Migration = reservation.Migration,
            JoinedAt = reservation.JoinedAt,
            UdpTicket = SaveTicketLocked(reservation.UdpTicketId),
            ObservedEndpoint = reservation.ObservedEndpoint?.ToString(),
            GamePort = reservation.GamePort,
            LanAddresses = [.. reservation.LanAddresses],
            NatMapping = reservation.NatMapping,
            MappedPort = reservation.MappedPort,
            Relay = reservation.Relay,
        };
    }

    static SavedMember SaveMember(Member member)
    {
        return new SavedMember
        {
            Id = member.Id,
            KeyHash = member.KeyHash,
            SourceKey = member.SourceKey,
            Install = member.Install,
            PublicAddress = member.PublicAddress?.ToString(),
            JoinedAt = member.JoinedAt,
            SettledAt = member.SettledAt,
            NatMapping = member.NatMapping,
            PortMapped = member.PortMapped,
            Relay = member.Relay,
        };
    }

    SavedUdpTicket? SaveTicketLocked(UInt128 id) =>
        _udpTickets.TryGetValue(id, out UdpTicketRecord? ticket) ? new SavedUdpTicket(id, ticket.Secret, ticket.LastSequence) : null;

    // At startup, before any request. Every time moves on by the downtime, so hosts are not dropped
    // for the reports they could not send. Returns how many lobbies were restored.
    internal int Restore(SavedStore saved)
    {
        DateTimeOffset now = _time.GetUtcNow();
        TimeSpan down = now > saved.SavedAt ? now - saved.SavedAt : TimeSpan.Zero;
        DateTimeOffset Shift(DateTimeOffset time) => time == DateTimeOffset.MinValue ? time : time + down;
        DateTimeOffset? ShiftOptional(DateTimeOffset? time) => time is { } value ? Shift(value) : null;
        static IPAddress? Address(string? text) => text is null ? null : IPAddress.Parse(text);
        static IPEndPoint? Endpoint(string? text) => text is null ? null : IPEndPoint.Parse(text);

        // Everything is built before anything is added, so a damaged file leaves the store empty.
        List<(Lobby Lobby, List<(UInt128 Id, UdpTicketRecord Record)> Tickets)> restored = [];
        foreach (SavedLobby s in saved.Lobbies)
        {
            if (!Secrets.IsId(s.Id) || !Secrets.TryNormalizeInviteCode(s.InviteCode, out string code) || code != s.InviteCode
                || Shift(s.ExpiresAt) <= now)
            {
                continue;
            }

            Lobby lobby = new()
            {
                Id = s.Id,
                Sequence = s.Sequence,
                HostKeyHash = s.HostKeyHash,
                GameVersion = s.GameVersion,
                SourceKey = s.SourceKey,
                HostInstall = NormalizeInstall(s.HostInstall),
                InviteCode = s.InviteCode,
                State = s.State,
                WaitingSince = Shift(s.WaitingSince),
                // Not shifted: the match kept playing while the server was down.
                InProgressSince = s.InProgressSince,
                PublicAddress = Address(s.PublicAddress),
                ExpiresAt = Shift(s.ExpiresAt),
                ObservedEndpoint = Endpoint(s.ObservedEndpoint),
                EventVersion = s.EventVersion,
                HostLastSeen = Shift(s.HostLastSeen),
                HostConfirmedAliveAt = ShiftOptional(s.HostConfirmedAliveAt),
                LastJoinedAt = ShiftOptional(s.LastJoinedAt),
                LastProbeAt = Shift(s.LastProbeAt),
                Relay = s.Relay,
            };
            lobby.ReplacedHostKeyHashes.AddRange(s.ReplacedHostKeyHashes);
            foreach ((string joiner, DateTimeOffset at) in s.JoinFailures)
            {
                lobby.JoinFailures[joiner] = Shift(at);
            }

            foreach ((string joiner, DateTimeOffset at) in s.Abandoned)
            {
                lobby.Abandoned[joiner] = Shift(at);
            }

            foreach (SavedDeparture d in s.Departures.TakeLast(MaxTrackedPerRecord))
            {
                lobby.Departures.Add(new Departure { MemberId = d.MemberId, Install = NormalizeInstall(d.Install), SourceKey = d.SourceKey, At = Shift(d.At), Kicked = d.Kicked });
            }

            List<(UInt128 Id, UdpTicketRecord Record)> tickets = [];
            if (s.UdpTicket is { } lobbyTicket)
            {
                lobby.UdpTicketId = lobbyTicket.Id;
                tickets.Add((lobbyTicket.Id, new UdpTicketRecord { Secret = lobbyTicket.Secret, Lobby = lobby, Reservation = null, LastSequence = lobbyTicket.LastSequence }));
            }
            foreach (SavedMember m in s.Members)
            {
                lobby.Members.Add(RestoreMember(m, lobby, null));
            }

            foreach (SavedMember m in s.SettledMembers)
            {
                lobby.SettledMembers.Add(RestoreMember(m, lobby, MigrationState.HostAlive));
            }

            foreach (SavedReservation r in s.Reservations)
            {
                if (Shift(r.ExpiresAt) <= now)
                {
                    continue;
                }

                Reservation reservation = new()
                {
                    Id = r.Id,
                    JoinKeyHash = r.JoinKeyHash,
                    Lobby = lobby,
                    SourceKey = r.SourceKey,
                    Install = NormalizeInstall(r.Install),
                    PublicAddress = Address(r.PublicAddress),
                    TraversalKey = r.TraversalKey,
                    ExpiresAt = Shift(r.ExpiresAt),
                    Migration = r.Migration,
                    JoinedAt = ShiftOptional(r.JoinedAt),
                    ObservedEndpoint = Endpoint(r.ObservedEndpoint),
                    GamePort = r.GamePort,
                    LanAddresses = [.. r.LanAddresses],
                    NatMapping = r.NatMapping,
                    MappedPort = r.MappedPort,
                    Relay = r.Relay,
                };
                if (r.UdpTicket is { } ticket)
                {
                    reservation.UdpTicketId = ticket.Id;
                    tickets.Add((ticket.Id, new UdpTicketRecord { Secret = ticket.Secret, Lobby = lobby, Reservation = reservation, LastSequence = ticket.LastSequence }));
                }
                lobby.Reservations.Add(reservation);
            }
            restored.Add((lobby, tickets));
        }

        Member RestoreMember(SavedMember m, Lobby lobby, MigrationState? outcome) => new()
        {
            Id = m.Id,
            KeyHash = m.KeyHash,
            Lobby = lobby,
            SourceKey = m.SourceKey,
            Install = NormalizeInstall(m.Install),
            PublicAddress = Address(m.PublicAddress),
            JoinedAt = Shift(m.JoinedAt),
            Outcome = outcome,
            SettledAt = Shift(m.SettledAt),
            NatMapping = m.NatMapping,
            PortMapped = m.PortMapped,
            Relay = m.Relay,
        };

        int count = 0;
        lock (_lock)
        {
            foreach ((Lobby lobby, List<(UInt128 Id, UdpTicketRecord Record)> tickets) in restored)
            {
                if (_lobbies.ContainsKey(lobby.Id) || _lobbiesByInvite.ContainsKey(lobby.InviteCode))
                {
                    continue;
                }

                _lobbies.Add(lobby.Id, lobby);
                _lobbiesByInvite.Add(lobby.InviteCode, lobby);
                lobby.Reservations.RemoveAll(r => !_reservations.TryAdd(r.Id, r));
                lobby.Members.RemoveAll(m => !_members.TryAdd(m.Id, m));
                lobby.SettledMembers.RemoveAll(m => !_members.TryAdd(m.Id, m));
                foreach ((UInt128 id, UdpTicketRecord record) in tickets)
                {
                    if (record.Reservation is null || lobby.Reservations.Contains(record.Reservation))
                    {
                        _udpTickets.TryAdd(id, record);
                    }
                }
                _nextLobbySequence = Math.Max(_nextLobbySequence, lobby.Sequence);
                count++;
            }
            _nextLobbySequence = Math.Max(_nextLobbySequence, saved.NextLobbySequence);
        }
        return count;
    }

    /// <summary>
    /// Reinstates the installs list across server restarts
    /// </summary>
    /// <param name="saved"></param>
    /// <returns></returns>
    internal int RestoreInstalls(SavedStore saved)
    {
        DateTimeOffset now = _time.GetUtcNow();
        TimeSpan down = now > saved.SavedAt ? now - saved.SavedAt : TimeSpan.Zero;
        int count = 0;
        lock (_lock)
        {
            foreach (SavedInstall s in saved.Installs)
            {
                if (_installs.Count >= MaxTrackedInstalls)
                {
                    break;
                }

                if (NormalizeInstall(s.Install) is not { } install || now - (s.LastSeen + down) >= InstallMemory)
                {
                    continue;
                }

                if (_installs.TryAdd(install, new InstallRecord { FirstSeen = s.FirstSeen + down, LastSeen = s.LastSeen + down }))
                {
                    count++;
                }
            }
        }
        return count;
    }

    #endregion

    #region Helpers

    // A request that arrives with the host key shows the host is still there, which answers
    // a migration check. A long-poll re-checking its key after waiting does not: the host
    // sent nothing new. Neither does closing the lobby.
    bool TryGetHostLobby(string lobbyId, string? hostKey, DateTimeOffset now, bool arrived,
        [NotNullWhen(true)] out Lobby? lobby, out Failure failure)
    {
        failure = Failures.LobbyNotFound;
        if (!_lobbies.TryGetValue(lobbyId, out lobby) || !IsLive(lobby, now))
        {
            lobby = null;
            return false;
        }
        if (!Secrets.Matches(lobby.HostKeyHash, hostKey))
        {
            if (lobby.ReplacedHostKeyHashes.Any(hash => Secrets.Matches(hash, hostKey)))
            {
                failure = Failures.HostReplaced;
            }

            lobby = null;
            return false;
        }
        if (arrived)
        {
            lobby.HostLastSeen = now;
            AdvanceMigrationLocked(lobby, now);
        }
        return true;
    }

    // Reservation possession never grants membership.
    bool TryGetMember(string memberId, string? memberKey, DateTimeOffset now, [NotNullWhen(true)] out Member? member)
    {
        if (_members.TryGetValue(memberId, out member) && Secrets.Matches(member.KeyHash, memberKey)
            && !member.Lobby.Removed && IsLive(member.Lobby, now))
        {
            return true;
        }
        member = null;
        return false;
    }

    bool TryGetActiveMember(string id, string? key, DateTimeOffset now, [NotNullWhen(true)] out Member? member)
    {
        if (TryGetMember(id, key, now, out member) && member.Lobby.Members.Contains(member))
        {
            return true;
        }

        member = null;
        return false;
    }

    bool TryGetSearch(string searchId, string? searchKey, DateTimeOffset now, [NotNullWhen(true)] out Search? search)
    {
        if (!_searches.TryGetValue(searchId, out search)
            || search.Deadline + SearchRetention <= now
            || !Secrets.Matches(search.KeyHash, searchKey))
        {
            search = null;
            return false;
        }
        return true;
    }

    bool TryGetReservation(string reservationId, string? joinKey, DateTimeOffset now, [NotNullWhen(true)] out Reservation? reservation)
    {
        if (!_reservations.TryGetValue(reservationId, out reservation)
            || reservation.ExpiresAt <= now
            || !Secrets.Matches(reservation.JoinKeyHash, joinKey))
        {
            reservation = null;
            return false;
        }
        return true;
    }

    // Removes the lobby eagerly when its lease has run out.
    bool IsLive(Lobby lobby, DateTimeOffset now)
    {
        if (lobby.ExpiresAt > now)
        {
            return true;
        }

        RemoveLobbyLocked(lobby);
        return false;
    }

    static int Occupancy(Lobby lobby, DateTimeOffset now) =>
        lobby.State.PlayerCount + lobby.Reservations.Count(r => r.ExpiresAt > now);

    int CountReservationsFrom(string sourceKey, DateTimeOffset now) =>
        _reservations.Values.Count(r => r.SourceKey == sourceKey && r.ExpiresAt > now);

    void RemoveLobbyLocked(Lobby lobby)
    {
        if (!lobby.Removed)
        {
            KeepHostFailuresLocked(lobby);
        }
        lobby.Removed = true;
        _lobbies.Remove(lobby.Id);
        _lobbiesByInvite.Remove(lobby.InviteCode);
        _udpTickets.Remove(lobby.UdpTicketId);
        foreach (Reservation reservation in lobby.Reservations)
        {
            _reservations.Remove(reservation.Id);
            _udpTickets.Remove(reservation.UdpTicketId);
        }
        lobby.Reservations.Clear();
        foreach (Member member in lobby.Members)
        {
            _members.Remove(member.Id);
        }

        lobby.Members.Clear();
        foreach (Member member in lobby.SettledMembers)
        {
            _members.Remove(member.Id);
        }

        lobby.SettledMembers.Clear();
        // Wakes long-polls so they observe the removal.
        SignalLocked(lobby);
    }

    void RemoveReservationLocked(Reservation reservation)
    {
        _reservations.Remove(reservation.Id);
        _udpTickets.Remove(reservation.UdpTicketId);
        if (reservation.Lobby.Reservations.Remove(reservation))
        {
            SignalLocked(reservation.Lobby);
        }
    }

    static void SignalLocked(Lobby lobby)
    {
        lobby.EventVersion++;
        TaskCompletionSource changed = lobby.Changed;
        lobby.Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    UdpTicket NewUdpTicketLocked(Lobby lobby, Reservation? reservation, out UInt128 ticketId)
    {
        (UInt128 id, byte[] secret) = Secrets.NewUdpTicket();
        while (_udpTickets.ContainsKey(id))
        {
            (id, secret) = Secrets.NewUdpTicket();
        }

        _udpTickets.Add(id, new UdpTicketRecord { Secret = secret, Lobby = lobby, Reservation = reservation });
        ticketId = id;
        return Secrets.ToContract(id, secret);
    }

    static string NewUniqueId<T>(Dictionary<string, T> existing)
    {
        string id;
        do
        {
            id = Secrets.NewId();
        } while (existing.ContainsKey(id));
        return id;
    }

    string NewUniqueInviteCode()
    {
        string code;
        do
        {
            code = Secrets.NewInviteCode(_options.InviteCodeLength);
        } while (_lobbiesByInvite.ContainsKey(code));
        return code;
    }

    internal static Failure? ValidateGameVersion(string? version)
    {
        if (string.IsNullOrEmpty(version) || version.Length > MaxGameVersionLength || version.Any(c => c is < '!' or > '~'))
        {
            return Failures.Invalid($"GameVersion must be 1-{MaxGameVersionLength} printable ASCII characters without spaces.");
        }

        return null;
    }

    // BlockedGameVersions, from the live settings
    Failure? BlockedVersionFailure(string version)
    {
        if (_notice?.IsBlocked(version) != true)
        {
            return null;
        }
        Interlocked.Increment(ref _blockedVersionRequests);
        // This can be spammy for old versions so we don't log it except when debugging
        _logger.LogDebug("Refused game version {GameVersion}: listed in BlockedGameVersions.", version);
        return Failures.VersionBlocked;
    }

    Failure? ValidateSnapshot(LobbySnapshot state, out LobbySnapshot normalized)
    {
        normalized = state;

        if (state.Revision < 0)
        {
            return Failures.Invalid("Revision must not be negative.");
        }
        // Hosted settings are concrete IDs; the Any sentinels are only valid in searches.
        if (state.MapId < 0 || state.EnemyModeId < 0 || state.EnemyModeId == GameSettingIds.AnyEnemy
            || state.DifficultyId < 0 || state.DifficultyId == GameSettingIds.AnyDifficulty)
        {
            return Failures.Invalid("Map, enemy, and difficulty must be concrete setting IDs.");
        }
        if (state.ResolvedMapId < 0 || state.ResolvedEnemyId < 0)
        {
            return Failures.Invalid("Resolved setting IDs must not be negative.");
        }

        if (state.MaxPlayers < 1 || state.MaxPlayers > _options.MaxPlayersCeiling)
        {
            return Failures.Invalid($"MaxPlayers must be between 1 and {_options.MaxPlayersCeiling}.");
        }

        if (state.PlayerCount < 1 || state.PlayerCount > state.MaxPlayers)
        {
            return Failures.Invalid("PlayerCount must include the host and not exceed MaxPlayers.");
        }

        if (state.WaveNumber < 0 || state.WaveNumber > MaxWaveNumber)
        {
            return Failures.Invalid($"WaveNumber must be between 0 and {MaxWaveNumber}.");
        }

        if (state.GamePort is < 1 or > 65535)
        {
            return Failures.Invalid("GamePort must be between 1 and 65535.");
        }

        if (!Enum.IsDefined(state.Phase))
        {
            return Failures.Invalid("Phase is not a known match phase.");
        }

        if (ValidateNat(state.NatMapping, state.MappedPort) is { } natFailure)
        {
            return natFailure;
        }

        if (ValidateLanAddresses(state.LanAddresses, out List<string> lanAddresses) is { } lanFailure)
        {
            return lanFailure;
        }

        IReadOnlyList<string> ids = state.MemberIds ?? [];
        if (ids.Count > _options.MaxPlayersCeiling - 1
            || ids.Any(id => !Secrets.IsId(id))
            || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
        {
            return Failures.Invalid("MemberIds must be distinct reservation IDs, with at most MaxPlayersCeiling - 1 members.");
        }

        normalized = state with { LanAddresses = lanAddresses, MemberIds = ids.Order(StringComparer.Ordinal).ToList() };
        return null;
    }

    static Failure? ValidateNat(NatMapping? mapping, int? mappedPort)
    {
        if (mapping is { } value && !Enum.IsDefined(value))
        {
            return Failures.Invalid("NatMapping is not a known NAT mapping.");
        }

        if (mappedPort is < 1 or > 65535)
        {
            return Failures.Invalid("MappedPort must be between 1 and 65535.");
        }
        return null;
    }

    static Failure? ValidateLanAddresses(IReadOnlyList<string>? input, out List<string> distinct)
    {
        distinct = [];
        IReadOnlyList<string> lanAddresses = input ?? [];
        if (lanAddresses.Count > MaxLanAddresses)
        {
            return Failures.Invalid($"At most {MaxLanAddresses} LAN addresses may be reported.");
        }

        foreach (string lanAddress in lanAddresses)
        {
            if (!NetworkAddresses.TryParseLanAddress(lanAddress, out _))
            {
                return Failures.Invalid("LAN addresses must be canonical RFC1918 or CGNAT IPv4 addresses; link-local addresses are not allowed.");
            }

            if (!distinct.Contains(lanAddress))
            {
                distinct.Add(lanAddress);
            }
        }
        return null;
    }

    static bool SameContent(LobbySnapshot a, LobbySnapshot b) =>
        a with { LanAddresses = null, MemberIds = null } == b with { LanAddresses = null, MemberIds = null }
        && (a.LanAddresses ?? []).SequenceEqual(b.LanAddresses ?? [])
        && (a.MemberIds ?? []).SequenceEqual(b.MemberIds ?? []);

    #endregion

    #region State records

    sealed class Lobby
    {
        public required string Id { get; init; }
        public required long Sequence { get; init; }
        public required byte[] HostKeyHash { get; set; }
        public required string GameVersion { get; init; }
        // The current host's address group, for per-address limits.
        public required string SourceKey { get; set; }
        // The current host ID
        public string? HostInstall { get; set; }
        public required string InviteCode { get; set; }
        public required LobbySnapshot State { get; set; }
        // When the lobby opened or last returned to the Lobby phase; search ranks older first.
        public required DateTimeOffset WaitingSince { get; set; }
        // When the current match started, for estimating its wave when the host does not report one
        public DateTimeOffset? InProgressSince { get; set; }
        // Address of the host's latest control request, when it was IPv4.
        public required IPAddress? PublicAddress { get; set; }
        public required DateTimeOffset ExpiresAt { get; set; }
        public List<Reservation> Reservations { get; } = [];
        // Admitted joiners, oldest first.
        public List<Member> Members { get; } = [];
        public List<Member> SettledMembers { get; } = [];
        public UInt128 UdpTicketId { get; set; }
        public IPEndPoint? ObservedEndpoint { get; set; }
        // Bumped on every change a long-poll cares about; Changed completes at the same time.
        public long EventVersion { get; set; }
        public TaskCompletionSource Changed { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Host migration.
        public Migration? Migration { get; set; }
        // When the current host last sent a request (not a long-poll re-check).
        public DateTimeOffset HostLastSeen { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset? HostConfirmedAliveAt { get; set; }
        public List<byte[]> ReplacedHostKeyHashes { get; } = [];
        public bool Removed { get; set; }

        /// <summary>
        /// Host reachability is traced via excluded lobbies on retry searches
        /// </summary>
        public Dictionary<string, DateTimeOffset> JoinFailures { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> Abandoned { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset? LastJoinedAt { get; set; }
        public DateTimeOffset LastProbeAt { get; set; } = DateTimeOffset.MinValue;

        /// <summary>
        /// List of players who have left the lobby
        /// </summary>
        public List<Departure> Departures { get; } = [];

        // If the current host's game can bind relay offers
        public bool Relay { get; set; }
    }

    /// <summary>
    /// Defines how a player left a lobby so matchmaker can properly route them to a lobby on retyr
    /// </summary>
    sealed class Departure
    {
        // The member's reservation ID; null for a host.
        public required string? MemberId { get; init; }
        public required string? Install { get; init; }
        public required string SourceKey { get; init; }
        public required DateTimeOffset At { get; set; }
        public bool Kicked { get; set; }

        public static Departure Of(Member member, DateTimeOffset at, bool kicked = false) => new() { MemberId = member.Id, Install = member.Install, SourceKey = member.SourceKey, At = at, Kicked = kicked };
    }

    readonly record struct Requester(string SourceKey, string? Install, DateTimeOffset InstallFirstSeen);

    sealed class InstallRecord
    {
        public required DateTimeOffset FirstSeen { get; init; }
        public required DateTimeOffset LastSeen { get; set; }
    }

    // A joiner address, for telling a host nobody can reach from a player who can reach nobody.
    sealed class JoinerRecord
    {
        public Dictionary<string, DateTimeOffset> FailedLobbies { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset? LastJoinedAt { get; set; }
    }

    enum MigrationStage
    {
        // Waiting for the host to answer until ChallengeDeadline.
        Checking,
        // The host is lost; waiting for member reports until ReportDeadline.
        Electing,
        // A new host was chosen; waiting for its first state report.
        Handoff,
    }

    sealed class Migration
    {
        public required DateTimeOffset StartedAt { get; init; }
        public required DateTimeOffset ChallengeDeadline { get; init; }
        public MigrationStage Stage { get; set; } = MigrationStage.Checking;
        public DateTimeOffset ReportDeadline { get; set; }
    }

    // Keyed by the reservation ID it joined with; its key is that reservation's join key.
    sealed class Member
    {
        public required string Id { get; init; }
        public required byte[] KeyHash { get; init; }
        public required Lobby Lobby { get; init; }
        public required string SourceKey { get; init; }
        public string? Install { get; init; }
        public required IPAddress? PublicAddress { get; init; }
        public required DateTimeOffset JoinedAt { get; init; }
        public DateTimeOffset? ReportedLostAt { get; set; }
        public bool CanHost { get; set; }
        public MigrationState? Outcome { get; set; }
        public DateTimeOffset SettledAt { get; set; }
        public NatMapping? NatMapping { get; set; }
        public bool PortMapped { get; set; }
        public HostHandoff? Handoff { get; set; }
        public JoinReservation? Reservation { get; set; }
        public bool Relay { get; init; }
    }

    sealed class Reservation
    {
        public required string Id { get; init; }
        public required byte[] JoinKeyHash { get; init; }
        public required Lobby Lobby { get; init; }
        public required string SourceKey { get; init; }
        public string? Install { get; init; }
        public required IPAddress? PublicAddress { get; init; }
        public required string TraversalKey { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        /// <summary>
        /// Migration changes hosts, doesn't count as a join
        /// </summary>
        public bool Migration { get; init; }
        public DateTimeOffset? JoinedAt { get; set; }
        public UInt128 UdpTicketId { get; set; }
        public IPEndPoint? ObservedEndpoint { get; set; }
        public int? GamePort { get; set; }
        public List<string> LanAddresses { get; set; } = [];
        public NatMapping? NatMapping { get; set; }
        public int? MappedPort { get; set; }
        // If the joiner's game can use a relay offer.
        // RelayOffers is the session, when there is one
        public bool Relay { get; init; }
        public RelayOffers? RelayOffers { get; set; }
    }

    // The secret stays in plain form because the server must compute HMACs with it.
    sealed class UdpTicketRecord
    {
        public required byte[] Secret { get; init; }
        public required Lobby Lobby { get; init; }
        public required Reservation? Reservation { get; init; }
        public ulong LastSequence { get; set; }
        public DateTimeOffset LastAcceptedAt { get; set; } = DateTimeOffset.MinValue;
        public ulong NatTestLastSequence { get; set; }
        public DateTimeOffset NatTestLastAcceptedAt { get; set; } = DateTimeOffset.MinValue;
    }

    sealed class PresenceRecord
    {
        public required string SourceKey { get; init; }
        public required DateTimeOffset ExpiresAt { get; set; }
    }

    sealed class Search
    {
        public required string Id { get; init; }
        public required byte[] KeyHash { get; init; }
        public required SearchRequest Request { get; init; }
        public required HashSet<string> Excluded { get; init; }
        public required Requester Player { get; init; }
        public required string SourceKey { get; init; }
        public required IPAddress? PublicAddress { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset Deadline { get; init; }
        // When matches already in progress become candidates; set once, at the start.
        public DateTimeOffset InProgressFrom { get; set; }
        /// <summary>
        /// Chance roll for putting this search in in-progress games at a higher priority
        /// </summary>
        public required double InProgressRoll { get; init; }
        // Last stage seen by a poll, so each widening is logged once.
        public SearchStage Stage { get; set; }
        public SearchState State { get; set; } = SearchState.Searching;
        public SearchStatus? Result { get; set; }
        public Reservation? Reservation { get; set; }
    }

    #endregion
}
