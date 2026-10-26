using Lumina.Data;
using Lumina.Data.Parsing;
using Microsoft.Extensions.Logging;
using Penumbra.GameData.Files.Models;
using MdlFile = Penumbra.GameData.Files.Models.MdlFile;

namespace LightlessSync.Services.ModelDecimation;

internal enum MdlDecimationSupport
{
    Unknown,
    Supported,
    Unsupported,
}

internal static class MdlCompatibilityInspector
{
    private const int VertexDeclarationElementSize = 8;
    private const int StringBlockHeaderSize = 8;

    public static MdlDecimationSupport Inspect(string sourcePath, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return MdlDecimationSupport.Unknown;
        }

        try
        {
            using var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Inspect(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogTrace(ex, "Failed to inspect model header for decimation support: {Path}", sourcePath);
            return MdlDecimationSupport.Unknown;
        }
    }

    public static MdlDecimationSupport Inspect(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            return Inspect(stream);
        }
        catch (Exception)
        {
            return MdlDecimationSupport.Unknown;
        }
    }

    private static MdlDecimationSupport Inspect(Stream stream)
    {
        if (!TryReadModelHeader(stream, out var modelHeader))
        {
            return MdlDecimationSupport.Unknown;
        }

        return modelHeader.NeckMorphCount == 0
            ? MdlDecimationSupport.Supported
            : MdlDecimationSupport.Unsupported;
    }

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
        if (!TryAdvance(stream, stringSize) || stream.Length - stream.Position < System.Runtime.InteropServices.Marshal.SizeOf<ModelHeader>())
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
