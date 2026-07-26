using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

internal enum TextureTelemetryStage
{
    Upload,
    Dispatch,
    Readback,
    Compress,
    MipGeneration,
    Downscale,
    Trim,
    Convert,
    Save,
    Penumbra,
    CpuProcess,
}

internal struct TextureTelemetryData
{
    public long UploadTicks;
    public long DispatchTicks;
    public long ReadbackTicks;
    public long CompressTicks;
    public long MipGenerationTicks;
    public long DownscaleTicks;
    public long TrimTicks;
    public long ConvertTicks;
    public long SaveTicks;
    public long PenumbraTicks;
    public long CpuProcessTicks;

    public int SourceWidth;
    public int SourceHeight;
    public int TargetWidth;
    public int TargetHeight;
    public int MipLevels;
    public DXGIFormat Format;
}

internal static class TextureProcessingTelemetry
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long BeginStage()
        => Stopwatch.GetTimestamp();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long GetElapsedTicks(long startedAtTicks)
        => Stopwatch.GetTimestamp() - startedAtTicks;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EndStage(ref TextureTelemetryData telemetry, TextureTelemetryStage stage, long startedAtTicks)
        => AddTicks(ref telemetry, stage, GetElapsedTicks(startedAtTicks));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetDimensions(
        ref TextureTelemetryData telemetry,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        int mipLevels,
        DXGIFormat format)
    {
        telemetry.SourceWidth = sourceWidth;
        telemetry.SourceHeight = sourceHeight;
        telemetry.TargetWidth = targetWidth;
        telemetry.TargetHeight = targetHeight;
        telemetry.MipLevels = mipLevels;
        telemetry.Format = format;
    }

    public static void AddTicks(ref TextureTelemetryData telemetry, TextureTelemetryStage stage, long ticks)
    {
        if (ticks <= 0)
        {
            return;
        }

        switch (stage)
        {
            case TextureTelemetryStage.Upload:
                telemetry.UploadTicks += ticks;
                break;
            case TextureTelemetryStage.Dispatch:
                telemetry.DispatchTicks += ticks;
                break;
            case TextureTelemetryStage.Readback:
                telemetry.ReadbackTicks += ticks;
                break;
            case TextureTelemetryStage.Compress:
                telemetry.CompressTicks += ticks;
                break;
            case TextureTelemetryStage.MipGeneration:
                telemetry.MipGenerationTicks += ticks;
                break;
            case TextureTelemetryStage.Downscale:
                telemetry.DownscaleTicks += ticks;
                break;
            case TextureTelemetryStage.Trim:
                telemetry.TrimTicks += ticks;
                break;
            case TextureTelemetryStage.Convert:
                telemetry.ConvertTicks += ticks;
                break;
            case TextureTelemetryStage.Save:
                telemetry.SaveTicks += ticks;
                break;
            case TextureTelemetryStage.Penumbra:
                telemetry.PenumbraTicks += ticks;
                break;
            case TextureTelemetryStage.CpuProcess:
                telemetry.CpuProcessTicks += ticks;
                break;
            default:
                return;
        }
    }

    public static void Log(
        ILogger logger,
        LogLevel level,
        string pipeline,
        string operation,
        in TextureTelemetryData telemetry,
        string? path = null,
        string? note = null)
    {
        if (!logger.IsEnabled(level))
        {
            return;
        }

        var uploadMs = ConvertTicksToMilliseconds(telemetry.UploadTicks);
        var dispatchMs = ConvertTicksToMilliseconds(telemetry.DispatchTicks);
        var readbackMs = ConvertTicksToMilliseconds(telemetry.ReadbackTicks);
        var compressMs = ConvertTicksToMilliseconds(telemetry.CompressTicks);
        var mipMs = ConvertTicksToMilliseconds(telemetry.MipGenerationTicks);
        var downscaleMs = ConvertTicksToMilliseconds(telemetry.DownscaleTicks);
        var trimMs = ConvertTicksToMilliseconds(telemetry.TrimTicks);
        var convertMs = ConvertTicksToMilliseconds(telemetry.ConvertTicks);
        var saveMs = ConvertTicksToMilliseconds(telemetry.SaveTicks);
        var penumbraMs = ConvertTicksToMilliseconds(telemetry.PenumbraTicks);
        var cpuMs = ConvertTicksToMilliseconds(telemetry.CpuProcessTicks);
        var totalMs = uploadMs + dispatchMs + readbackMs + compressMs + mipMs + downscaleMs + trimMs + convertMs + saveMs + penumbraMs + cpuMs;

        if (totalMs <= 0d)
        {
            return;
        }

        logger.Log(
            level,
            "Texture telemetry [{Pipeline}/{Operation}]: upload={UploadMs:F2}ms dispatch={DispatchMs:F2}ms readback={ReadbackMs:F2}ms compress={CompressMs:F2}ms mip={MipMs:F2}ms downscale={DownscaleMs:F2}ms trim={TrimMs:F2}ms convert={ConvertMs:F2}ms save={SaveMs:F2}ms penumbra={PenumbraMs:F2}ms cpu={CpuMs:F2}ms total={TotalMs:F2}ms source={SourceWidth}x{SourceHeight} target={TargetWidth}x{TargetHeight} mipLevels={MipLevels} format={Format} path={Path} note={Note}.",
            pipeline,
            operation,
            uploadMs,
            dispatchMs,
            readbackMs,
            compressMs,
            mipMs,
            downscaleMs,
            trimMs,
            convertMs,
            saveMs,
            penumbraMs,
            cpuMs,
            totalMs,
            telemetry.SourceWidth,
            telemetry.SourceHeight,
            telemetry.TargetWidth,
            telemetry.TargetHeight,
            telemetry.MipLevels,
            telemetry.Format,
            path ?? "-",
            note ?? "-");
    }

    private static double ConvertTicksToMilliseconds(long ticks)
        => ticks <= 0 ? 0d : ticks * 1000d / Stopwatch.Frequency;
}
