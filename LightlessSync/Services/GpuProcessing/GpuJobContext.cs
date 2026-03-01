using Microsoft.Extensions.Logging;
using SharpDX.Direct3D11;

namespace LightlessSync.Services.GpuProcessing;

[Flags]
public enum GpuJobFlags
{
    None = 0,
    TextureProcessing = 1 << 0,
    ModelProcessing = 1 << 1,
}

internal sealed class GpuJobContext : IDisposable
{
    private readonly IDisposable _operationScope;
    private readonly nint _devicePointer;
    private bool _disposed;

    internal GpuJobContext(
        GpuProcessingService gpuProcessingService,
        ILogger logger,
        CancellationToken cancellationToken,
        GpuJobFlags flags,
        Device device,
        DeviceContext context,
        GpuResourcePoolService resourcePool,
        IDisposable operationScope)
    {
        GpuProcessingService = gpuProcessingService;
        Logger = logger;
        CancellationToken = cancellationToken;
        Flags = flags;
        Device = device;
        Context = context;
        ResourcePool = resourcePool;
        _operationScope = operationScope;
        _devicePointer = device.NativePointer;
    }

    public GpuProcessingService GpuProcessingService { get; }
    public ILogger Logger { get; }
    public CancellationToken CancellationToken { get; }
    public GpuJobFlags Flags { get; }
    public Device Device { get; }
    public DeviceContext Context { get; }
    public GpuResourcePoolService ResourcePool { get; }
    public GpuTelemetryData Telemetry;

    public void ThrowIfCancellationRequested()
        => CancellationToken.ThrowIfCancellationRequested();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Context.Dispose();
        }
        finally
        {
            try
            {
                ResourcePool.Dispose();
            }
            finally
            {
                try
                {
                    GpuResourcePoolService.Shared.InvalidateDeviceResources(_devicePointer);
                    Device.Dispose();
                }
                finally
                {
                    _operationScope.Dispose();
                }
            }
        }
    }
}

internal static class GpuJobContextFactory
{
    public static bool TryCreate(
        GpuProcessingService gpuProcessingService,
        ILogger logger,
        CancellationToken cancellationToken,
        GpuJobFlags flags,
        out GpuJobContext? jobContext)
    {
        jobContext = null;
        if (cancellationToken.IsCancellationRequested || gpuProcessingService.IsDisposed)
        {
            return false;
        }

        IDisposable? operationScope = null;
        GpuResourcePoolService? resourcePool = null;
        Device? device = null;
        DeviceContext? context = null;
        nint d3d11Device = nint.Zero;
        try
        {
            operationScope = gpuProcessingService.EnterOperationScope(cancellationToken, flags);
            cancellationToken.ThrowIfCancellationRequested();

            if (!gpuProcessingService.TryCreateOperationDeviceClone(out d3d11Device) || d3d11Device == nint.Zero)
            {
                operationScope.Dispose();
                operationScope = null;
                return false;
            }

            device = new Device(d3d11Device);
            d3d11Device = nint.Zero;
            context = device.ImmediateContext;
            resourcePool = new GpuResourcePoolService();

            jobContext = new GpuJobContext(
                gpuProcessingService,
                logger,
                cancellationToken,
                flags,
                device,
                context,
                resourcePool,
                operationScope);

            operationScope = null;
            resourcePool = null;
            context = null;
            device = null;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            resourcePool?.Dispose();
            context?.Dispose();
            device?.Dispose();
            operationScope?.Dispose();

            throw;
        }
        catch (ObjectDisposedException)
        {
            resourcePool?.Dispose();
            context?.Dispose();
            device?.Dispose();
            operationScope?.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            resourcePool?.Dispose();
            context?.Dispose();
            device?.Dispose();
            operationScope?.Dispose();

            gpuProcessingService.NotifyOperationFailure(ex);
            logger.LogDebug(ex, "GPU job context initialization failed.");
            return false;
        }
        finally
        {
            if (d3d11Device != nint.Zero)
            {
                GpuProcessingService.ReleaseComObject(ref d3d11Device);
            }
        }
    }
}
