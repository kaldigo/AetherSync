using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.UI;

internal sealed class PerformanceGraphUi : WindowMediatorSubscriberBase
{
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct GraphSample(float X, float Y, TimeOnly Time);
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct GraphSeries(string Name, List<GraphSample> Samples, uint Color);

    private readonly PerformanceCollectorService _performanceCollector;
    private readonly LightlessConfigService _configService;
    private readonly UiSharedService _uiSharedService;
    private string _counterFilter = string.Empty;
    private string? _selectedCounter;
    private string? _compareCounter;
    private int _windowSeconds = 60;
    private int _maxPoints = 300;
    private int _pendingWindowSeconds;
    private int _pendingMaxPoints;
    private bool _autoScale = true;
    private bool _liveControls = true;
    private bool _freezeGraph;
    private float _spikeThresholdMs = 2f;
    private int _spikeListCount = 8;
    private float _quantizeStepMs = 50f;
    private TimeOnly _frozenNow;
    private string? _frozenPrimaryId;
    private string? _frozenCompareId;
    private List<(TimeOnly, long)>? _frozenPrimarySamples;
    private List<(TimeOnly, long)>? _frozenCompareSamples;

    public PerformanceGraphUi(
        ILogger<PerformanceGraphUi> logger,
        LightlessMediator mediator,
        PerformanceCollectorService performanceCollector,
        LightlessConfigService configService,
        UiSharedService uiSharedService)
        : base(logger, mediator, "Performance Graph", performanceCollector)
    {
        _performanceCollector = performanceCollector;
        _configService = configService;
        _uiSharedService = uiSharedService;
        WindowBuilder.For(this)
            .SetSizeConstraints(new Vector2(760, 520), new Vector2(1400, 2000))
            .Apply();
    }

