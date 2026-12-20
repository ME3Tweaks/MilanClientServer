using Microsoft.Extensions.Options;

namespace MilanServer.Tests;

// Stands in for config/milan.json being edited while the server runs.
public sealed class LiveOptions(MilanLiveOptions value) : IOptionsMonitor<MilanLiveOptions>
{
    // ServerNotice and GalaxySettings both listen
    readonly List<Action<MilanLiveOptions, string?>> _listeners = [];

    public MilanLiveOptions CurrentValue { get; private set; } = value;
    public MilanLiveOptions Get(string? name) => CurrentValue;

    public IDisposable OnChange(Action<MilanLiveOptions, string?> listener)
    {
        _listeners.Add(listener);
        return new Unsubscribe(() => _listeners.Remove(listener));
    }

    public void Change(MilanLiveOptions value)
    {
        CurrentValue = value;
        foreach (Action<MilanLiveOptions, string?> listener in _listeners.ToArray())
        {
            listener(value, null);
        }
    }

    sealed class Unsubscribe(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
