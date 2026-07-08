using Lumina.Data;
using Lumina.Data.Parsing;
using Microsoft.Extensions.Logging;
using Penumbra.GameData.Files.ModelStructs;
using MdlFile = Penumbra.GameData.Files.MdlFile;
using MsLogger = Microsoft.Extensions.Logging.ILogger;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const int VertexDeclarationElementSize = 8;
    private const int StringBlockHeaderSize = 8;

    internal static bool SupportsDecimationRoundTrip(string sourcePath, MsLogger logger)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return true;
        }

        try
        {
            using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return SupportsDecimationRoundTrip(stream);
        }
        catch (Exception ex)
        {
            logger.LogTrace(ex, "Failed to inspect model header for decimation support: {Path}", sourcePath);
            return true;
        }
    }

    private static bool SupportsDecimationRoundTrip(byte[] data, MsLogger logger, string sourcePath)
    {
        try
        {
            using var stream = new MemoryStream(data);
            return SupportsDecimationRoundTrip(stream);
        }
        catch (Exception ex)
        {
            logger.LogTrace(ex, "Failed to inspect model header for decimation support: {Path}", sourcePath);
            return true;
        }
    }

    private static bool SupportsDecimationRoundTrip(Stream stream)
        => !TryReadModelHeader(stream, out var modelHeader)
            || modelHeader.NeckMorphCount == 0;

    private static bool TryReadModelHeader(Stream stream, out ModelHeader modelHeader)
    {
        modelHeader = default;
        using var reader = new LuminaBinaryReader(stream);
        var fileHeader = MdlStructs.ModelFileHeader.Read(reader);
        var vertexDeclarationBytes = checked((long)fileHeader.VertexDeclarationCount * MdlFile.NumVertices * VertexDeclarationElementSize);
        if (!TryAdvance(stream, vertexDeclarationBytes) || stream.Length - stream.Position < StringBlockHeaderSize)
        {
            return false;
        }

        _ = reader.ReadUInt16();
        _ = reader.ReadUInt16();
        var stringSize = reader.ReadUInt32();
        if (!TryAdvance(stream, stringSize))
        {
            return false;
        }

        modelHeader = reader.ReadStructure<ModelHeader>();
        return true;
    }

    private static bool TryAdvance(Stream stream, long bytes)
    {
        if (bytes < 0 || stream.Position > stream.Length - bytes)
        {
            return false;
        }

        stream.Position += bytes;
        return true;
    }
}
