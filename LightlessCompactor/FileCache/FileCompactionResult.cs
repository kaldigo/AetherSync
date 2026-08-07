using System.Text.Json.Serialization;

namespace LightlessSync.FileCache;

public enum FileCompactionStatus
{
    Unavailable,
    Missing,
    Unsupported,
    BelowMinimumSize,
    AlreadyCompacted,
    Compacted,
    CompressionNotBeneficial,
    AlreadyDecompacted,
    Decompacted,
    Failed
}

public readonly record struct FileCompactionResult(
    FileCompactionStatus Status,
    long OldSizeOnDisk = 0,
    long NewSizeOnDisk = 0,
    int ErrorCode = 0)
{
    public static FileCompactionResult Unavailable => new(FileCompactionStatus.Unavailable);

    [JsonIgnore]
    public bool Handled => Status != FileCompactionStatus.Unavailable;

    [JsonIgnore]
    public bool Succeeded => Status is
        FileCompactionStatus.BelowMinimumSize or
        FileCompactionStatus.AlreadyCompacted or
        FileCompactionStatus.Compacted or
        FileCompactionStatus.CompressionNotBeneficial or
        FileCompactionStatus.AlreadyDecompacted or
        FileCompactionStatus.Decompacted;

    [JsonIgnore]
    public bool SizeChanged => Succeeded && OldSizeOnDisk != NewSizeOnDisk;
}
