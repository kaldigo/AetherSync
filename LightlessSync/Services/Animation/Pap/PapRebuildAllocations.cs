using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed class PapRebuildAllocations : IDisposable
{
    internal const long MaximumBytes = 2L * AnimationGuardPolicy.MaximumPapBytes;
    private readonly Dictionary<nint, int> _handles = [];
    internal long Bytes { get; private set; }

    internal void EnsureAvailable(long bytes)
    {
        if (bytes < 0 || bytes > MaximumBytes - Bytes)
            throw new InvalidDataException("PAP rebuild exceeds the repair buffer budget");
    }

    internal nint Allocate(int bytes)
    {
        EnsureAvailable(bytes);
        nint handle = Marshal.AllocHGlobal(bytes);
        try
        {
            _handles.Add(handle, bytes);
        }
        catch
        {
            Marshal.FreeHGlobal(handle);
            throw;
        }
        Bytes += bytes;
        return handle;
    }

    internal void Release(nint handle)
    {
        if (handle == 0)
            return;
        int bytes = _handles[handle];
        Marshal.FreeHGlobal(handle);
        _handles.Remove(handle);
        Bytes -= bytes;
    }

    public void Dispose()
    {
        foreach (nint handle in _handles.Keys)
            Marshal.FreeHGlobal(handle);
        _handles.Clear();
        Bytes = 0;
    }
}
