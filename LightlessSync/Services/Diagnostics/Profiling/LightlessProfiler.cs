using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Services.Diagnostics.Profiling;

internal enum ProfileZone : byte
{
    FrameworkUpdate,
    FrameworkUpdateRegular,
    FrameworkUpdateDelayed,
    UIWindowDraw,
    MainUIDraw,
    PairUiSnapshotRefresh,
    PairUiSnapshotBuild,
    MainUiPairListBuild,
    MediatorDispatch,
    ActorReadinessUpdate,
    GameObjectUpdate,
    HavokWorkerExecute,
    DownloadHashCollection,
    DownloadCacheLookup,
    DownloadResponseParse,
    DownloadBlockTransform,
    DownloadFileMetadata,
    DownloadRegistration,
    DownloadCacheRegistration,
    DownloadTextureTracking,
    DownloadDecimationScheduling,
    PairApplyDispatch,
    PairAssetPlan,
    PairAssetResolutionWorker,
    PairAssetSourceLookup,
    PairAssetPreferredPath,
    PairAssetFallbackPath,
    PairPenumbraStateApply,
    PairPenumbraStateUpdate,
    PairPenumbraCollectionAssign,
    PairRedrawRequest,
    PairDirectRedrawRequest,
    PairFrameworkCustomization,
    PairApplyStateUpdate,
    PairApplyFinalize,
    PairPerformanceVram,
    PairPerformanceModelParse,
    PairPerformanceNotification,
    FileCachePathResolution,
    FileCachePathHashing,
    FileCacheContentHashing,
    FileCacheIndexUpdate,
    FileCacheSizeTracking,
    FileCacheMetadataRefresh,
    FileCacheSnapshotRead,
    FileCacheSnapshotWrite,
    FileCacheSnapshotEncode,
    FileCacheSnapshotFlush,
    FileCacheJournalAppend,
    FileCacheJournalRead,
    FileCacheMutationReplay,
    Count,
}

internal ref struct ProfileZoneScope
{
#if LIGHTLESS_TRACY
    private TracyZoneContext _context;

    internal ProfileZoneScope(TracyZoneContext context)
    {
        _context = context;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
#if LIGHTLESS_TRACY
        if (_context.Active != 0)
        {
            LightlessProfiler.EndZone(_context);
            _context = default;
        }
#endif
    }
}

internal static class LightlessProfiler
{
#if LIGHTLESS_TRACY
    private const int Stopped = 0;
    private const int Running = 1;
    private const int Transitioning = 2;
    private const int DynamicSourceLocationLimit = 4096;

    private static readonly nint[] SourceLocations = new nint[(int)ProfileZone.Count];
    private static readonly ConcurrentDictionary<string, nint> DynamicSourceLocations = new(StringComparer.Ordinal);
    private static nint _appInfo;
    private static nuint _appInfoLength;
    private static nint _dynamicSourceLocationFallback;
    private static int _dynamicSourceLocationCount;
    private static int _activeZones;
    private static int _connected;
    private static int _state;
#endif

    internal static bool IsActive
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
#if LIGHTLESS_TRACY
            return Volatile.Read(ref _state) == Running && Volatile.Read(ref _connected) != 0;
#else
            return false;
#endif
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ProfileZoneScope Measure(
        ProfileZone zone,
        [CallerMemberName] string member = "",
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0)
    {
#if LIGHTLESS_TRACY
        int index = (int)zone;
        if ((uint)index >= (uint)SourceLocations.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(zone));
        }

        if (!TryEnterZone())
        {
            return default;
        }

        nint sourceLocation;
        try
        {
            sourceLocation = GetStaticSourceLocation(index, zone, member, file, line);
        }
        catch
        {
            Interlocked.Decrement(ref _activeZones);
            throw;
        }

