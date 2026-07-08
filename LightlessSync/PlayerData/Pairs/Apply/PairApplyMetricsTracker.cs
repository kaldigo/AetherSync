using LightlessSync.Services.Diagnostics;
using LightlessSync.UtilsEnum.Enum;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

public sealed record PairApplyStageMetricInfo(
    string Stage,
    long TotalDurationMs);

public sealed record PairApplyLaneMetricInfo(
    string Lane,
    long DispatchCount,
    long DropCount,
    long CancelCount,
    string? LastDropReason,
    string? LastCancelReason,
    IReadOnlyList<PairApplyStageMetricInfo> StageDurations);

public sealed record PairApplyMetricsInfo(
    IReadOnlyList<PairApplyLaneMetricInfo> Lanes)
{
    public static PairApplyMetricsInfo Empty { get; } = new(Array.Empty<PairApplyLaneMetricInfo>());
}

internal enum PairApplyMetricStage
{
    Download = 0,
    Penumbra = 1,
    Customization = 2,
    Commit = 3,
    Redraw = 4,
    Other = 5,
}

/// <summary> tracks apply timings and cancel or drop reasons per lane </summary>
internal sealed class PairApplyMetricsTracker(
    ILogger logger,
    Func<string> getLogIdentifier,
    Func<bool> isProfileEnabled)
{
    private sealed class LaneMetrics
    {
        public long DispatchCount;
        public long DropCount;
        public long CancelCount;
        public string? LastDropReason;
        public string? LastCancelReason;
        public long DownloadDurationMs;
        public long PenumbraDurationMs;
        public long CustomizationDurationMs;
        public long CommitDurationMs;
        public long RedrawDurationMs;
        public long OtherDurationMs;

        public void RecordStageDuration(PairApplyMetricStage stage, long elapsedMs)
        {
            switch (stage)
            {
                case PairApplyMetricStage.Download:
                    Interlocked.Add(ref DownloadDurationMs, elapsedMs);
                    break;
                case PairApplyMetricStage.Penumbra:
                    Interlocked.Add(ref PenumbraDurationMs, elapsedMs);
                    break;
                case PairApplyMetricStage.Customization:
                    Interlocked.Add(ref CustomizationDurationMs, elapsedMs);
                    break;
                case PairApplyMetricStage.Commit:
                    Interlocked.Add(ref CommitDurationMs, elapsedMs);
                    break;
                case PairApplyMetricStage.Redraw:
                    Interlocked.Add(ref RedrawDurationMs, elapsedMs);
                    break;
                default:
                    Interlocked.Add(ref OtherDurationMs, elapsedMs);
                    break;
            }
        }
    }

    private readonly LaneMetrics _fullLane = new();
    private readonly LaneMetrics _modsLane = new();
    private readonly LaneMetrics _visualLane = new();

    public void RecordDispatchStart(PairApplyLane lane, Guid applicationBase, PairInboundUpdateType type)
    {
        var metrics = GetLaneMetrics(lane);
        Interlocked.Increment(ref metrics.DispatchCount);
        logger.LogTrace(
            "[BASE-{appBase}] Dispatch start for {handler}: lane={lane}, inbound={type}",
            applicationBase,
            getLogIdentifier(),
            lane,
            type);
    }

    public void RecordDrop(PairApplyLane lane, string reason, Guid applicationBase)
    {
        var metrics = GetLaneMetrics(lane);
        Interlocked.Increment(ref metrics.DropCount);
        Interlocked.Exchange(ref metrics.LastDropReason, reason);
        logger.LogDebug(
            "[BASE-{appBase}] Dispatch drop for {handler}: lane={lane}, reason={reason}",
            applicationBase,
            getLogIdentifier(),
            lane,
            reason);
    }

    public void RecordCancellation(PairApplyLane lane, string reason, Guid applicationBase)
    {
        var metrics = GetLaneMetrics(lane);
        Interlocked.Increment(ref metrics.CancelCount);
        Interlocked.Exchange(ref metrics.LastCancelReason, reason);
        logger.LogDebug(
            "[BASE-{appBase}] Dispatch canceled for {handler}: lane={lane}, reason={reason}",
            applicationBase,
            getLogIdentifier(),
            lane,
            reason);
    }

    public PairApplyMetricScope BeginStage(PairApplyLane lane, Guid applicationBase, PairApplyMetricStage stage)
    {
        if (!isProfileEnabled())
            return default;

        return new PairApplyMetricScope(this, lane, applicationBase, stage);
    }

    public PairApplyProfileScope BeginProfile(PairApplyLane lane, Guid applicationBase)
    {
        if (!isProfileEnabled())
            return default;

        var profile = new OperationTimingProfile("pair apply", applicationBase);
        return new PairApplyProfileScope(this, lane, applicationBase, profile);
    }

    public PairApplyMetricsInfo GetSnapshot()
    {
        PairApplyLaneMetricInfo[] lanes =
        [
            CreateLaneSnapshot("Full", _fullLane),
            CreateLaneSnapshot("Mods", _modsLane),
            CreateLaneSnapshot("Visual", _visualLane),
        ];

        return new PairApplyMetricsInfo(lanes);
    }

    private LaneMetrics GetLaneMetrics(PairApplyLane lane)
    {
        return lane switch
        {
            PairApplyLane.Full => _fullLane,
            PairApplyLane.Mods => _modsLane,
            PairApplyLane.Visual => _visualLane,
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, "unsupported pair apply lane"),
        };
    }

    private void RecordStageDuration(PairApplyLane lane, Guid applicationBase, PairApplyMetricStage stage, long elapsedMs)
    {
        var metrics = GetLaneMetrics(lane);
        metrics.RecordStageDuration(stage, elapsedMs);
        OperationTimingProfile.Current?.RecordMilliseconds($"stage.{GetStageLabel(stage)}", elapsedMs);
        logger.LogTrace(
            "[BASE-{appBase}] Dispatch stage complete for {handler}: lane={lane}, stage={stage}, elapsedMs={elapsed}",
            applicationBase,
            getLogIdentifier(),
            lane,
            GetStageLabel(stage),
            elapsedMs);
    }

    private void LogProfile(PairApplyLane lane, Guid applicationBase, OperationTimingProfile profile)
    {
        logger.LogInformation(
            "[BASE-{appBase}] Pair apply profile for {handler}: lane={lane}, total={totalMs:0.###}ms {summary}",
            applicationBase,
            getLogIdentifier(),
            lane,
            profile.ElapsedMs,
            profile.FormatSummary());
    }

    private static PairApplyLaneMetricInfo CreateLaneSnapshot(string label, LaneMetrics metrics)
    {
        var stageDurations = CreateStageSnapshot(metrics);

        return new PairApplyLaneMetricInfo(
            label,
            Interlocked.Read(ref metrics.DispatchCount),
            Interlocked.Read(ref metrics.DropCount),
            Interlocked.Read(ref metrics.CancelCount),
            string.IsNullOrWhiteSpace(metrics.LastDropReason) ? null : metrics.LastDropReason,
            string.IsNullOrWhiteSpace(metrics.LastCancelReason) ? null : metrics.LastCancelReason,
            stageDurations);
    }

    private static PairApplyStageMetricInfo[] CreateStageSnapshot(LaneMetrics metrics)
    {
        var stageDurations = new List<PairApplyStageMetricInfo>(6);
        AddStageMetric(stageDurations, "download", Interlocked.Read(ref metrics.DownloadDurationMs));
        AddStageMetric(stageDurations, "penumbra", Interlocked.Read(ref metrics.PenumbraDurationMs));
        AddStageMetric(stageDurations, "customization", Interlocked.Read(ref metrics.CustomizationDurationMs));
        AddStageMetric(stageDurations, "commit", Interlocked.Read(ref metrics.CommitDurationMs));
        AddStageMetric(stageDurations, "redraw", Interlocked.Read(ref metrics.RedrawDurationMs));
        AddStageMetric(stageDurations, "other", Interlocked.Read(ref metrics.OtherDurationMs));
        return [.. stageDurations];
    }

    private static void AddStageMetric(List<PairApplyStageMetricInfo> stageDurations, string label, long totalDurationMs)
    {
        if (totalDurationMs <= 0)
        {
            return;
        }

        stageDurations.Add(new PairApplyStageMetricInfo(label, totalDurationMs));
    }

    private static string GetStageLabel(PairApplyMetricStage stage)
    {
        return stage switch
        {
            PairApplyMetricStage.Download => "download",
            PairApplyMetricStage.Penumbra => "penumbra",
            PairApplyMetricStage.Customization => "customization",
            PairApplyMetricStage.Commit => "commit",
            PairApplyMetricStage.Redraw => "redraw",
            _ => "other",
        };
    }

    internal readonly struct PairApplyMetricScope : IDisposable
    {
        private readonly PairApplyMetricsTracker? _owner;
        private readonly PairApplyLane _lane;
        private readonly Guid _applicationBase;
        private readonly PairApplyMetricStage _stage;
        private readonly ValueStopwatch _stopwatch;

        public PairApplyMetricScope(PairApplyMetricsTracker owner, PairApplyLane lane, Guid applicationBase, PairApplyMetricStage stage)
        {
            _owner = owner;
            _lane = lane;
            _applicationBase = applicationBase;
            _stage = stage;
            _stopwatch = OperationTimingProfile.StartStopwatch();
        }

        public void Dispose()
        {
            _owner?.RecordStageDuration(_lane, _applicationBase, _stage, _stopwatch.ElapsedMilliseconds);
        }
    }

    internal readonly struct PairApplyProfileScope : IDisposable
    {
        private readonly PairApplyMetricsTracker? _owner;
        private readonly PairApplyLane _lane;
        private readonly Guid _applicationBase;
        private readonly OperationTimingProfile? _profile;
        private readonly IDisposable? _activation;

        public PairApplyProfileScope(PairApplyMetricsTracker owner, PairApplyLane lane, Guid applicationBase, OperationTimingProfile profile)
        {
            _owner = owner;
            _lane = lane;
            _applicationBase = applicationBase;
            _profile = profile;
            _activation = OperationTimingProfile.Activate(profile);
        }

        public void Dispose()
        {
            _activation?.Dispose();
            if (_owner is not null && _profile is not null)
                _owner.LogProfile(_lane, _applicationBase, _profile);
        }
    }
}
