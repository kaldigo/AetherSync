using LightlessSync.API.Data;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.PlayerData.Pairs;

internal sealed class PairDownloadRealizationSession
{
    public PairDownloadRealizationSession(string? ownerKey, PairAssetResolutionSession resolutionSession)
    {
        OwnerKey = ownerKey;
        ResolutionSession = resolutionSession;
    }

    public string? OwnerKey { get; }
    public PairAssetResolutionSession ResolutionSession { get; }
    public Dictionary<string, DownloadFileTransfer> CachedTransfersByHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DownloadedTextureHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DownloadedModelHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FileReplacementData> PendingReplacements { get; set; } = [];
    public List<DownloadFileTransfer> PendingTransfers { get; set; } = [];
    public Dictionary<(string GamePath, string? Hash), string> ModdedPaths { get; set; } = [];
    public int ResolveAttempts { get; set; }
    public int NoProgressAttempts { get; private set; }
    public long ObservedDownloadStateVersion { get; private set; }
    public DownloadPreparationWaitReason WaitReason { get; private set; }
    public string? FailureReason { get; set; }
    public string? FailureCondition { get; set; }

    public void CacheTransfers(IEnumerable<DownloadFileTransfer> transfers)
    {
        foreach (var transfer in transfers)
        {
            if (string.IsNullOrWhiteSpace(transfer.Hash))
            {
                continue;
            }

            CachedTransfersByHash[transfer.Hash] = transfer;
        }
    }

    public void RecordProgress()
    {
        NoProgressAttempts = 0;
        ObservedDownloadStateVersion = 0;
        WaitReason = DownloadPreparationWaitReason.None;
    }

    public void RecordWait(DownloadPreparationWaitReason waitReason, long observedStateVersion)
    {
        NoProgressAttempts++;
        WaitReason = waitReason;
        ObservedDownloadStateVersion = observedStateVersion;
    }

    public TimeSpan GetWaitTimeout()
    {
        return WaitReason switch
        {
            DownloadPreparationWaitReason.DownloadInProgress => TimeSpan.FromSeconds(10),
            DownloadPreparationWaitReason.MetadataUnavailable => NoProgressAttempts switch
            {
                <= 1 => TimeSpan.FromMilliseconds(100),
                2 => TimeSpan.FromMilliseconds(250),
                3 => TimeSpan.FromMilliseconds(500),
                4 => TimeSpan.FromMilliseconds(1000),
                _ => TimeSpan.FromMilliseconds(2000),
            },
            _ => TimeSpan.Zero,
        };
    }
}
