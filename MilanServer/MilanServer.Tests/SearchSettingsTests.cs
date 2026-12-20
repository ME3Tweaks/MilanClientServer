using Microsoft.Extensions.Logging.Abstractions;

namespace MilanServer.Tests;

public sealed class SearchSettingsTests
{
    static SearchSettings Settings(LiveOptions live, int searchSeconds = 120) =>
        new(live, Microsoft.Extensions.Options.Options.Create(new MilanServerOptions { SearchSeconds = searchSeconds }), NullLogger<SearchSettings>.Instance);

    [Fact]
    public void BadValues_AreIgnored_AndTheLastGoodOnesKept()
    {
        LiveOptions live = new(new MilanLiveOptions { MapWidenSeconds = 20, EnemyWidenSeconds = 40, InProgressAfterSeconds = 8 });
        SearchSettings settings = Settings(live);

        live.Change(new MilanLiveOptions { MapWidenSeconds = 70, EnemyWidenSeconds = 60, InProgressAfterSeconds = 121, SpecificInProgressAfterSeconds = 3 });

        Assert.Equal(new SearchSettings.Values(20, 40, 8, 3), settings.Current);
    }

    [Fact]
    public void BadValuesAtStartup_FallBackToTheDefaults_CutToTheSearchLength()
    {
        SearchSettings settings = Settings(new LiveOptions(new MilanLiveOptions { EnemyWidenSeconds = 200, InProgressAfterSeconds = -1 }), searchSeconds: 45);

        Assert.Equal(new SearchSettings.Values(30, 45, 10, 5), settings.Current);
    }

    [Theory]
    [InlineData(GameSettingIds.AnyMap, GameSettingIds.AnyEnemy, 10)]
    [InlineData(5, GameSettingIds.AnyEnemy, 5)]
    [InlineData(GameSettingIds.AnyMap, 3, 5)]
    public void TheHold_IsShorterForAPickedMapOrEnemy(int map, int enemy, int expected)
    {
        SearchRequest request = new() { GameVersion = "milan-1.0.0", MapId = map, EnemyModeId = enemy };

        Assert.Equal(expected, SearchSettings.DefaultValues.InProgressAfter(request));
    }
}
