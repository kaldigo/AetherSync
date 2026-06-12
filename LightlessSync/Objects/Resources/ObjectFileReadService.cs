using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Utils;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Text;
using ClientFileDescriptor = FFXIVClientStructs.FFXIV.Client.System.File.FileDescriptor;
using ClientFileInterface = FFXIVClientStructs.FFXIV.Client.System.File.FileInterface;
using ClientFileMode = FFXIVClientStructs.FFXIV.Client.System.File.FileMode;
using ClientFileThread = FFXIVClientStructs.FFXIV.Client.System.File.FileThread;

namespace LightlessSync.Objects.Resources;

/// <summary>
/// Tracks active rooted local object resource paths and reports whether Lightless can load them.
/// </summary>
internal interface IObjectFileReadService : IDisposable
{
    /// <summary>
    /// Checks whether one rooted local file path can be loaded by the active object resource hooks.
    /// </summary>
    /// <param name="localFilePath">The rooted local file path in object resource format</param>
    /// <returns>true when the local file path can be loaded by the active object resource hooks</returns>
    bool CanLoadLocalFilePath(string localFilePath);

    /// <summary>
    /// Checks whether one memory resource path can be loaded by the active object resource hooks.
    /// </summary>
    /// <param name="memoryResourcePath">the object memory resource path</param>
    /// <returns>true when the memory resource path can be loaded by the active object resource hooks</returns>
    bool CanLoadMemoryResourcePath(string memoryResourcePath);
}

internal sealed unsafe class ObjectFileReadService : DisposableMediatorSubscriberBase, IObjectFileReadService
{
    private const int CreateFilePathScratchOffset = 0x11;
    private const int CreateFilePathScratchSize = 0x11 + 0x0B + 14;
    private const int FileDescriptorFilePathOffset = 0x70;
    private static readonly nint CustomModelFileFlag = new(0x0B1EC700);

    private delegate byte FileJobDelegate(ClientFileThread* fileThread, ClientFileDescriptor* fileDescriptor, int priority, bool isSync);
    private delegate byte ReadFileDelegate(ClientFileThread* fileThread, ClientFileDescriptor* fileDescriptor, int priority, bool isSync);
    private delegate nint CheckFileStateDelegate(nint service, ulong crc64);
    private delegate byte LoadMdlFileExternDelegate(ResourceHandle* handle, nint unknown0, bool unknown1, nint state);
    private delegate byte LoadMdlFileLocalDelegate(ResourceHandle* handle, nint unknown0, bool unknown1);
    private delegate byte TextureOnLoadDelegate(TextureResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0);
    private delegate byte LoadTexFileLocalDelegate(TextureResourceHandle* handle, int lodLevel, ClientFileDescriptor* descriptor, bool unknown0);
    private delegate void UpdateTextureCategoryDelegate(TextureResourceHandle* handle);
    private delegate byte SoundOnLoadDelegate(ResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0);
    private delegate byte LoadScdFileLocalDelegate(ResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0);

    private readonly ILogger<ObjectFileReadService> _logger;
    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly ObjectResourceLoadScope _loadScope;
    private readonly ThreadLocal<bool> _localTextureLoadPending = new(static () => default);
    private readonly ThreadLocal<bool> _localSoundLoadPending = new(static () => default);
    private readonly ObjectTextureLodService _lodService;
    private readonly IObjectMemoryResourceService _memoryResourceService;
    private readonly ObjectResourceCreateFileHook _createFileHook;
    private readonly ObjectLocalFileTracker _localFileTracker;

    private readonly Hook<FileJobDelegate>? _fileJobHook;
    private readonly Hook<CheckFileStateDelegate>? _checkFileStateHook;
    private readonly Hook<LoadMdlFileExternDelegate>? _loadMdlFileExternHook;
    private readonly Hook<TextureOnLoadDelegate>? _textureOnLoadHook;
    private readonly Hook<SoundOnLoadDelegate>? _soundOnLoadHook;
    private readonly ReadFileDelegate? _readFile;
    private readonly LoadMdlFileLocalDelegate? _loadMdlFileLocal;
    private readonly LoadTexFileLocalDelegate? _loadTexFileLocal;
    private readonly UpdateTextureCategoryDelegate? _updateTextureCategory;
    private readonly LoadScdFileLocalDelegate? _loadScdFileLocal;
    private readonly nint* _rsfService;
    private readonly ObjectDisposalState _disposeState = new();
    private bool _loggedUninitializedRsfService;

