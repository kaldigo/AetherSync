using System.Runtime.InteropServices;
using SharpDX.Direct3D11;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;

namespace LightlessSync.Services.GpuProcessing;

internal static class GpuComputeBufferUtils
{
    public static D3D11Buffer CreateStructuredReadBuffer<T>(Device device, T[] source, out GCHandle sourceHandle)
        where T : unmanaged
    {
        sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
        var stride = Marshal.SizeOf<T>();
        var description = CreateStructuredBufferDescription(source.Length, stride, BindFlags.ShaderResource);
        return new D3D11Buffer(device, sourceHandle.AddrOfPinnedObject(), description);
    }

    public static D3D11Buffer CreateStructuredReadWriteBuffer<T>(Device device, int elementCount, bool includeShaderResource = false)
        where T : unmanaged
    {
        var stride = Marshal.SizeOf<T>();
        var bindFlags = BindFlags.UnorderedAccess;
        if (includeShaderResource)
        {
            bindFlags |= BindFlags.ShaderResource;
        }

        return new D3D11Buffer(device, CreateStructuredBufferDescription(elementCount, stride, bindFlags));
    }

    public static PooledStructuredBuffer RentAndUploadStructuredReadBuffer<T>(
        GpuResourcePoolService resourcePool,
        Device device,
        DeviceContext context,
        T[] source)
        where T : unmanaged
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        var stride = Marshal.SizeOf<T>();
        var pooledBuffer = resourcePool.RentStructuredBuffer(device, source.Length, stride, BindFlags.ShaderResource);
        UploadStructuredBufferData(context, pooledBuffer.Buffer, source, stride);
        return pooledBuffer;
    }

    public static PooledStructuredBuffer RentStructuredReadWriteBuffer<T>(
        GpuResourcePoolService resourcePool,
        Device device,
        int elementCount,
        bool includeShaderResource = false)
        where T : unmanaged
    {
        var stride = Marshal.SizeOf<T>();
        var bindFlags = BindFlags.UnorderedAccess;
        if (includeShaderResource)
        {
            bindFlags |= BindFlags.ShaderResource;
        }

        return resourcePool.RentStructuredBuffer(device, elementCount, stride, bindFlags);
    }

    public static D3D11Buffer CreateConstantBuffer<T>(Device device, T[] constants, out GCHandle constantsHandle)
        where T : unmanaged
    {
        constantsHandle = GCHandle.Alloc(constants, GCHandleType.Pinned);
        var description = new BufferDescription
        {
            SizeInBytes = checked(constants.Length * Marshal.SizeOf<T>()),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ConstantBuffer,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.None,
            StructureByteStride = 0,
        };

        return new D3D11Buffer(device, constantsHandle.AddrOfPinnedObject(), description);
    }

    public static float[] ReadBackFloats(
        Device device,
        DeviceContext context,
        D3D11Buffer sourceBuffer,
        int elementCount,
        GpuResourcePoolService? resourcePool = null)
    {
        var sizeInBytes = checked(elementCount * sizeof(float));
        var pool = resourcePool ?? GpuResourcePoolService.Shared;
        var readbackBuffer = pool.RentReadbackBufferFromRing(device, sizeInBytes);
        context.CopyResource(sourceBuffer, readbackBuffer);
        var mapped = context.MapSubresource(readbackBuffer, 0, MapMode.Read, MapFlags.None);
        try
        {
            var output = new float[elementCount];
            Marshal.Copy(mapped.DataPointer, output, 0, output.Length);
            return output;
        }
        finally
        {
            context.UnmapSubresource(readbackBuffer, 0);
        }
    }

    public static uint[] ReadBackUInts(
        Device device,
        DeviceContext context,
        D3D11Buffer sourceBuffer,
        int elementCount,
        GpuResourcePoolService? resourcePool = null)
    {
        var sizeInBytes = checked(elementCount * sizeof(uint));
        var pool = resourcePool ?? GpuResourcePoolService.Shared;
        var readbackBuffer = pool.RentReadbackBufferFromRing(device, sizeInBytes);
        context.CopyResource(sourceBuffer, readbackBuffer);
        var mapped = context.MapSubresource(readbackBuffer, 0, MapMode.Read, MapFlags.None);
        try
        {
            var signed = new int[elementCount];
            Marshal.Copy(mapped.DataPointer, signed, 0, signed.Length);
            var output = new uint[elementCount];
            for (var i = 0; i < signed.Length; i++)
            {
                output[i] = unchecked((uint)signed[i]);
            }

            return output;
        }
        finally
        {
            context.UnmapSubresource(readbackBuffer, 0);
        }
    }

    private static BufferDescription CreateStructuredBufferDescription(int elementCount, int stride, BindFlags bindFlags)
    {
        return new BufferDescription
        {
            SizeInBytes = checked(elementCount * stride),
            Usage = ResourceUsage.Default,
            BindFlags = bindFlags,
            CpuAccessFlags = CpuAccessFlags.None,
            OptionFlags = ResourceOptionFlags.BufferStructured,
            StructureByteStride = stride,
        };
    }

    private static void UploadStructuredBufferData<T>(
        DeviceContext context,
        D3D11Buffer destinationBuffer,
        T[] source,
        int stride)
        where T : unmanaged
    {
        if (source.Length == 0)
        {
            return;
        }

        var sourceHandle = default(GCHandle);
        var sourcePinned = false;
        try
        {
            sourceHandle = GCHandle.Alloc(source, GCHandleType.Pinned);
            sourcePinned = true;
            var sizeInBytes = checked(source.Length * stride);
            context.UpdateSubresource(destinationBuffer, 0, null, sourceHandle.AddrOfPinnedObject(), sizeInBytes, 0);
        }
        finally
        {
            if (sourcePinned)
            {
                sourceHandle.Free();
            }
        }
    }
}