    protected override void DrawInternal()
    {
        _uiSharedService.UnderlinedBigText("Performance Graph", UIColors.Get("LightlessYellow"));
        ImGuiHelpers.ScaledDummy(8);

        DrawPerfToggle();
        ImGuiHelpers.ScaledDummy(8);

        using var table = ImRaii.Table("##perfGraphLayout", 2, ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;

        ImGui.TableSetupColumn("Counters", ImGuiTableColumnFlags.WidthFixed, 300);
        ImGui.TableSetupColumn("Graph", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        DrawCounterList();

        ImGui.TableNextColumn();
        DrawGraphPanel();
    }

    private void DrawPerfToggle()
    {
        bool logPerformance = _configService.Current.LogPerformance;
        if (ImGui.Checkbox("Log Performance Counters", ref logPerformance))
        {
            _configService.Current.LogPerformance = logPerformance;
            _configService.Save();
        }

        _uiSharedService.DrawHelpText("Enabling this can incur a slight performance impact.");
    }

    private void DrawCounterList()
    {
        ImGui.InputTextWithHint("##perfCounterFilter", "Filter counters...", ref _counterFilter, 128);
        ImGuiHelpers.ScaledDummy(4);

        using var counterList = ImRaii.Child("##perfCounterList", new Vector2(-1, 0), true, ImGuiWindowFlags.HorizontalScrollbar);
        if (counterList)
        {
            var counters = _performanceCollector.PerformanceCounters.Keys
                .Where(k => string.IsNullOrEmpty(_counterFilter)
                    || k.Contains(_counterFilter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (_selectedCounter is null && counters.Count > 0)
            {
                _selectedCounter = counters[0];
            }

            if (counters.Count == 0)
            {
                ImGui.TextUnformatted("No counters.");
            }
            else
            {
                foreach (var counter in counters)
                {
                    var isSelected = string.Equals(_selectedCounter, counter, StringComparison.Ordinal);
                    using var header = ImRaii.PushColor(ImGuiCol.Header, UIColors.Get("LightlessPurple").WithAlpha(0.35f), isSelected);
                    using var headerHovered = ImRaii.PushColor(ImGuiCol.HeaderHovered, UIColors.Get("LightlessPurple").WithAlpha(0.45f), isSelected);
                    using var headerActive = ImRaii.PushColor(ImGuiCol.HeaderActive, UIColors.Get("LightlessPurpleActive").WithAlpha(0.55f), isSelected);
                    using var textColor = ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"), isSelected);
                    var textWidth = ImGui.CalcTextSize(counter).X + (ImGui.GetStyle().FramePadding.X * 2f);
                    if (ImGui.Selectable(counter, isSelected, ImGuiSelectableFlags.SpanAllColumns, new Vector2(textWidth, 0)))
                    {
                        _selectedCounter = counter;
                        if (string.Equals(_compareCounter, counter, StringComparison.Ordinal))
                        {
                            _compareCounter = null;
                        }
                    }

                    if (ImGui.IsItemHovered())
                    {
                        using var tooltip = ImRaii.Tooltip();
                        ImGui.TextUnformatted(counter);
                    }
                }
            }
        }
    }

    private void DrawGraphPanel()
    {
        if (!_configService.Current.LogPerformance)
        {
            UiSharedService.ColorTextWrapped("Performance counters are disabled. Enable logging to view graphs.", UIColors.Get("LightlessYellow"));
            return;
        }

        var counters = _performanceCollector.PerformanceCounters.Keys
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!TryGetPrimarySnapshot(counters, out var snapshot, out var error))
        {
            ImGui.TextUnformatted(error ?? "No counters.");
            return;
        }

        DrawGraphControls();
        DrawCompareSelector(counters);
        List<(TimeOnly, long)>? compareSnapshot = null;
        if (!string.IsNullOrEmpty(_compareCounter)
            && _performanceCollector.PerformanceCounters.TryGetValue(_compareCounter, out var compareList))
        {
            compareSnapshot = compareList.Snapshot();
        }
        var now = TimeOnly.FromDateTime(DateTime.Now);

        UpdateFrozenSnapshots(now, snapshot, compareSnapshot);
        if (_freezeGraph && _frozenPrimarySamples is not null)
        {
            now = _frozenNow;
            snapshot = _frozenPrimarySamples;
            compareSnapshot = _frozenCompareSamples;
        }

        if (snapshot.Count == 0)
        {
            ImGui.TextUnformatted("No samples yet.");
            return;
        }

        var quantizedNow = QuantizeNow(now, _quantizeStepMs);
        var filtered = FilterByWindow(snapshot, _windowSeconds, quantizedNow);
        if (filtered.Count == 0)
        {
            ImGui.TextUnformatted("No samples in window.");
            return;
        }

        var stats = ComputeStats(filtered);
        var series = new List<GraphSeries>(2);
        var maxMs = stats.MaxMs;

        var primaryName = _selectedCounter ?? "Primary";
        var primarySamples = BuildSeries(filtered, _maxPoints, quantizedNow, _windowSeconds);
        series.Add(new GraphSeries(
            primaryName,
            primarySamples,
            ImGui.GetColorU32(UIColors.Get("LightlessYellow"))));

        var spikeMarkers = BuildSpikeSeries(filtered, quantizedNow, _windowSeconds, _spikeThresholdMs);
        var spikeList = BuildSpikeList(filtered, _spikeThresholdMs, _spikeListCount);

        (double LastMs, double AverageMs, double MaxMs)? compareStats = null;
        if (compareSnapshot is { Count: > 0 })
        {
            var compareFiltered = FilterByWindow(compareSnapshot, _windowSeconds, quantizedNow);
            if (compareFiltered.Count > 0)
            {
                compareStats = ComputeStats(compareFiltered);
                maxMs = Math.Max(maxMs, compareStats.Value.MaxMs);
                var compareSamples = BuildSeries(compareFiltered, _maxPoints, quantizedNow, _windowSeconds);
                series.Add(new GraphSeries(
                    _compareCounter ?? "Compare",
                    compareSamples,
                    ImGui.GetColorU32(UIColors.Get("LightlessBlue"))));
            }
        }

        ImGui.TextUnformatted($"Last: {stats.LastMs:0.000} ms   Avg: {stats.AverageMs:0.000} ms   Max: {stats.MaxMs:0.000} ms   Samples: {filtered.Count}");
        if (compareStats is { } compareLine)
        {
            ImGui.TextUnformatted($"Compare: {compareLine.LastMs:0.000} ms   Avg: {compareLine.AverageMs:0.000} ms   Max: {compareLine.MaxMs:0.000} ms");
        }
        ImGuiHelpers.ScaledDummy(4);

        float max = _autoScale ? (float)Math.Max(maxMs * 1.1, 1.0) : 0f;
        var graphWidth = MathF.Max(120f, ImGui.GetContentRegionAvail().X);
        var graphSize = new Vector2(graphWidth, 280f);

        DrawGraph(graphSize, max, series, spikeMarkers, _windowSeconds);

        DrawSpikeList(spikeList);

        ImGuiHelpers.ScaledDummy(6);
        var statsText = BuildStatsText(primaryName, stats, filtered.Count);
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, "Copy Selected Stats"))
        {
            ImGui.SetClipboardText(statsText);
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.StickyNote, "Print Selected Stats to /xllog"))
        {
            _logger.LogInformation("{perf}", statsText);
        }
    }