    public ObjectFileReadService(
        ILogger<ObjectFileReadService> logger,
        LightlessMediator mediator,
        IObjectResolvedCollectionStore collectionStore,
        ObjectResourceLoadScope loadScope,
        IObjectMemoryResourceService memoryResourceService,
        ObjectTextureLodService lodService,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner) : base(logger, mediator)
    {
        _logger = logger;
        _collectionStore = collectionStore;
        _loadScope = loadScope;
        _memoryResourceService = memoryResourceService;
        _lodService = lodService;
        _createFileHook = new ObjectResourceCreateFileHook(gameInteropProvider);

        _fileJobHook = ObjectInteropHookUtility.CreateHook<FileJobDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceFileJob,
            FileJobDetour);
        _checkFileStateHook = ObjectInteropHookUtility.CreateHook<CheckFileStateDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceCheckFileState,
            CheckFileStateDetour);
        _loadMdlFileExternHook = ObjectInteropHookUtility.CreateHook<LoadMdlFileExternDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceLoadMdlFileExtern,
            LoadMdlFileExternDetour);
        _textureOnLoadHook = ObjectInteropHookUtility.CreateHook<TextureOnLoadDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceTextureOnLoad,
            TextureOnLoadDetour);
        _soundOnLoadHook = ObjectInteropHookUtility.CreateHook<SoundOnLoadDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceSoundOnLoad,
            SoundOnLoadDetour);

        _readFile = ObjectInteropHookUtility.CreateDelegate<ReadFileDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceReadFile);
        _loadMdlFileLocal = ObjectInteropHookUtility.CreateDelegate<LoadMdlFileLocalDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceLoadMdlFileLocal);
        _loadTexFileLocal = ObjectInteropHookUtility.CreateDelegate<LoadTexFileLocalDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceLoadTexFileLocal);
        _loadScdFileLocal = ObjectInteropHookUtility.CreateDelegate<LoadScdFileLocalDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceLoadScdFileLocal);
        _updateTextureCategory = ObjectInteropHookUtility.CreateDelegate<UpdateTextureCategoryDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceUpdateTextureCategory);
        _rsfService = (nint*)ObjectNativeAddressResolver.TryResolveStaticAddress(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceRsfService);

        _localFileTracker = new ObjectLocalFileTracker(collectionStore, TryCreateLocalFileInfo);

        _fileJobHook?.Enable();
        _checkFileStateHook?.Enable();
        _loadMdlFileExternHook?.Enable();
        _textureOnLoadHook?.Enable();
        _soundOnLoadHook?.Enable();
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            base.Dispose(disposing);
            return;
        }

        if (!_disposeState.TryBeginDispose())
        {
            return;
        }

        base.Dispose(disposing);
        ObjectInteropHookUtility.DisposeHook(_fileJobHook);
        ObjectInteropHookUtility.DisposeHook(_checkFileStateHook);
        ObjectInteropHookUtility.DisposeHook(_loadMdlFileExternHook);
        ObjectInteropHookUtility.DisposeHook(_textureOnLoadHook);
        ObjectInteropHookUtility.DisposeHook(_soundOnLoadHook);
        _localFileTracker.Dispose();
        _createFileHook.Dispose();
        _localTextureLoadPending.Dispose();
        _localSoundLoadPending.Dispose();
    }

    public bool CanLoadLocalFilePath(string localFilePath)
        => TryGetLoadableLocalFileKind(localFilePath, out _, out _);

    public bool CanLoadMemoryResourcePath(string memoryResourcePath)
        => _memoryResourceService.TryGetResource(memoryResourcePath, out ObjectMemoryResource memoryResource)
            && CanLoadMemoryResource(memoryResource);

    private ObjectLocalFileInfo? TryCreateLocalFileInfo(string localFilePath)
    {
        if (!TryGetLoadableLocalFileKind(localFilePath, out string normalizedLocalFilePath, out ObjectLocalFileKind kind))
        {
            return null;
        }

        return ObjectLocalFileInfo.FromPath(normalizedLocalFilePath, kind);
    }

    private bool TryGetLoadableLocalFileKind(string localFilePath, out string normalizedLocalFilePath, out ObjectLocalFileKind kind)
    {
        normalizedLocalFilePath = ObjectResourcePathUtility.NormalizeLocalFilePath(localFilePath);
        kind = ObjectLocalFileKind.DirectRead;
        if (IsDisposing)
        {
            return false;
        }

        if (normalizedLocalFilePath.Length == 0)
        {
            return false;
        }

        if (!CanLoadRootedLocalFiles())
        {
            return false;
        }

        kind = ClassifyCustomLocalFile(normalizedLocalFilePath);
        if (!CanLoadLocalFileKind(kind))
        {
            return false;
        }

        return true;
    }

    private byte FileJobDetour(ClientFileThread* fileThread, ClientFileDescriptor* fileDescriptor, int priority, bool isSync)
    {
        if (IsDisposing
            || fileDescriptor == null
            || fileDescriptor->ResourceHandle == null
            || fileDescriptor->FileMode != ClientFileMode.LoadSqPackResource)
        {
            return _fileJobHook!.Original(fileThread, fileDescriptor, priority, isSync);
        }

        string handlePath = fileDescriptor->ResourceHandle->FileName.ToString();
        bool hasScopedPath = ObjectScopedResourcePathUtility.TryParse(handlePath, out ObjectScopedResourcePath scopedPath);
        string normalizedPath = hasScopedPath
            ? scopedPath.Path
            : ObjectResourcePathUtility.NormalizeTrackedPath(handlePath);
        if (ObjectMemoryResourcePathUtility.IsMemoryResourcePath(normalizedPath))
        {
            return _memoryResourceService.TryGetResource(normalizedPath, out ObjectMemoryResource memoryResource)
                && CanLoadMemoryResource(memoryResource)
                ? _memoryResourceService.ReadResource(fileDescriptor, memoryResource)
                : (byte)0;
        }

        if (!ObjectResourcePathUtility.IsLocalFilePath(normalizedPath))
        {
            return hasScopedPath
                ? RunFileJobWithTemporaryResourcePath(fileThread, fileDescriptor, priority, isSync, normalizedPath)
                : _fileJobHook!.Original(fileThread, fileDescriptor, priority, isSync);
        }

        if (_readFile != null
            && (hasScopedPath || _localFileTracker.ContainsLocalFilePath(normalizedPath)))
        {
            return ReadLocalFile(fileThread, fileDescriptor, priority, isSync, normalizedPath, hasScopedPath);
        }

        return hasScopedPath
            ? (byte)0
            : _fileJobHook!.Original(fileThread, fileDescriptor, priority, isSync);
    }

    private byte RunFileJobWithTemporaryResourcePath(
        ClientFileThread* fileThread,
        ClientFileDescriptor* fileDescriptor,
        int priority,
        bool isSync,
        string path)
        => ObjectResourcePathEncoding.WithTemporaryHandlePath(
            fileDescriptor->ResourceHandle,
            path,
            (Hook: _fileJobHook!, FileThread: (nint)fileThread, FileDescriptor: (nint)fileDescriptor, Priority: priority, IsSync: isSync),
            static state => state.Hook.Original(
                (ClientFileThread*)state.FileThread,
                (ClientFileDescriptor*)state.FileDescriptor,
                state.Priority,
                state.IsSync));

    private byte ReadLocalFile(
        ClientFileThread* fileThread,
        ClientFileDescriptor* fileDescriptor,
        int priority,
        bool isSync,
        string normalizedPath,
        bool restoreScopedPath)
    {
        var pathByteCount = Encoding.UTF8.GetByteCount(normalizedPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(normalizedPath, pathBytes, pathByteCount);

        fileDescriptor->FileMode = ClientFileMode.LoadUnpackedResource;
        Span<char> descriptorScratch = stackalloc char[CreateFilePathScratchSize];
        descriptorScratch.Clear();
        fixed (char* scratchPointer = descriptorScratch)
        fixed (byte* pathPointer = pathBytes)
        {
            fileDescriptor->FileInterface = (ClientFileInterface*)((byte*)scratchPointer + 1);
            ObjectResourceCreateFileHook.WritePointerPayload(scratchPointer + CreateFilePathScratchOffset, pathPointer, pathByteCount);
            ObjectResourceCreateFileHook.WritePointerPayload(GetFilePathPointer(fileDescriptor), pathPointer, pathByteCount);

            if (!restoreScopedPath)
            {
                return _readFile!(fileThread, fileDescriptor, priority, isSync);
            }

            using var resourcePath = new ObjectResourceHandlePathScope(fileDescriptor->ResourceHandle, pathPointer, pathByteCount);
            return _readFile!(fileThread, fileDescriptor, priority, isSync);
        }
    }

    private nint CheckFileStateDetour(nint service, ulong crc64)
    {
        if (IsDisposing)
        {
            return _checkFileStateHook!.Original(service, crc64);
        }

        if (_localFileTracker.TryGet(crc64, out ObjectLocalFileKind kind))
        {
            return kind switch
            {
                ObjectLocalFileKind.Model when CanLoadLocalModels() => CustomModelFileFlag,
                ObjectLocalFileKind.Texture when CanLoadLocalTextures() && TrySetLocalLoadPending(_localTextureLoadPending) => nint.Zero,
                ObjectLocalFileKind.Sound when CanLoadLocalSounds() && TrySetLocalLoadPending(_localSoundLoadPending) => nint.Zero,
                _ => _checkFileStateHook!.Original(service, crc64),
            };
        }

        return _checkFileStateHook!.Original(service, crc64);
    }

    private byte LoadMdlFileExternDetour(ResourceHandle* handle, nint unknown0, bool unknown1, nint state)
    {
        if (IsDisposing || state != CustomModelFileFlag)
        {
            return _loadMdlFileExternHook!.Original(handle, unknown0, unknown1, state);
        }

        if (_loadMdlFileLocal == null)
        {
            return 0;
        }

        using var scope = EnterScopedHandleCollectionScope(handle);
        if (!ObjectResourcePathEncoding.TryReadActualScopedHandlePath(handle, out string actualPath))
        {
            return _loadMdlFileLocal(handle, unknown0, unknown1);
        }

        return ObjectResourcePathEncoding.WithTemporaryHandlePath(
            handle,
            actualPath,
            (Owner: this, Handle: (nint)handle, Unknown0: unknown0, Unknown1: unknown1),
            static state => state.Owner._loadMdlFileLocal!(
                (ResourceHandle*)state.Handle,
                state.Unknown0,
                state.Unknown1));
    }

    private byte TextureOnLoadDetour(TextureResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0)
    {
        if (_memoryResourceService.TryReadTextureResource(handle, descriptor, unknown0 != 0, out byte memoryResult))
        {
            return memoryResult;
        }

        var result = _textureOnLoadHook!.Original(handle, descriptor, unknown0);
        if (!TryConsumeLocalLoadPending(_localTextureLoadPending))
        {
            return result;
        }

        if (_loadTexFileLocal == null)
        {
            return 0;
        }

        result = _loadTexFileLocal(handle, _lodService.GetLod(handle), descriptor, unknown0 != 0);
        _updateTextureCategory?.Invoke(handle);
        return result;
    }

    private byte SoundOnLoadDetour(ResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0)
    {
        if (_memoryResourceService.TryReadSoundResource(handle, descriptor, unknown0 != 0, out byte memoryResult))
        {
            return memoryResult;
        }

        byte result = CallSoundOnLoadOriginal(handle, descriptor, unknown0);
        if (!TryConsumeLocalLoadPending(_localSoundLoadPending))
        {
            return result;
        }

        return _loadScdFileLocal != null
            ? _loadScdFileLocal(handle, descriptor, unknown0)
            : (byte)0;
    }

    private byte CallSoundOnLoadOriginal(ResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0)
    {
        if (_rsfService == null || *_rsfService != nint.Zero)
        {
            return _soundOnLoadHook!.Original(handle, descriptor, unknown0);
        }

        if (!_loggedUninitializedRsfService)
        {
            _loggedUninitializedRsfService = true;
            _logger.LogDebug("object local sound resource load reached RSF before service initialization");
        }

        *_rsfService = 1;
        try
        {
            return _soundOnLoadHook!.Original(handle, descriptor, unknown0);
        }
        finally
        {
            *_rsfService = nint.Zero;
        }
    }

    private bool TrySetLocalLoadPending(ThreadLocal<bool> pendingState)
    {
        if (IsDisposing)
        {
            return false;
        }

        return ObjectThreadLocalUtility.TryWrite(pendingState, true);
    }

    private bool TryConsumeLocalLoadPending(ThreadLocal<bool> pendingState)
    {
        if (IsDisposing)
        {
            return false;
        }

        if (!ObjectThreadLocalUtility.TryRead(pendingState, false, out var pending) || !pending)
        {
            return false;
        }

        _ = ObjectThreadLocalUtility.TryWrite(pendingState, false);
        return true;
    }

    private bool IsDisposing
        => _disposeState.IsDisposing;

    private static char* GetFilePathPointer(ClientFileDescriptor* fileDescriptor)
        => (char*)((byte*)fileDescriptor + FileDescriptorFilePathOffset);

    private ObjectResourceLoadScopeToken EnterScopedHandleCollectionScope(ResourceHandle* handle)
    {
        if (handle == null
            || !ObjectScopedResourcePathUtility.TryParse(handle->FileName.ToString(), out ObjectScopedResourcePath scopedPath)
            || !_collectionStore.TryGetCollectionByResourceScopeId(scopedPath.ResourceScopeId, out ObjectCollectionResolveData collection))
        {
            return default;
        }

        return _loadScope.EnterCollectionScope(collection.CollectionId);
    }

    private bool CanLoadLocalModels()
        => _checkFileStateHook != null && _loadMdlFileExternHook != null && _loadMdlFileLocal != null;

    private bool CanLoadLocalTextures()
        => _checkFileStateHook != null && _textureOnLoadHook != null && _loadTexFileLocal != null;

    private bool CanLoadLocalSounds()
        => _checkFileStateHook != null && _soundOnLoadHook != null && _loadScdFileLocal != null && _rsfService != null;

    private bool CanLoadLocalFileKind(ObjectLocalFileKind kind)
        => kind switch
        {
            ObjectLocalFileKind.Model => CanLoadLocalModels(),
            ObjectLocalFileKind.Texture => CanLoadLocalTextures(),
            ObjectLocalFileKind.Sound => CanLoadLocalSounds(),
            _ => true,
        };

    private bool CanLoadMemoryResource(ObjectMemoryResource memoryResource)
        => CanHandleCustomFileJobs()
            && _memoryResourceService.CanLoadMemoryResource(memoryResource)
            && CanRouteMemoryResourceKind(memoryResource.GamePath);

    private bool CanRouteMemoryResourceKind(string gamePath)
        => ObjectPathRules.ClassifyObjectResourcePath(gamePath) switch
        {
            ObjectResourcePathKind.Texture or ObjectResourcePathKind.Atex => _textureOnLoadHook != null,
            ObjectResourcePathKind.Sound => _soundOnLoadHook != null,
            _ => true,
        };

    private bool CanLoadRootedLocalFiles()
        => CanHandleCustomFileJobs() && _readFile != null;

    private bool CanHandleCustomFileJobs()
        => !IsDisposing && _fileJobHook != null;

    private static ObjectLocalFileKind ClassifyCustomLocalFile(string path)
    {
        if (ObjectResourcePathUtility.HasExtension(path, ".mdl"))
        {
            return ObjectLocalFileKind.Model;
        }

        if (ObjectResourcePathUtility.HasExtension(path, ".tex"))
        {
            return ObjectLocalFileKind.Texture;
        }

        if (ObjectResourcePathUtility.HasExtension(path, ".scd"))
        {
            return ObjectLocalFileKind.Sound;
        }

        return ObjectLocalFileKind.DirectRead;
    }
}
