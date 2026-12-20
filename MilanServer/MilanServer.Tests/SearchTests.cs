namespace MilanServer.Tests;

public sealed class SearchTests : StoreTestBase
{
    // Searches span minutes here; keep lobbies alive without heartbeats.
    public SearchTests() => Options.LobbyLeaseSeconds = 600;

    [Fact]
    public void AnyFilters_MatchImmediately()
    {
        CreateLobbyResponse lobby = Host();

        SearchStatus status = StartSearch().Status;

        Assert.Equal(SearchState.Matched, status.State);
        Assert.Equal(lobby.LobbyId, status.Reservation?.Lobby.LobbyId);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("not-joinable")]
    [InlineData("extraction")]
    [InlineData("complete")]
    [InlineData("full")]
    [InlineData("other-version")]
    public void Search_ExcludesUnsuitableLobbies(string unsuitableCase)
    {
        LobbySnapshot state = unsuitableCase switch
        {
            "private" => State(isPrivate: true),
            "not-joinable" => State(joinable: false),
            "extraction" => State(phase: MatchPhase.Extraction, wave: 11),
            "complete" => State(phase: MatchPhase.Complete, wave: 11),
            "full" => State(players: 4, maxPlayers: 4),
            "other-version" => State(),
            _ => throw new ArgumentOutOfRangeException(nameof(unsuitableCase)),
        };
        Host(state, version: unsuitableCase == "other-version" ? "milan-0.9.0" : Version);

        Assert.Equal(SearchState.Searching, StartSearch().Status.State);
    }