    private void DrawGraphControls()
    {
        EnsurePendingControlValues();

        const float columnWidth = 230f;
        if (ImGui.BeginTable("##perfGraphControls", 4, ImGuiTableFlags.SizingFixedSame | ImGuiTableFlags.NoSavedSettings))
        {
            ImGui.TableSetupColumn("Window", ImGuiTableColumnFlags.WidthFixed, columnWidth);
            ImGui.TableSetupColumn("Sampling", ImGuiTableColumnFlags.WidthFixed, columnWidth);
            ImGui.TableSetupColumn("Spikes", ImGuiTableColumnFlags.WidthFixed, columnWidth);
            ImGui.TableSetupColumn("View", ImGuiTableColumnFlags.WidthFixed, columnWidth);
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Window");
            int windowValue = _liveControls ? _windowSeconds : _pendingWindowSeconds;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderInt("##windowSeconds", ref windowValue, 5, 300))
            {
                SetWindowSeconds(windowValue);
            }
            ImGui.TextUnformatted("Presets");
            ImGui.SetNextItemWidth(-1);
            var presetLabel = _windowSeconds switch
            {
                5 => "5s",
                30 => "30s",
                60 => "60s",
                300 => "5m",
                _ => "Custom"
            };

            if (ImGui.BeginCombo("##windowPreset", presetLabel))
            {
                if (ImGui.Selectable("5s"))
                {
                    SetWindowSeconds(5);
                }
                if (ImGui.Selectable("30s"))
                {
                    SetWindowSeconds(30);
                }
                if (ImGui.Selectable("60s"))
                {
                    SetWindowSeconds(60);
                }
                if (ImGui.Selectable("5m"))
                {
                    SetWindowSeconds(300);
                }

                ImGui.EndCombo();
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Sampling");
            int maxPointsValue = _liveControls ? _maxPoints : _pendingMaxPoints;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderInt("##maxPoints", ref maxPointsValue, 50, 2000))
            {
                SetMaxPoints(maxPointsValue);
            }
            ImGui.TextUnformatted("Time Step (ms)");
            int quantizeMs = (int)MathF.Round(_quantizeStepMs);
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderInt("##quantizeStep", ref quantizeMs, 10, 500))
            {
                _quantizeStepMs = Math.Clamp(quantizeMs, 1, 1000);
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted("Spikes");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputFloat("##spikeThreshold", ref _spikeThresholdMs, 0.1f, 1f, "%.2f");
            if (_spikeThresholdMs < 0f)
            {
                _spikeThresholdMs = 0f;
            }
            ImGui.TextUnformatted("Top");
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderInt("##topSpikes", ref _spikeListCount, 3, 25);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted("View");
            ImGui.Checkbox("Auto scale", ref _autoScale);
            ImGui.Checkbox("Freeze", ref _freezeGraph);
            ImGuiHelpers.ScaledDummy(2);
            ImGui.TextUnformatted("Apply");
            ImGui.Checkbox("Live update", ref _liveControls);
            if (!_liveControls)
            {
                if (ImGui.SmallButton("Apply"))
                {
                    _windowSeconds = _pendingWindowSeconds;
                    _maxPoints = _pendingMaxPoints;
                }
            }

            ImGui.EndTable();
        }
    }

    private void DrawCompareSelector(IReadOnlyList<string> counters)
    {
        ImGui.SetNextItemWidth(320);
        var preview = string.IsNullOrEmpty(_compareCounter) ? "None" : _compareCounter;
        if (ImGui.BeginCombo("Compare", preview))
        {
            if (ImGui.Selectable("None", string.IsNullOrEmpty(_compareCounter)))
            {
                _compareCounter = null;
            }

            foreach (var counter in counters)
            {
                if (string.Equals(counter, _selectedCounter, StringComparison.Ordinal))
                    continue;

                var isSelected = string.Equals(_compareCounter, counter, StringComparison.Ordinal);
                if (ImGui.Selectable(counter, isSelected))
                {
                    _compareCounter = counter;
                }
            }

            ImGui.EndCombo();
        }
    }

    private static void DrawGraph(Vector2 graphSize, float scaleMax, IReadOnlyList<GraphSeries> series, IReadOnlyList<GraphSample> spikeMarkers, int windowSeconds)
    {
        var drawList = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##perfPlotCustom", graphSize);

        var end = start + graphSize;
        var background = ImGui.GetColorU32(ImGuiCol.FrameBg);
        var border = ImGui.GetColorU32(ImGuiCol.Border);
        drawList.AddRectFilled(start, end, background, 4f);
        drawList.AddRect(start, end, border, 4f);

        if (scaleMax <= 0f)
            scaleMax = 1f;

        DrawTimeGrid(drawList, start, graphSize, windowSeconds);

        foreach (var graphSeries in series)
        {
            var points = graphSeries.Samples;
            if (points.Count < 2)
                continue;

            for (var i = 1; i < points.Count; i++)
            {
                var p0 = ToGraphPoint(start, graphSize, points[i - 1], scaleMax);
                var p1 = ToGraphPoint(start, graphSize, points[i], scaleMax);
                drawList.AddLine(p0, p1, graphSeries.Color, 1.5f);
            }
        }

        if (spikeMarkers.Count > 0)
        {
            var spikeColor = ImGui.GetColorU32(UIColors.Get("DimRed"));
            foreach (var spike in spikeMarkers)
            {
                var point = ToGraphPoint(start, graphSize, spike, scaleMax);
                drawList.AddCircleFilled(point, 3.5f, spikeColor);
            }
        }

        if (!ImGui.IsItemHovered())
            return;

        if (series.Count == 0 || series[0].Samples.Count == 0)
            return;

        var mouse = ImGui.GetIO().MousePos;
        var t = (mouse.X - start.X) / graphSize.X;
        t = Math.Clamp(t, 0f, 1f);

        var primary = series[0];
        var primaryIndex = FindNearest(primary.Samples, t);
        var primarySample = primary.Samples[primaryIndex];
        var primaryPoint = ToGraphPoint(start, graphSize, primarySample, scaleMax);

        drawList.AddLine(new Vector2(primaryPoint.X, start.Y), new Vector2(primaryPoint.X, end.Y),
            ImGui.GetColorU32(UIColors.Get("LightlessPurple")), 1f);
        drawList.AddLine(new Vector2(start.X, primaryPoint.Y), new Vector2(end.X, primaryPoint.Y),
            ImGui.GetColorU32(UIColors.Get("LightlessPurpleDefault")), 1f);
        drawList.AddCircleFilled(primaryPoint, 3f, primary.Color);

        GraphSample? compareSample = null;
        if (series.Count > 1 && series[1].Samples.Count > 0)
        {
            var compare = series[1];
            var compareIndex = FindNearest(compare.Samples, t);
            compareSample = compare.Samples[compareIndex];
            var comparePoint = ToGraphPoint(start, graphSize, compareSample.Value, scaleMax);
            drawList.AddCircleFilled(comparePoint, 3f, compare.Color);
        }

        ImGui.BeginTooltip();
        ImGui.TextUnformatted(primary.Name);
        ImGui.TextUnformatted($"{primarySample.Time:HH:mm:ss.fff}  {primarySample.Y:0.000} ms");

        if (primaryIndex > 0)
        {
            var prev = primary.Samples[primaryIndex - 1];
            var delta = primarySample.Y - prev.Y;
            ImGui.TextUnformatted($"Δ {delta:+0.000;-0.000;0.000} ms");
        }

        if (compareSample.HasValue)
        {
            ImGui.Separator();
            ImGui.TextUnformatted(series[1].Name);
            ImGui.TextUnformatted($"{compareSample.Value.Time:HH:mm:ss.fff}  {compareSample.Value.Y:0.000} ms");
        }

        ImGui.EndTooltip();
    }

    private static Vector2 ToGraphPoint(Vector2 start, Vector2 size, GraphSample sample, float scaleMax)
    {
        var x = start.X + sample.X * size.X;
        var normalized = sample.Y / scaleMax;
        normalized = Math.Clamp(normalized, 0f, 1f);
        var y = start.Y + size.Y - normalized * size.Y;
        return new Vector2(x, y);
    }

    private static void DrawTimeGrid(ImDrawListPtr drawList, Vector2 start, Vector2 size, int windowSeconds)
    {
        if (windowSeconds <= 0)
            return;

        var gridCount = 6;
        var stepSeconds = Math.Max(1, windowSeconds / gridCount);
        var window = TimeSpan.FromSeconds(windowSeconds);
        var gridColor = ImGui.GetColorU32(UIColors.Get("LightlessGrey").WithAlpha(0.35f));
        var labelColor = ImGui.GetColorU32(UIColors.Get("LightlessGrey").WithAlpha(0.7f));
        for (var i = 0; i <= gridCount; i++)
        {
            var tSeconds = i * stepSeconds;
            if (tSeconds > windowSeconds)
                tSeconds = windowSeconds;

            var age = TimeSpan.FromSeconds(tSeconds);
            var normalizedX = 1f - (float)(age.TotalSeconds / window.TotalSeconds);
            var x = start.X + normalizedX * size.X;
            drawList.AddLine(new Vector2(x, start.Y), new Vector2(x, start.Y + size.Y), gridColor, 1f);

            var labelSeconds = windowSeconds - tSeconds;
            var label = $"{labelSeconds}s";
            var labelSize = ImGui.CalcTextSize(label);
            var labelX = Math.Clamp(x - labelSize.X / 2f, start.X, start.X + size.X - labelSize.X);
            var labelPos = new Vector2(labelX, start.Y + 2f);
            drawList.AddText(labelPos, labelColor, label);
        }
    }

    private static int FindNearest(List<GraphSample> samples, float x)
    {
        var bestIndex = 0;
        var bestDistance = float.MaxValue;
        for (var i = 0; i < samples.Count; i++)
        {
            var delta = MathF.Abs(samples[i].X - x);
            if (delta < bestDistance)
            {
                bestDistance = delta;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private static List<GraphSample> BuildSeries(List<(TimeOnly, long)> samples, int maxPoints, TimeOnly now, int windowSeconds)
    {
        if (samples.Count == 0)
            return [];

        var window = TimeSpan.FromSeconds(Math.Max(windowSeconds, 1));
        var count = samples.Count;
        var targetPoints = maxPoints <= 0 ? count : Math.Max(2, maxPoints);
        if (count <= targetPoints)
        {
            var output = new List<GraphSample>(count);
            for (var i = 0; i < count; i++)
            {
                var sample = samples[i];
                output.Add(CreateGraphSample(now, sample.Item1, sample.Item2, window));
            }

            return output;
        }

        var binCount = Math.Max(2, targetPoints);
        var binSize = window.TotalSeconds / (binCount - 1);
        var values = new float[binCount];
        var times = new TimeOnly[binCount];
        var hasValue = new bool[binCount];

        for (var i = 0; i < count; i++)
        {
            var sample = samples[i];
            var delta = NormalizeDelta(now, sample.Item1, window);
            var ageSeconds = Math.Clamp(delta.TotalSeconds, 0, window.TotalSeconds);
            var binIndex = Math.Clamp((int)MathF.Floor((float)(ageSeconds / binSize)), 0, binCount - 1);
            var value = (float)ToMs(sample.Item2);

            if (!hasValue[binIndex] || value > values[binIndex])
            {
                hasValue[binIndex] = true;
                values[binIndex] = value;
                times[binIndex] = sample.Item1;
            }
        }

        var binned = new List<GraphSample>(binCount);
        for (var i = 0; i < binCount; i++)
        {
            if (!hasValue[i])
                continue;

            var ageSeconds = i * binSize;
            var x = 1f - (float)(ageSeconds / window.TotalSeconds);
            binned.Add(new GraphSample(x, values[i], times[i]));
        }

        return binned;
    }

    private static List<GraphSample> BuildSpikeSeries(List<(TimeOnly, long)> samples, TimeOnly now, int windowSeconds, float thresholdMs)
    {
        if (samples.Count == 0 || thresholdMs <= 0f)
            return [];

        var window = TimeSpan.FromSeconds(Math.Max(windowSeconds, 1));
        var output = new List<GraphSample>();

        foreach (var sample in samples)
        {
            var ms = (float)ToMs(sample.Item2);
            if (ms < thresholdMs)
                continue;

            output.Add(CreateGraphSample(now, sample.Item1, sample.Item2, window));
        }

        return output;
    }

    private static List<(TimeOnly Time, double Ms)> BuildSpikeList(List<(TimeOnly, long)> samples, float thresholdMs, int maxCount)
    {
        if (samples.Count == 0 || thresholdMs <= 0f || maxCount <= 0)
            return [];

        var spikes = new List<(TimeOnly Time, double Ms)>();
        foreach (var sample in samples)
        {
            var ms = ToMs(sample.Item2);
            if (ms >= thresholdMs)
            {
                spikes.Add((sample.Item1, ms));
            }
        }

        return spikes
            .OrderByDescending(s => s.Ms)
            .ThenByDescending(s => s.Time)
            .Take(maxCount)
            .ToList();
    }

    private static void DrawSpikeList(IReadOnlyList<(TimeOnly Time, double Ms)> spikes)
    {
        ImGuiHelpers.ScaledDummy(4);
        ImGui.TextUnformatted("Top Spikes");
        if (spikes.Count == 0)
        {
            ImGui.TextUnformatted("No spikes in window.");
            return;
        }

        var tableFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg;
        using var table = ImRaii.Table("##perfSpikeTable", 2, tableFlags);
        if (!table)
            return;

        ImGui.TableSetupColumn("Time");
        ImGui.TableSetupColumn("Value");
        ImGui.TableHeadersRow();

        foreach (var spike in spikes)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(spike.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{spike.Ms:0.000} ms");
        }
    }

    private static List<(TimeOnly, long)> FilterByWindow(List<(TimeOnly, long)> snapshot, int windowSeconds, TimeOnly now)
    {
        if (windowSeconds <= 0)
            return snapshot;

        var window = TimeSpan.FromSeconds(windowSeconds);
        var result = new List<(TimeOnly, long)>(snapshot.Count);

        foreach (var entry in snapshot)
        {
            var delta = NormalizeDelta(now, entry.Item1, window);

            if (delta <= window)
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static (double LastMs, double AverageMs, double MaxMs) ComputeStats(List<(TimeOnly, long)> samples)
    {
        if (samples.Count == 0)
            return (0, 0, 0);

        var last = ToMs(samples[^1].Item2);
        var max = samples.Max(s => ToMs(s.Item2));
        var avg = samples.Average(s => ToMs(s.Item2));
        return (last, avg, max);
    }

    private static double ToMs(long ticks)
        => TimeSpan.FromTicks(ticks).TotalMilliseconds;

    private static TimeSpan NormalizeDelta(TimeOnly now, TimeOnly sampleTime, TimeSpan window)
    {
        var delta = now.ToTimeSpan() - sampleTime.ToTimeSpan();
        if (delta < TimeSpan.Zero)
        {
            if (-delta <= window)
                return TimeSpan.Zero;

            delta = delta.Add(TimeSpan.FromHours(24));
        }

        return delta;
    }

    private static TimeOnly QuantizeNow(TimeOnly now, float quantizeStepMs)
    {
        if (quantizeStepMs <= 0)
            return now;

        var ms = now.ToTimeSpan().TotalMilliseconds;
        var quantized = Math.Floor(ms / quantizeStepMs) * quantizeStepMs;
        if (quantized < 0)
            quantized = 0;

        return TimeOnly.FromTimeSpan(TimeSpan.FromMilliseconds(quantized));
    }

    private void EnsurePendingControlValues()
    {
        if (_pendingWindowSeconds <= 0)
        {
            _pendingWindowSeconds = _windowSeconds;
        }

        if (_pendingMaxPoints <= 0)
        {
            _pendingMaxPoints = _maxPoints;
        }
    }

    private void SetWindowSeconds(int value)
    {
        if (_liveControls)
        {
            _windowSeconds = value;
        }
        else
        {
            _pendingWindowSeconds = value;
        }
    }

    private void SetMaxPoints(int value)
    {
        if (_liveControls)
        {
            _maxPoints = value;
        }
        else
        {
            _pendingMaxPoints = value;
        }
    }

    private bool TryGetPrimarySnapshot(IReadOnlyList<string> counters, out List<(TimeOnly, long)> snapshot, out string? error)
    {
        snapshot = [];
        error = null;

        if (string.IsNullOrEmpty(_selectedCounter))
        {
            error = "Select a counter to plot.";
            return false;
        }

        if (_performanceCollector.PerformanceCounters.TryGetValue(_selectedCounter, out var list))
        {
            snapshot = list.Snapshot();
            return true;
        }

        var fallback = counters.FirstOrDefault();
        if (fallback is null)
        {
            error = "No counters.";
            return false;
        }

        _selectedCounter = fallback;
        if (!_performanceCollector.PerformanceCounters.TryGetValue(_selectedCounter, out list))
        {
            error = "Selected counter not found.";
            return false;
        }

        snapshot = list.Snapshot();
        return true;
    }

    private void UpdateFrozenSnapshots(TimeOnly now, List<(TimeOnly, long)> primary, List<(TimeOnly, long)>? compare)
    {
        if (!_freezeGraph)
        {
            ClearFrozenSnapshots();
            return;
        }

        if (_frozenPrimarySamples == null
            || !string.Equals(_frozenPrimaryId, _selectedCounter, StringComparison.Ordinal)
            || !string.Equals(_frozenCompareId, _compareCounter, StringComparison.Ordinal))
        {
            _frozenNow = now;
            _frozenPrimarySamples = primary;
            _frozenCompareSamples = compare;
            _frozenPrimaryId = _selectedCounter;
            _frozenCompareId = _compareCounter;
        }
    }

    private void ClearFrozenSnapshots()
    {
        _frozenPrimarySamples = null;
        _frozenCompareSamples = null;
        _frozenPrimaryId = null;
        _frozenCompareId = null;
    }

    private static GraphSample CreateGraphSample(TimeOnly now, TimeOnly sampleTime, long ticks, TimeSpan window)
    {
        var delta = NormalizeDelta(now, sampleTime, window);
        var normalizedX = 1f - (float)(delta.TotalSeconds / window.TotalSeconds);
        normalizedX = Math.Clamp(normalizedX, 0f, 1f);
        var y = (float)ToMs(ticks);
        return new GraphSample(normalizedX, y, sampleTime);
    }

    private static string BuildStatsText(string counter, (double LastMs, double AverageMs, double MaxMs) stats, int count)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Counter: {counter}");
        sb.AppendLine($"Last: {stats.LastMs.ToString("0.000", CultureInfo.InvariantCulture)} ms");
        sb.AppendLine($"Average: {stats.AverageMs.ToString("0.000", CultureInfo.InvariantCulture)} ms");
        sb.AppendLine($"Max: {stats.MaxMs.ToString("0.000", CultureInfo.InvariantCulture)} ms");
        sb.AppendLine($"Samples: {count}");
        return sb.ToString();
    }
}
