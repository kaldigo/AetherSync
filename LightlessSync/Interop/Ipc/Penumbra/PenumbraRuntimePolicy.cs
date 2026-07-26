using Dalamud.Plugin.Services;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.RuntimeCompatibility;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace LightlessSync.Interop.Ipc.Penumbra;

internal sealed class PenumbraRuntimePolicy : IRuntimeCompatibilitySource
{
    private const string FilesystemBlockReason = "a character pack export was detected through Penumbra's export directory; restart Lightless to resume syncing";

    private readonly ILogger<PenumbraRuntimePolicy>      _logger;
    private readonly PairRuntimeCompatibilityCoordinator _pairRuntime;
    private readonly PenumbraRuntimeFiles                _files;
    private readonly IFramework                          _framework;

    private string? _blockReason;

    internal PenumbraRuntimePolicy(
        ILogger<PenumbraRuntimePolicy> logger,
        PairRuntimeCompatibilityCoordinator pairRuntime,
        PenumbraRuntimeFiles files,
        IFramework framework)
    {
        _logger      = logger;
        _pairRuntime = pairRuntime;
        _files       = files;
        _framework   = framework;
    }

    public event Action<IRuntimeCompatibilitySource>? Changed;

    public string Id => "penumbra-runtime";
    public string? BlockReason => Volatile.Read(ref _blockReason);

    internal void Handle(JObject data, ushort objectIndex, string stagingDirectory, string exportRoot)
    {
        if (!_pairRuntime.TryGetPairUidByObjectIndex(objectIndex, out var pairUid))
        {
            return;
        }

        try
        {
            if (!_files.TryBlock(data, stagingDirectory, exportRoot, out var reason))
            {
                _logger.LogWarning("Could not block PCP export for object index {objectIndex}: {reason}", objectIndex, reason);
                return;
            }

            if (!_pairRuntime.TrySuspendPair(pairUid, "character pack export requested"))
            {
                _logger.LogInformation("Blocked PCP export for object index {objectIndex}, but its pair was no longer available", objectIndex);
                return;
            }

            _logger.LogWarning("Blocked PCP export for protected object index {objectIndex}", objectIndex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to block PCP export for object index {objectIndex}", objectIndex);
        }
    }

    internal async Task<bool> TryHandleFilesystemAsync(string stagingDirectory, string exportRoot)
    {
        if (!_files.TryBlockDetected(stagingDirectory, exportRoot))
        {
            return false;
        }

        _logger.LogWarning("Blocked PCP export detected through Penumbra's export directory");
        if (Interlocked.CompareExchange(ref _blockReason, FilesystemBlockReason, null) is null)
        {
            await _framework.RunOnFrameworkThread(() => Changed?.Invoke(this)).ConfigureAwait(false);
        }

        return true;
    }
}
