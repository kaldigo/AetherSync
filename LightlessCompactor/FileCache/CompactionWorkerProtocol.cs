namespace LightlessSync.FileCache;

public enum CompactionWorkerCommand
{
    Compact,
    Shutdown
}

public sealed class CompactionWorkerRequest
{
    public CompactionWorkerCommand Command { get; init; }
    public string Path { get; init; } = string.Empty;
}

public sealed class CompactionWorkerResponse
{
    public bool Success { get; init; }
    public FileCompactionResult Result { get; init; } = FileCompactionResult.Unavailable;
    public string? Error { get; init; }
}
