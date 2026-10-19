namespace LightlessSync.Services.CharaData.Models;

public record LightlessCharaFileHeader(byte Version, LightlessCharaFileData CharaFileData)
{
    public static readonly byte CurrentVersion = 1;

    public byte Version { get; set; } = Version;
    public LightlessCharaFileData CharaFileData { get; set; } = CharaFileData;
    public string FilePath { get; private set; } = string.Empty;

    public void WriteToStream(BinaryWriter writer)
    {
        writer.Write('M');
        writer.Write('C');
        writer.Write('D');
        writer.Write('F');
        writer.Write(Version);
        var charaFileDataArray = CharaFileData.ToByteArray();
        writer.Write(charaFileDataArray.Length);
        writer.Write(charaFileDataArray);
    }

    public static LightlessCharaFileHeader FromBinaryReader(string path, BinaryReader reader)
    {
        var chars = new string(reader.ReadChars(4));
        if (!string.Equals(chars, "MCDF", StringComparison.Ordinal)) throw new InvalidDataException("Not a Lightless Chara File");

        var version = reader.ReadByte();
        if (version != CurrentVersion)
            throw new InvalidDataException($"Unsupported MCDF version {version}.");

        var dataLength = reader.ReadInt32();
        if (dataLength < 0)
            throw new InvalidDataException("MCDF metadata has a negative length.");

        var data = reader.ReadBytes(dataLength);
        if (data.Length != dataLength)
        {
            throw new EndOfStreamException("Unexpected EOF while reading MCDF metadata.");
        }

        var fileData = LightlessCharaFileData.FromByteArray(data);
        if (fileData.Files.Any(static file => file.Length < 0))
            throw new InvalidDataException("MCDF payload has a negative length.");

        return new(version, fileData) { FilePath = path };
    }

    public static void AdvanceReaderToData(BinaryReader reader)
    {
        _ = FromBinaryReader(string.Empty, reader);
    }
}