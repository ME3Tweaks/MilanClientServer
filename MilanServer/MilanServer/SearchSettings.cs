using Microsoft.Extensions.Options;

namespace MilanServer;

/// <summary>
/// Quick match widening and the hold on matches in progress, applied live from config/milan.json
/// </summary>
public sealed class SearchSettings : IDisposable
{
    public sealed record Values(int MapWidenSeconds, int EnemyWidenSeconds, int InProgressAfterSeconds, int SpecificInProgressAfterSeconds)
    {
        /// <summary>
        /// Mark as 'in progress' for a search differs based on if the original player submitted a specific map or enemy
        /// </summary>
        public int InProgressAfter(SearchRequest request) => request.MapId != GameSettingIds.AnyMap || request.EnemyModeId != GameSettingIds.AnyEnemy ? SpecificInProgressAfterSeconds : InProgressAfterSeconds;
    }

    static readonly MilanLiveOptions Defaults = new();
    public static readonly Values DefaultValues = new(Defaults.MapWidenSeconds, Defaults.EnemyWidenSeconds, Defaults.InProgressAfterSeconds, Defaults.SpecificInProgressAfterSeconds);

    readonly IDisposable? _subscription;
    volatile Values _current;

    public SearchSettings(IOptionsMonitor<MilanLiveOptions> options, IOptions<MilanServerOptions> server, ILogger<SearchSettings> logger)
    {
        int searchSeconds = server.Value.SearchSeconds;
        Values fallback = new(Math.Min(DefaultValues.MapWidenSeconds, searchSeconds), Math.Min(DefaultValues.EnemyWidenSeconds, searchSeconds), Math.Min(DefaultValues.InProgressAfterSeconds, searchSeconds), Math.Min(DefaultValues.SpecificInProgressAfterSeconds, searchSeconds));
        _current = Build(options.CurrentValue, fallback, searchSeconds, logger);
        Describe(_current, logger);
        _subscription = options.OnChange(next =>
        {
            Values built = Build(next, _current, searchSeconds, logger);
            // File watchers often report one save twice
            if (built == _current)
            {
                return;
            }

            _current = built;
            Describe(built, logger);
        });
    }

    public void Dispose() => _subscription?.Dispose();

    public Values Current => _current;

    static Values Build(MilanLiveOptions options, Values previous, int searchSeconds, ILogger logger)
    {
        int map = options.MapWidenSeconds;
        int enemy = options.EnemyWidenSeconds;
        if (map < 0 || enemy < map || enemy > searchSeconds)
        {
            logger.LogWarning("Ignored MapWidenSeconds {Map} and EnemyWidenSeconds {Enemy} - values must satisfy 0 <= MapWidenSeconds <= EnemyWidenSeconds <= SearchSeconds ({SearchSeconds}), keeping {KeptMap} and {KeptEnemy}.", map, enemy, searchSeconds, previous.MapWidenSeconds, previous.EnemyWidenSeconds);
            map = previous.MapWidenSeconds;
            enemy = previous.EnemyWidenSeconds;
        }

        return new Values(map, enemy,
            Hold(options.InProgressAfterSeconds, nameof(options.InProgressAfterSeconds), previous.InProgressAfterSeconds),
            Hold(options.SpecificInProgressAfterSeconds, nameof(options.SpecificInProgressAfterSeconds), previous.SpecificInProgressAfterSeconds));

        int Hold(int value, string name, int kept)
        {
            if (value < 0 || value > searchSeconds)
            {
                logger.LogWarning("Ignored {Setting} {Value}: it must be between 0 and SearchSeconds ({SearchSeconds}), keeping {Kept}.", name, value, searchSeconds, kept);
                return kept;
            }
            return value;
        }
    }

    static void Describe(Values values, ILogger logger)
    {
        logger.LogInformation("Quick match widens searches to any map after {Map}s and any enemy after {Enemy}s, matches in progress wait {Hold}s for open lobbies, {Specific}s when the player picked a map or enemy.", values.MapWidenSeconds, values.EnemyWidenSeconds, values.InProgressAfterSeconds, values.SpecificInProgressAfterSeconds);
    }
}