    [Fact]
    public void Widening_FollowsScheduleAndHoldsDifficulty()
    {
        CreateLobbyResponse otherMap = Host(State(map: 6, enemy: 3, difficulty: 2));
        Host(State(map: 6, enemy: 4, difficulty: 2), from: JoinerIp);
        Host(State(map: 5, enemy: 3, difficulty: 3), from: OtherJoinerIp);

        CreateSearchResponse search = StartSearch(map: 5, enemy: 3, difficulty: 2);
        Assert.Equal((SearchState.Searching, SearchStage.Exact), (search.Status.State, search.Status.Stage));

        Advance(Timings.Current.MapWidenSeconds - 1);
        Assert.Equal(SearchState.Searching, Poll(search).State);

        Advance(1);
        SearchStatus widened = Poll(search);
        Assert.Equal((SearchState.Matched, SearchStage.AnyMap), (widened.State, widened.Stage));
        Assert.Equal(otherMap.LobbyId, widened.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void Widening_ReachesAnyEnemyThenGivesUpWithoutCreatingLobby()
    {
        CreateLobbyResponse otherEnemy = Host(State(map: 6, enemy: 4, difficulty: 2));
        Host(State(map: 5, enemy: 3, difficulty: 3), from: OtherJoinerIp);

        CreateSearchResponse search = StartSearch(map: 5, enemy: 3, difficulty: 2);
        Advance(Timings.Current.MapWidenSeconds);
        Assert.Equal((SearchState.Searching, SearchStage.AnyMap), (Poll(search).State, Poll(search).Stage));

        Advance(Timings.Current.EnemyWidenSeconds - Timings.Current.MapWidenSeconds);
        SearchStatus anyEnemy = Poll(search);
        Assert.Equal((SearchState.Matched, SearchStage.AnyMapAndEnemy), (anyEnemy.State, anyEnemy.Stage));
        Assert.Equal(otherEnemy.LobbyId, anyEnemy.Reservation?.Lobby.LobbyId);
        Assert.Null(Store.DeleteLobby(otherEnemy.LobbyId, otherEnemy.HostKey));

        // A second search only has the wrong-difficulty lobby left, so it runs out.
        CreateSearchResponse hopeless = StartSearch(map: 5, enemy: 3, difficulty: 2, from: OtherJoinerIp);
        Advance(Options.SearchSeconds - 1);
        Assert.Equal(SearchState.Searching, Poll(hopeless).State);
        Advance(1);
        Assert.Equal(SearchState.NoMatch, Poll(hopeless).State);
        Assert.Equal(SearchState.NoMatch, Poll(hopeless).State);
    }

    [Fact]
    public void WideningDisabled_StaysExact()
    {
        Host(State(map: 6));

        CreateSearchResponse search = StartSearch(map: 5, enemy: 3, difficulty: 2, widen: false);
        Advance(Options.SearchSeconds - 1);

        SearchStatus status = Poll(search);
        Assert.Equal((SearchState.Searching, SearchStage.Exact), (status.State, status.Stage));
    }

    [Fact]
    public void RandomMapLobby_DoesNotSatisfySpecificMap()
    {
        Host(State(map: 0));

        CreateSearchResponse search = StartSearch(map: 5, enemy: 3, difficulty: 2);
        Assert.Equal(SearchState.Searching, search.Status.State);

        Advance(Timings.Current.MapWidenSeconds);
        Assert.Equal(SearchState.Matched, Poll(search).State);
    }

    [Fact]
    public void EnemyFilter_MatchesSelectedModeNotResolvedFaction()
    {
        // Coalition (mode 1) currently fighting the faction with ID 4.
        Host(State(enemy: 1) with { ResolvedEnemyId = 4, Phase = MatchPhase.InProgress, WaveNumber = 3 });
        CreateSearchResponse resolvedFaction = StartSearch(enemy: 4, widen: false);
        CreateSearchResponse selectedMode = StartSearch(enemy: 1, from: OtherJoinerIp);

        Assert.Equal(SearchState.Searching, Poll(resolvedFaction).State);
        Assert.Equal(SearchState.Matched, Poll(selectedMode).State);
    }

    [Fact]
    public void InProgressMatches_JoinStraightAwayWithNoOpenLobby()
    {
        CreateLobbyResponse match = Host(State(phase: MatchPhase.InProgress, wave: 2));
        // Lobbies the player could never be matched to do not hold the search back.
        Host(State(isPrivate: true), from: JoinerIp);
        Host(State(players: 4), from: OtherJoinerIp);
        Host(State(difficulty: 3), from: OtherJoinerIp);

        Assert.Equal(match.LobbyId, StartSearch(difficulty: 2).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void InProgressMatches_WaitWhileAnyLobbyIsOpen_LessForAPickedMap()
    {
        Store.InProgressRoll = () => 1;
        CreateLobbyResponse match = Host(State(phase: MatchPhase.InProgress, wave: 2));
        Host(State(map: 6), from: OtherJoinerIp);

        CreateSearchResponse search = StartSearch(map: 5, difficulty: 2);
        Assert.Equal(SearchState.Searching, search.Status.State);

        Advance(Timings.Current.SpecificInProgressAfterSeconds - 1);
        // The next poll is asked for when the hold ends, not a full poll interval later.
        SearchStatus waiting = Poll(search);
        Assert.Equal((SearchState.Searching, 1000), (waiting.State, waiting.PollAfterMilliseconds));

        Advance(1);
        Assert.Equal(match.LobbyId, Poll(search).Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void InProgressMatches_WaitLonger_ForASearchOnAnyMapAndEnemy()
    {
        Store.InProgressRoll = () => 1;
        CreateLobbyResponse match = Host(State(phase: MatchPhase.InProgress, wave: 2));
        // A lobby nobody has joined takes one joiner at a time, so it is open to the next search but cannot take it yet.
        CreateLobbyResponse lobby = Host(from: OtherJoinerIp);
        Assert.Equal(lobby.LobbyId, StartSearch(from: HostIp).Status.Reservation?.Lobby.LobbyId);

        CreateSearchResponse search = StartSearch();
        Advance(Timings.Current.InProgressAfterSeconds - 1);
        Assert.Equal(SearchState.Searching, Poll(search).State);

        Advance(1);
        Assert.Equal(match.LobbyId, Poll(search).Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void Timings_ApplyWithoutARestart()
    {
        Host(State(map: 6));
        CreateSearchResponse search = StartSearch(map: 5);
        Assert.Equal(SearchState.Searching, search.Status.State);

        Live.Change(new MilanLiveOptions { MapWidenSeconds = 5, EnemyWidenSeconds = 10 });
        Advance(5);
        Assert.Equal(SearchState.Matched, Poll(search).State);
    }

    [Fact]
    public void Ranking_PrefersLobbiesThenEarlierWaves()
    {
        Store.InProgressRoll = () => 1;
        // Nothing is open when the search starts, so matches in progress qualify at once.
        CreateSearchResponse search = StartSearch();
        Host(State(phase: MatchPhase.InProgress, wave: 2));
        CreateLobbyResponse earlyWave = Host(State(phase: MatchPhase.InProgress, wave: 1), from: OtherJoinerIp);
        CreateLobbyResponse waiting = Host(from: JoinerIp);
        Assert.Equal(waiting.LobbyId, Poll(search).Reservation?.Lobby.LobbyId);

        Assert.Null(Store.DeleteLobby(waiting.LobbyId, waiting.HostKey));
        Assert.Equal(earlyWave.LobbyId, StartSearch(from: OtherJoinerIp).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void Ranking_PrefersLongestWaitingLobby()
    {
        CreateLobbyResponse oldest = Host();
        Advance(5);
        Host(State(players: 3), from: JoinerIp);

        // Setting changes and heartbeats in the lobby keep its place.
        Report(oldest, State(2, map: 6));

        Assert.Equal(oldest.LobbyId, StartSearch(from: OtherJoinerIp).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void Ranking_ReturningFromAMatchRestartsTheWait()
    {
        CreateLobbyResponse veteran = Host();
        Advance(5);
        CreateLobbyResponse newcomer = Host(from: JoinerIp);

        Report(veteran, State(2, phase: MatchPhase.InProgress, wave: 3));
        Advance(5);
        Report(veteran, State(3));

        Assert.Equal(newcomer.LobbyId, StartSearch(from: OtherJoinerIp).Status.Reservation?.Lobby.LobbyId);
    }

    // Wave 1 gets 33%, and each wave after takes 7 points off: 26, 19, 12, 5, then none from wave 6.
    [Theory]
    [InlineData(1, 0.32, true)]
    [InlineData(1, 0.33, false)]
    [InlineData(2, 0.25, true)]
    [InlineData(2, 0.27, false)]
    [InlineData(5, 0.04, true)]
    [InlineData(5, 0.06, false)]
    [InlineData(6, 0.0, false)]
    public void InProgressRoll_ChanceDropsSevenPointsAWave(int wave, double roll, bool inProgress)
    {
        // The open lobby has waited longest and makes matches in progress wait, so it wins unless the roll does.
        CreateLobbyResponse lobby = Host();
        Advance(5);
        CreateLobbyResponse match = Host(State(players: 2, phase: MatchPhase.InProgress, wave: wave), from: OtherJoinerIp);

        Store.InProgressRoll = () => roll;
        Assert.Equal(inProgress ? match.LobbyId : lobby.LobbyId, StartSearch().Status.Reservation?.Lobby.LobbyId);
    }

    [Theory]
    [InlineData(1, 4, 0.32, true)]
    [InlineData(3, 4, 0.16, true)]
    [InlineData(3, 4, 0.17, false)]
    [InlineData(4, 8, 0.0, false)]
    public void InProgressRoll_ChanceIsHalvedAtThreePlayers_AndGoneAtFour(int players, int maxPlayers, double roll, bool inProgress)
    {
        CreateLobbyResponse lobby = Host();
        Advance(5);
        CreateLobbyResponse match = Host(State(players: players, maxPlayers: maxPlayers, phase: MatchPhase.InProgress, wave: 1), from: OtherJoinerIp);

        Store.InProgressRoll = () => roll;
        Assert.Equal(inProgress ? match.LobbyId : lobby.LobbyId, StartSearch().Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void InProgressRoll_FillsTheEmptiestMatchFirst()
    {
        Host(State(players: 2, phase: MatchPhase.InProgress, wave: 1));
        Advance(5);
        CreateLobbyResponse emptier = Host(State(players: 1, phase: MatchPhase.InProgress, wave: 1), from: OtherJoinerIp);

        Store.InProgressRoll = () => 0;
        Assert.Equal(emptier.LobbyId, StartSearch().Status.Reservation?.Lobby.LobbyId);
    }

    // With a wave every 10 s, 39 s in is wave 4 (12%) and 40 s in is wave 5 (5%).
    [Theory]
    [InlineData(39, true)]
    [InlineData(40, false)]
    public void InProgressRoll_EstimatesTheWave_WhenTheHostDoesNotReportIt(int seconds, bool inProgress)
    {
        Options.EstimatedWaveSeconds = 10;
        CreateLobbyResponse lobby = Host();
        CreateLobbyResponse match = Host(State(players: 2), from: OtherJoinerIp);
        Report(match, State(2, players: 2, phase: MatchPhase.InProgress));

        Advance(seconds);
        Store.InProgressRoll = () => 0.10;
        Assert.Equal(inProgress ? match.LobbyId : lobby.LobbyId, StartSearch().Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void InProgressRoll_IsDrawnOncePerSearch()
    {
        int draws = 0;
        Store.InProgressRoll = () => draws++ == 0 ? 0.5 : 0;
        // The open lobby's map does not fit yet, but it still makes matches in progress wait.
        Host(State(map: 6));
        Host(State(players: 2, phase: MatchPhase.InProgress, wave: 1), from: OtherJoinerIp);

        CreateSearchResponse search = StartSearch(map: 5);
        Advance(Timings.Current.SpecificInProgressAfterSeconds - 1);
        Assert.Equal(SearchState.Searching, Poll(search).State);
        Assert.Equal(1, draws);
    }

    [Fact]
    public void Ranking_PrefersOriginalFiltersAfterWidening()
    {
        CreateSearchResponse search = StartSearch(map: 5, enemy: 3, difficulty: 2);
        Advance(Timings.Current.EnemyWidenSeconds);

        Host(State(map: 6, enemy: 4, players: 3));
        Host(State(map: 6, enemy: 3, players: 2), from: JoinerIp);
        CreateLobbyResponse exact = Host(State(map: 5, enemy: 3), from: OtherJoinerIp);

        Assert.Equal(exact.LobbyId, Poll(search).Reservation?.Lobby.LobbyId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public void LargeLobbies_MatchAtOnce_AndRankLikeAnyOther(bool? expanded)
    {
        // A fifth player would join the large lobby, which has waited longest.
        CreateLobbyResponse oversized = Host(State(players: 4, maxPlayers: 8));
        Advance(5);
        Host(State(players: 3), from: OtherJoinerIp);

        Assert.Equal(oversized.LobbyId, StartSearch(expanded: expanded).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void ExpandedLobbiesOff_NeverMatchesAnExpandedLobby()
    {
        Host(State(players: 2, maxPlayers: 8));
        Host(State(players: 1, maxPlayers: 5), from: OtherJoinerIp);

        // Not after widening, and not before the search runs out.
        CreateSearchResponse search = StartSearch(expanded: false);
        Assert.Equal(SearchState.Searching, search.Status.State);
        Advance(Timings.Current.EnemyWidenSeconds);
        SearchStatus widened = Poll(search);
        Assert.Equal((SearchState.Searching, SearchStage.AnyMapAndEnemy), (widened.State, widened.Stage));
        Advance(Options.SearchSeconds - Timings.Current.EnemyWidenSeconds);
        Assert.Equal(SearchState.NoMatch, Poll(search).State);
    }

    [Fact]
    public void ExpandedLobbiesOff_MatchesAFourSlotLobby()
    {
        // The expanded lobby has waited longest.
        Host(State(players: 1, maxPlayers: 8));
        Advance(5);
        CreateLobbyResponse standard = Host(State(players: 3, maxPlayers: 4), from: OtherJoinerIp);

        Assert.Equal(standard.LobbyId, StartSearch(expanded: false).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void ExpandedLobbiesOff_AnOpenExpandedLobbyDoesNotDelayMatchesInProgress()
    {
        CreateLobbyResponse match = Host(State(phase: MatchPhase.InProgress, wave: 2));
        Host(State(maxPlayers: 6), from: OtherJoinerIp);

        Assert.Equal(match.LobbyId, StartSearch(expanded: false).Status.Reservation?.Lobby.LobbyId);
    }

    [Fact]
    public void ExpandedLobbiesOff_LobbyResizedPastFourDropsOut()
    {
        CreateLobbyResponse lobby = Host(State(map: 7));
        CreateSearchResponse search = StartSearch(map: 5, widen: false, expanded: false);
        Assert.Equal(SearchState.Searching, search.Status.State);

        Report(lobby, State(2, map: 5, maxPlayers: 6));
        Assert.Equal(SearchState.Searching, Poll(search).State);

        Report(lobby, State(3, map: 5, maxPlayers: 4));
        Assert.Equal(SearchState.Matched, Poll(search).State);
    }

    [Fact]
    public void ExpandedLobby_StillTakesInvites()
    {
        CreateLobbyResponse lobby = Host(State(players: 2, maxPlayers: 8));

        Assert.Null(Redeem(lobby).Failure);
    }

    [Fact]
    public void ExcludedLobbies_AreSkipped()
    {
        CreateLobbyResponse failed = Host();

        Assert.Equal(SearchState.Searching, StartSearch(exclude: [failed.LobbyId]).Status.State);
    }

    [Fact]
    public void HostChange_AppliesToNextSearchDecision()
    {
        CreateLobbyResponse lobby = Host();
        CreateSearchResponse search = StartSearch(map: 7, widen: false);
        Assert.Equal(SearchState.Searching, search.Status.State);

        Report(lobby, State(2, map: 7, isPrivate: true));
        Assert.Equal(SearchState.Searching, Poll(search).State);

        Report(lobby, State(3, map: 7));
        Assert.Equal(SearchState.Matched, Poll(search).State);
    }

    [Fact]
    public void Poll_ReturnsSameReservationAfterMatch_AndRequiresSearchKey()
    {
        Host();
        CreateSearchResponse search = StartSearch();

        Assert.Equal(search.Status.Reservation?.ReservationId, Poll(search).Reservation?.ReservationId);
        Assert.Equal(Failures.SearchNotFound, Store.PollSearch(search.SearchId, "wrong").Failure);
    }

    [Fact]
    public void Search_EnforcesPerAddressLimit()
    {
        Options.MaxSearchesPerAddress = 1;
        StartSearch();

        Assert.Equal(Failures.AddressLimit, Store.CreateSearch(new SearchRequest { GameVersion = Version }, JoinerIp).Failure);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(Version, null)]
    [InlineData("milan-2.0.0", "milan-2.0.0")]
    public void ExpectedGameVersion_IsNamedOnlyToOtherVersions_AndTheSearchStillRuns(string expected, string? named)
    {
        // The startup and live settings read the same key; the store uses the live one.
        Options.ExpectedGameVersion = expected;
        Live.Change(new MilanLiveOptions { ExpectedGameVersion = expected });
        CreateSearchResponse search = StartSearch();
        Assert.Equal(named, search.ExpectedGameVersion);
        Assert.Equal(SearchState.Searching, search.Status.State);
        Assert.True(new MilanServerOptionsValidator().Validate(null, Options).Succeeded);
    }
}