        return BeginEnteredZone(sourceLocation);
#else
        return default;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ProfileZoneScope Measure(
        string name,
        [CallerMemberName] string member = "",
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0)
    {
#if LIGHTLESS_TRACY
        if (!TryEnterZone())
        {
            return default;
        }

        nint sourceLocation;
        try
        {
            sourceLocation = GetDynamicSourceLocation(name, member, file, line);
        }
        catch
        {
            Interlocked.Decrement(ref _activeZones);
            throw;
        }

        return BeginEnteredZone(sourceLocation);
#else
        return default;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void BeginFrame()
    {
#if LIGHTLESS_TRACY
        if (Volatile.Read(ref _state) != Running)
        {
            return;
        }

        int connected = TracyNative.IsConnected();
        if (Interlocked.Exchange(ref _connected, connected) == 0 && connected != 0)
        {
            TracyNative.EmitAppInfo(_appInfo, _appInfoLength);
        }
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EndFrame()
    {
#if LIGHTLESS_TRACY
        if (Volatile.Read(ref _state) == Running && Volatile.Read(ref _connected) != 0)
        {
            TracyNative.EmitFrameMark(nint.Zero);
        }
#endif
    }

#if LIGHTLESS_TRACY
    internal static void Start(string appInfo)
    {
        if (Interlocked.CompareExchange(ref _state, Transitioning, Stopped) != Stopped)
        {
            return;
        }

        bool nativeStarted = false;
        try
        {
            if (Unsafe.SizeOf<TracyZoneContext>() != 8 || Unsafe.SizeOf<TracySourceLocation>() != 32)
            {
                throw new PlatformNotSupportedException("The Tracy C ABI does not match this process");
            }

            TracyNative.StartupProfiler();
            nativeStarted = true;

            _dynamicSourceLocationFallback = AllocateSourceLocation(new(
                "Additional performance counters",
                "PerformanceCollectorService.LogPerformance",
                "Services/PerformanceCollectorService.cs",
                0));

            _appInfo = Marshal.StringToCoTaskMemUTF8(appInfo);
            _appInfoLength = (nuint)Encoding.UTF8.GetByteCount(appInfo);
            Volatile.Write(ref _state, Running);
        }
        catch
        {
            Volatile.Write(ref _state, Stopped);
            if (nativeStarted)
            {
                TracyNative.ShutdownProfiler();
            }

            ReleaseNativeData();
            throw;
        }
    }

    internal static void Stop()
    {
        if (Interlocked.CompareExchange(ref _state, Transitioning, Running) != Running)
        {
            return;
        }

        Volatile.Write(ref _connected, 0);
        SpinWait.SpinUntil(() => Volatile.Read(ref _activeZones) == 0);

        try
        {
            TracyNative.ShutdownProfiler();
        }
        finally
        {
            ReleaseNativeData();
            Volatile.Write(ref _state, Stopped);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EndZone(TracyZoneContext context)
    {
        try
        {
            TracyNative.EndZone(context);
        }
        finally
        {
            Interlocked.Decrement(ref _activeZones);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEnterZone()
    {
        if (!IsActive)
        {
            return false;
        }

        Interlocked.Increment(ref _activeZones);
        if (IsActive)
        {
            return true;
        }

        Interlocked.Decrement(ref _activeZones);
        return false;
    }

    private static unsafe ProfileZoneScope BeginEnteredZone(nint sourceLocation)
    {
        TracyZoneContext context;
        try
        {
            context = TracyNative.BeginZone((TracySourceLocation*)sourceLocation, 1);
        }
        catch
        {
            Interlocked.Decrement(ref _activeZones);
            throw;
        }

        if (context.Active == 0)
        {
            Interlocked.Decrement(ref _activeZones);
            return default;
        }

        return new ProfileZoneScope(context);
    }

    private static unsafe nint GetStaticSourceLocation(int index, ProfileZone zone, string member, string file, int line)
    {
        nint sourceLocation = Volatile.Read(ref SourceLocations[index]);
        if (sourceLocation != nint.Zero)
        {
            return sourceLocation;
        }

        nint allocated = AllocateSourceLocation(CreateSourceLocation(FormatZoneName(zone), member, file, line));
        sourceLocation = Interlocked.CompareExchange(ref SourceLocations[index], allocated, nint.Zero);
        if (sourceLocation == nint.Zero)
        {
            return allocated;
        }

        NativeMemory.Free((void*)allocated);
        return sourceLocation;
    }

    private static unsafe nint GetDynamicSourceLocation(string name, string member, string file, int line)
    {
        if (DynamicSourceLocations.TryGetValue(name, out var sourceLocation))
        {
            return sourceLocation;
        }

        if (Interlocked.Increment(ref _dynamicSourceLocationCount) > DynamicSourceLocationLimit)
        {
            Interlocked.Decrement(ref _dynamicSourceLocationCount);
            return _dynamicSourceLocationFallback;
        }

        nint allocated = nint.Zero;
        try
        {
            allocated = AllocateSourceLocation(CreateSourceLocation(name, member, file, line));
            if (DynamicSourceLocations.TryAdd(name, allocated))
            {
                return allocated;
            }

            NativeMemory.Free((void*)allocated);
            allocated = nint.Zero;
            Interlocked.Decrement(ref _dynamicSourceLocationCount);
            return DynamicSourceLocations[name];
        }
        catch
        {
            NativeMemory.Free((void*)allocated);
            Interlocked.Decrement(ref _dynamicSourceLocationCount);
            throw;
        }
    }

    private static ProfileZoneDefinition CreateSourceLocation(string name, string member, string file, int line)
    {
        string normalizedFile = NormalizeSourcePath(file);
        string owner = Path.GetFileNameWithoutExtension(normalizedFile);
        return new(name, string.Concat(owner, '.', member), normalizedFile, (uint)Math.Max(line, 0));
    }

    private static string NormalizeSourcePath(string file)
    {
        const string projectSegment = "/LightlessSync/";
        string normalized = file.Replace('\\', '/');
        int projectIndex = normalized.LastIndexOf(projectSegment, StringComparison.OrdinalIgnoreCase);
        return projectIndex >= 0
            ? normalized[(projectIndex + projectSegment.Length)..]
            : Path.GetFileName(normalized);
    }

    private static string FormatZoneName(ProfileZone zone)
    {
        string identifier = zone.ToString();
        StringBuilder name = new(identifier.Length + 8);
        for (int index = 0; index < identifier.Length; index++)
        {
            char current = identifier[index];
            if (index > 0 && char.IsUpper(current)
                && (char.IsLower(identifier[index - 1])
                    || index + 1 < identifier.Length && char.IsLower(identifier[index + 1])))
            {
                name.Append(' ');
            }

            name.Append(current);
        }

        return name.ToString();
    }

    private static unsafe nint AllocateSourceLocation(ProfileZoneDefinition definition)
    {
        int nameLength     = Encoding.UTF8.GetByteCount(definition.Name);
        int functionLength = Encoding.UTF8.GetByteCount(definition.Function);
        int fileLength     = Encoding.UTF8.GetByteCount(definition.File);
        nuint dataSize     = (nuint)sizeof(TracySourceLocation);
        byte* data         = (byte*)NativeMemory.AllocZeroed(dataSize + (nuint)(nameLength + functionLength + fileLength + 3));
        byte* name         = data + dataSize;
        byte* function     = name + nameLength + 1;
        byte* file         = function + functionLength + 1;

        Encoding.UTF8.GetBytes(definition.Name, new Span<byte>(name, nameLength));
        Encoding.UTF8.GetBytes(definition.Function, new Span<byte>(function, functionLength));
        Encoding.UTF8.GetBytes(definition.File, new Span<byte>(file, fileLength));
        *(TracySourceLocation*)data = new((nint)name, (nint)function, (nint)file, definition.Line, CreateZoneColor(definition.Name));
        return (nint)data;
    }

    private static uint CreateZoneColor(string name)
    {
        uint hash = 2166136261;
        foreach (char character in name)
        {
            hash = unchecked((hash ^ character) * 16777619);
        }

        int hue = (int)(hash % 1536);
        int sector = hue / 256;
        uint offset = (uint)(hue % 256);
        const uint low = 92;
        const uint high = 255;
        uint rising = low + ((high - low) * offset / 255);
        uint falling = high - ((high - low) * offset / 255);

        return sector switch
        {
            0 => PackColor(high, rising, low),
            1 => PackColor(falling, high, low),
            2 => PackColor(low, high, rising),
            3 => PackColor(low, falling, high),
            4 => PackColor(rising, low, high),
            _ => PackColor(high, low, falling),
        };
    }

    private static uint PackColor(uint red, uint green, uint blue)
        => (red << 16) | (green << 8) | blue;

    private static unsafe void ReleaseNativeData()
    {
        for (int index = 0; index < SourceLocations.Length; index++)
        {
            NativeMemory.Free((void*)SourceLocations[index]);
            SourceLocations[index] = nint.Zero;
        }

        foreach (var sourceLocation in DynamicSourceLocations.Values)
        {
            NativeMemory.Free((void*)sourceLocation);
        }

        DynamicSourceLocations.Clear();
        _dynamicSourceLocationCount = 0;
        NativeMemory.Free((void*)_dynamicSourceLocationFallback);
        _dynamicSourceLocationFallback = nint.Zero;

        Marshal.FreeCoTaskMem(_appInfo);
        _appInfo = nint.Zero;
        _appInfoLength = 0;
    }

    private readonly record struct ProfileZoneDefinition(
        string Name,
        string Function,
        string File,
        uint Line);
#endif
}
