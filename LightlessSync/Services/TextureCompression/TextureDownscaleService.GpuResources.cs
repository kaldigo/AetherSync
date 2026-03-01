using System.Runtime.InteropServices;
using LightlessSync.Services.GpuProcessing;
using OtterTex;
using OtterImage = OtterTex.Image;
using SharpDX.Direct3D11;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;
using D3D11MapFlags = SharpDX.Direct3D11.MapFlags;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private const int GpuThreadGroupSize = 8;

    private static byte[] CreateGpuComputeShaderBytecode(string resourceName, string shaderName)
        => GpuShaderCompileService.CreateComputeShaderBytecode(typeof(TextureDownscaleService), resourceName, shaderName);

    private static D3D11Buffer CreateStructuredReadBuffer(Device device, uint[] sourcePixels, out GCHandle sourceHandle)
        => GpuComputeBufferUtils.CreateStructuredReadBuffer(device, sourcePixels, out sourceHandle);

    private static void DispatchGpuBufferPass(
        Device device,
        DeviceContext context,
        ComputeShader shader,
        ShaderResourceView sourceView,
        UnorderedAccessView destinationView,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        uint? constant2Override = null,
        uint? constant3Override = null)
    {
        var constants = new uint[4]
        {
            (uint)sourceWidth,
            (uint)sourceHeight,
            constant2Override ?? (uint)targetWidth,
            constant3Override ?? (uint)targetHeight,
        };

        GCHandle constantsHandle = default;
        var constantsPinned = false;
        try
        {
            using var constantsBuffer = GpuComputeBufferUtils.CreateConstantBuffer(device, constants, out constantsHandle);
            constantsPinned = true;
            using var dispatch = new GpuDispatchBindingScope(context, shader);
            dispatch.SetConstantBuffer(0, constantsBuffer);
            dispatch.SetShaderResource(0, sourceView);
            dispatch.SetUnorderedAccessView(0, destinationView);

            var groupsX = (targetWidth + GpuThreadGroupSize - 1) / GpuThreadGroupSize;
            var groupsY = (targetHeight + GpuThreadGroupSize - 1) / GpuThreadGroupSize;
            dispatch.Dispatch(groupsX, groupsY, 1);
        }
        finally
        {
            if (constantsPinned)
            {
                constantsHandle.Free();
            }
        }
    }

    private static uint[] ReadBackGpuPixelBuffer(
        Device device,
        DeviceContext context,
        D3D11Buffer sourceBuffer,
        int pixelCount,
        GpuResourcePoolService resourcePool)
        => GpuComputeBufferUtils.ReadBackUInts(device, context, sourceBuffer, pixelCount, resourcePool);

    private static Texture2DDescription CreateGpuTexture2DDescription(in TexMeta meta, SharpDX.DXGI.Format format, bool isStaging)
    {
        var arraySize = GetTexture2DArraySize(meta);
        return new Texture2DDescription
        {
            Width = Math.Max(1, meta.Width),
            Height = Math.Max(1, meta.Height),
            MipLevels = Math.Max(1, meta.MipLevels),
            ArraySize = arraySize,
            Format = format,
            SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
            Usage = isStaging ? ResourceUsage.Staging : ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CpuAccessFlags = isStaging ? CpuAccessFlags.Read : CpuAccessFlags.None,
            OptionFlags = isStaging
                ? ResourceOptionFlags.None
                : meta.IsCubeMap ? ResourceOptionFlags.TextureCube : ResourceOptionFlags.None,
        };
    }

    private static void UploadGpuTexture2DSubresources(
        DeviceContext context,
        Texture2D destination,
        ScratchImage source,
        in TexMeta meta,
        CancellationToken cancellationToken)
    {
        var itemCount = Math.Max(1, meta.ArraySize);
        var faceCount = GetTexture2DFaceCount(meta);
        for (var item = 0; item < itemCount; item++)
        {
            for (var face = 0; face < faceCount; face++)
            {
                var arraySlice = item * faceCount + face;
                for (var mip = 0; mip < meta.MipLevels; mip++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var image = source.GetImage(mip, item, face);
                    var subresource = Resource.CalculateSubResourceIndex(mip, arraySlice, meta.MipLevels);
                    context.UpdateSubresource(destination, subresource, null, image.Pixels, image.RowPitch, image.SlicePitch);
                }
            }
        }
    }

    private static void ReadGpuTexture2DToScratch(
        DeviceContext context,
        Texture2D source,
        ScratchImage destination,
        in TexMeta destinationMeta,
        CancellationToken cancellationToken)
    {
        var itemCount = Math.Max(1, destinationMeta.ArraySize);
        var faceCount = GetTexture2DFaceCount(destinationMeta);
        for (var item = 0; item < itemCount; item++)
        {
            for (var face = 0; face < faceCount; face++)
            {
                var arraySlice = item * faceCount + face;
                for (var mip = 0; mip < destinationMeta.MipLevels; mip++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var subresource = Resource.CalculateSubResourceIndex(mip, arraySlice, destinationMeta.MipLevels);
                    var mapped = context.MapSubresource(source, subresource, MapMode.Read, D3D11MapFlags.None);
                    try
                    {
                        var destinationImage = destination.GetImage(mip, item, face);
                        CopyMappedImage(mapped.DataPointer, mapped.RowPitch, mapped.SlicePitch, destinationImage);
                    }
                    finally
                    {
                        context.UnmapSubresource(source, subresource);
                    }
                }
            }
        }
    }

    private static int GetTexture2DFaceCount(in TexMeta meta)
        => meta.IsCubeMap ? 6 : 1;

    private static int GetTexture2DArraySize(in TexMeta meta)
        => checked(Math.Max(1, meta.ArraySize) * GetTexture2DFaceCount(meta));

    private static unsafe void CopyMappedImage(nint sourceDataPointer, int sourceRowPitch, int sourceSlicePitch, in OtterImage destination)
    {
        if (sourceRowPitch <= 0
            || sourceSlicePitch <= 0
            || destination.RowPitch <= 0
            || destination.SlicePitch <= 0)
        {
            var bytesToCopy = Math.Min(sourceSlicePitch, destination.SlicePitch);
            System.Buffer.MemoryCopy((void*)sourceDataPointer, (void*)destination.Pixels, destination.SlicePitch, bytesToCopy);
            return;
        }

        var sourceRows = Math.Max(1, sourceSlicePitch / sourceRowPitch);
        var destinationRows = Math.Max(1, destination.SlicePitch / destination.RowPitch);
        var rowCount = Math.Max(1, Math.Min(sourceRows, destinationRows));
        var bytesPerRow = Math.Min(sourceRowPitch, destination.RowPitch);

        var sourcePointer = (byte*)sourceDataPointer;
        var destinationPointer = (byte*)destination.Pixels;
        for (var row = 0; row < rowCount; row++)
        {
            System.Buffer.MemoryCopy(sourcePointer, destinationPointer, destination.RowPitch, bytesPerRow);
            sourcePointer += sourceRowPitch;
            destinationPointer += destination.RowPitch;
        }
    }

    private static void ReleaseStructuredBuffer(
        GpuResourcePoolService resourcePool,
        D3D11Buffer? buffer,
        ShaderResourceView? view,
        PooledStructuredBuffer? pooledBuffer)
    {
        if (pooledBuffer is not null)
        {
            ReturnPooledStructuredBuffer(resourcePool, pooledBuffer);
            return;
        }

        view?.Dispose();
        buffer?.Dispose();
    }

    private static PooledStructuredBuffer RentPooledStructuredBuffer(
        GpuResourcePoolService resourcePool,
        Device device,
        int pixelCount,
        BindFlags bindFlags)
        => resourcePool.RentStructuredBuffer(device, pixelCount, bindFlags);

    private static void ReturnPooledStructuredBuffer(GpuResourcePoolService resourcePool, PooledStructuredBuffer? buffer)
        => resourcePool.ReturnStructuredBuffer(buffer);

    private static PooledTexture2D RentPooledTexture2D(
        GpuResourcePoolService resourcePool,
        Device device,
        in Texture2DDescription description)
        => resourcePool.RentTexture2D(device, description);

    private static void ReturnPooledTexture2D(GpuResourcePoolService resourcePool, PooledTexture2D? texture)
        => resourcePool.ReturnTexture2D(texture);
}
