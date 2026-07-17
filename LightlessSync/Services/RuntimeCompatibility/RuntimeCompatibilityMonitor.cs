using Microsoft.Extensions.Hosting;

namespace LightlessSync.Services.RuntimeCompatibility;

internal sealed class RuntimeCompatibilityMonitor : IHostedService, IDisposable
{
    private readonly RuntimeCompatibilityService   _runtimeCompatibility;
    private readonly IRuntimeCompatibilitySource[] _sources;
    private int _started;

    public RuntimeCompatibilityMonitor(
        RuntimeCompatibilityService runtimeCompatibility,
        IEnumerable<IRuntimeCompatibilitySource> sources)
    {
        _runtimeCompatibility = runtimeCompatibility;
        _sources = sources
            .ToDictionary(static source => source.Id, StringComparer.Ordinal)
            .Values
            .OrderBy(static source => source.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return Task.CompletedTask;
        }

        foreach (var source in _sources)
        {
            source.Changed += OnSourceChanged;
            _runtimeCompatibility.UpdateSource(source.Id, source.BlockReason);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        foreach (var source in _sources)
        {
            source.Changed -= OnSourceChanged;
        }
    }

    private void OnSourceChanged(IRuntimeCompatibilitySource source)
        => _runtimeCompatibility.UpdateSource(source.Id, source.BlockReason);
}
