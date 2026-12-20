using Microsoft.Extensions.Options;

namespace MilanServer;

/// <summary>
/// The relay settings that apply live from config/milan.json (Milan:Relay). A bad value is ignored with a
/// warning and the last good one stays in effect. The ports and the usage file are startup settings (MilanRelayOptions).
/// </summary>
public sealed class RelaySettings : IDisposable
{
    public sealed record Values(bool Enabled, int IdleSeconds, double MonthlyCapGigabytes, double HardCapGigabytes, int MaxSessionBytesPerSecond)
    {
        public long SoftCapBytes => (long)(MonthlyCapGigabytes * BytesPerGigabyte);
        public long HardCapBytes => (long)(HardCapGigabytes * BytesPerGigabyte);
    }

    const double BytesPerGigabyte = 1e9;
    static readonly MilanLiveRelayOptions Defaults = new();
    public static readonly Values DefaultValues = new(Defaults.Enabled, Defaults.IdleSeconds, Defaults.MonthlyCapGigabytes,
        Defaults.HardCapGigabytes, Defaults.MaxSessionBytesPerSecond);

    readonly IDisposable? _subscription;
    volatile Values _current;

    public RelaySettings(IOptionsMonitor<MilanLiveOptions> options, ILogger<RelaySettings> logger)
    {
        _current = Build(options.CurrentValue.Relay, DefaultValues, logger);
        Describe(_current, logger);
        _subscription = options.OnChange(next =>
        {
            Values built = Build(next.Relay, _current, logger);
            // File watchers often report one save twice
            if (built == _current)
            {
                return;
            }

            _current = built;
            Describe(built, logger);
            Changed?.Invoke(built);
        });
    }

    public void Dispose() => _subscription?.Dispose();

    public Values Current => _current;

    // Raised after Current changes.
    public event Action<Values>? Changed;

    static Values Build(MilanLiveRelayOptions options, Values previous, ILogger logger)
    {
        int idle = options.IdleSeconds;
        if (idle is < 10 or > 3600)
        {
            logger.LogWarning("Ignored Relay:IdleSeconds {Value}: it must be between 10 and 3600, keeping {Kept}.", idle, previous.IdleSeconds);
            idle = previous.IdleSeconds;
        }

        double soft = options.MonthlyCapGigabytes;
        double hard = options.HardCapGigabytes;
        if (!(soft >= 0) || !(hard >= soft) || double.IsInfinity(hard))
        {
            logger.LogWarning("Ignored Relay:MonthlyCapGigabytes {Soft} and Relay:HardCapGigabytes {Hard}: they must satisfy 0 <= MonthlyCapGigabytes <= HardCapGigabytes, keeping {KeptSoft} and {KeptHard}.",
                soft, hard, previous.MonthlyCapGigabytes, previous.HardCapGigabytes);
            soft = previous.MonthlyCapGigabytes;
            hard = previous.HardCapGigabytes;
        }

        int rate = options.MaxSessionBytesPerSecond;
        if (rate < 1024)
        {
            logger.LogWarning("Ignored Relay:MaxSessionBytesPerSecond {Value}: it must be at least 1024, keeping {Kept}.", rate, previous.MaxSessionBytesPerSecond);
            rate = previous.MaxSessionBytesPerSecond;
        }

        return new Values(options.Enabled, idle, soft, hard, rate);
    }

    static void Describe(Values values, ILogger logger)
    {
        if (!values.Enabled)
        {
            logger.LogInformation("Relay is off for new joins.");
            return;
        }

        logger.LogInformation("Relay is on: new sessions up to {Soft} GB this month, all forwarding stops at {Hard} GB, {Rate} bytes/s per session and direction, joined sessions freed after {Idle}s idle.",
            values.MonthlyCapGigabytes, values.HardCapGigabytes, values.MaxSessionBytesPerSecond, values.IdleSeconds);
    }
}
