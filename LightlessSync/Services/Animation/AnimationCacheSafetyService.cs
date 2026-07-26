using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Animation;

internal sealed class AnimationCacheSafetyService(
    ILogger<AnimationCacheSafetyService> logger,
    IGameInteropProvider gameInteropProvider,
    ISigScanner sigScanner) : IHostedService, IDisposable
{
    private const string CacheAnimationSignature = "48 89 5C 24 ?? 48 89 6C 24 ?? 41 54 41 56 41 57 48 83 EC ?? 48 8B E9";

    private delegate nint CacheAnimationDelegate(nint cache, uint resourceKey, byte state, byte variant);

    private Hook<CacheAnimationDelegate>? _cacheAnimationHook;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var address = sigScanner.ScanText(CacheAnimationSignature);
            _cacheAnimationHook = gameInteropProvider.HookFromAddress<CacheAnimationDelegate>(address, CacheAnimationDetour);
            _cacheAnimationHook.Enable();
            logger.LogInformation("Enabled animation cache safety check");
        }
        catch (Exception ex)
        {
            _cacheAnimationHook?.Dispose();
            _cacheAnimationHook = null;
            logger.LogWarning(ex, "Animation cache safety check could not be enabled");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _cacheAnimationHook?.Disable();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _cacheAnimationHook?.Dispose();
        _cacheAnimationHook = null;
    }

    // a zero return is already handled as a failed animation entry
    private nint CacheAnimationDetour(nint cache, uint resourceKey, byte state, byte variant)
        => cache == nint.Zero
            ? nint.Zero
            : _cacheAnimationHook!.Original(cache, resourceKey, state, variant);
}
