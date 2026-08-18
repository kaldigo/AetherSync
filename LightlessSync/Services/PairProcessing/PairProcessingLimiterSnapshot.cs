using System.Runtime.InteropServices;

namespace LightlessSync.Services.PairProcessing;

[StructLayout(LayoutKind.Auto)]
public readonly record struct PairProcessingLimiterSnapshot(
    bool IsEnabled,
    int DownloadLimit,
    int ApplicationLimit,
    int CombinedLimit,
    int ActiveDownloads,
    int ActiveApplications,
    int WaitingDownloads,
    int WaitingApplications)
{
    public int InFlight => ActiveDownloads + ActiveApplications;
    public int Waiting => WaitingDownloads + WaitingApplications;
}
