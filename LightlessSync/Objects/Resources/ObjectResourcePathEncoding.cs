using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.STD;
using System.Text;

namespace LightlessSync.Objects.Resources;

internal static class ObjectResourcePathEncoding
{
    public const int StackByteLimit = 1024;
    public const int MinimumExternalStringCapacity = 16;

    public delegate TResult TemporaryHandlePathAction<in TState, out TResult>(TState state);

    public static void WriteNullTerminatedUtf8(string path, Span<byte> buffer, int byteCount)
    {
        Encoding.UTF8.GetBytes(path.AsSpan(), buffer[..byteCount]);
        buffer[byteCount] = 0;
    }

    public static unsafe TResult WithTemporaryHandlePath<TState, TResult>(
        ResourceHandle* resourceHandle,
        string path,
        TState state,
        TemporaryHandlePathAction<TState, TResult> action)
    {
        var pathByteCount = Encoding.UTF8.GetByteCount(path);
        Span<byte> pathBytes = pathByteCount <= StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        WriteNullTerminatedUtf8(path, pathBytes, pathByteCount);

        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope(resourceHandle, pathPointer, pathByteCount);
            return action(state);
        }
    }

    public static unsafe bool TryReadActualScopedHandlePath(ResourceHandle* handle, out string actualPath)
    {
        actualPath = string.Empty;
        if (handle == null
            || !ObjectScopedResourcePathUtility.TryParse(handle->FileName.ToString(), out ObjectScopedResourcePath scopedPath))
        {
            return false;
        }

        actualPath = scopedPath.Path;
        return actualPath.Length > 0;
    }
}

internal readonly unsafe ref struct ObjectResourceHandlePathScope
{
    private readonly ResourceHandle* _resourceHandle;
    private readonly StdString _originalFileName;

    public ObjectResourceHandlePathScope(ResourceHandle* resourceHandle, byte* pathPointer, int pathByteCount)
    {
        _resourceHandle = resourceHandle;
        _originalFileName = resourceHandle->FileName;
        resourceHandle->FileName.BufferPtr = pathPointer;
        resourceHandle->FileName.Length = (ulong)pathByteCount;
        resourceHandle->FileName.Capacity = (ulong)Math.Max(pathByteCount, ObjectResourcePathEncoding.MinimumExternalStringCapacity);
    }

    public void Dispose()
        => _resourceHandle->FileName = _originalFileName;
}
