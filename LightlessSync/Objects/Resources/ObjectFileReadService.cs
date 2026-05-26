using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using LightlessSync.Objects.Utils;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.String.Classes;
using System.Runtime.InteropServices;
using System.Text;
using ClientFileDescriptor = FFXIVClientStructs.FFXIV.Client.System.File.FileDescriptor;
using ClientFileInterface = FFXIVClientStructs.FFXIV.Client.System.File.FileInterface;
using ClientFileMode = FFXIVClientStructs.FFXIV.Client.System.File.FileMode;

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
}

internal sealed unsafe class ObjectFileReadService : DisposableMediatorSubscriberBase, IObjectFileReadService
{
    private const int CreateFilePathScratchOffset = 0x11;
    private const int CreateFilePathScratchSize = 0x11 + 0x0B + 14;
    private const int FileDescriptorFilePathOffset = 0x70;
    private static readonly nint CustomModelFileFlag = new(0x0B1EC700);

    private sealed class LodService
    {
        [Signature(ObjectSignatures.LodConfig)]
        private readonly nint _lodConfig = nint.Zero;

        public LodService(IGameInteropProvider gameInteropProvider)
            => gameInteropProvider.InitializeFromAttributes(this);

        public byte GetLod(TextureResourceHandle* handle)
        {
            if (handle->ChangeLod)
            {
                var config = *(byte*)_lodConfig + 0xE;
                if (config == byte.MaxValue)
                {
                    return 2;
                }
            }

            return 0;
        }
    }

    private delegate byte ReadSqPackDelegate(nint resourceManager, ClientFileDescriptor* fileDescriptor, int priority, bool isSync);
    private delegate byte ReadFileDelegate(nint resourceManager, ClientFileDescriptor* fileDescriptor, int priority, bool isSync);
    private delegate nint CheckFileStateDelegate(nint service, ulong crc64);
    private delegate byte LoadMdlFileExternDelegate(ResourceHandle* handle, nint unknown0, bool unknown1, nint state);
    private delegate byte LoadMdlFileLocalDelegate(ResourceHandle* handle, nint unknown0, bool unknown1);
    private delegate byte TextureOnLoadDelegate(TextureResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0);
    private delegate byte LoadTexFileLocalDelegate(TextureResourceHandle* handle, int lodLevel, ClientFileDescriptor* descriptor, bool unknown0);
    private delegate void UpdateTextureCategoryDelegate(TextureResourceHandle* handle);

    private readonly ILogger<ObjectFileReadService> _logger;
    private volatile bool _penumbraPluginLoaded;
    private readonly ThreadLocal<bool> _localTextureLoadPending = new(static () => default);
    private readonly LodService _lodService;
    private readonly ObjectResourceCreateFileHook _createFileHook;
    private readonly ObjectLocalFileTracker _localFileTracker;

    private readonly Hook<ReadSqPackDelegate>? _readSqPackHook;
    private readonly Hook<CheckFileStateDelegate>? _checkFileStateHook;
    private readonly Hook<LoadMdlFileExternDelegate>? _loadMdlFileExternHook;
    private readonly Hook<TextureOnLoadDelegate>? _textureOnLoadHook;
    private readonly ReadFileDelegate? _readFile;
    private readonly LoadMdlFileLocalDelegate? _loadMdlFileLocal;
    private readonly LoadTexFileLocalDelegate? _loadTexFileLocal;
    private readonly UpdateTextureCategoryDelegate? _updateTextureCategory;
    private readonly ObjectDisposalState _disposeState = new();

    public ObjectFileReadService(
        ILogger<ObjectFileReadService> logger,
        LightlessMediator mediator,
        IDalamudPluginInterface pluginInterface,
        IObjectResolvedCollectionStore collectionStore,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner) : base(logger, mediator)
    {
        _logger = logger;
        _penumbraPluginLoaded = IsPenumbraPluginLoaded(pluginInterface);
        _lodService = new LodService(gameInteropProvider);
        _createFileHook = new ObjectResourceCreateFileHook(gameInteropProvider);

        _readSqPackHook = ObjectInteropHookUtility.CreateHook<ReadSqPackDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceReadSqPack,
            ReadSqPackDetour);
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
        _updateTextureCategory = ObjectInteropHookUtility.CreateDelegate<UpdateTextureCategoryDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceUpdateTextureCategory);

        _localFileTracker = new ObjectLocalFileTracker(collectionStore, TryCreateLocalFileInfo);

        _readSqPackHook?.Enable();
        _checkFileStateHook?.Enable();
        _loadMdlFileExternHook?.Enable();
        _textureOnLoadHook?.Enable();

        Mediator.Subscribe<PenumbraInitializedMessage>(this, _ => HandlePenumbraPluginLoaded());
        Mediator.Subscribe<PenumbraDisposedMessage>(this, _ => HandlePenumbraPluginDisposed());
        RefreshPenumbraPluginLoaded(pluginInterface);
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
        ObjectInteropHookUtility.DisposeHook(_readSqPackHook);
        ObjectInteropHookUtility.DisposeHook(_checkFileStateHook);
        ObjectInteropHookUtility.DisposeHook(_loadMdlFileExternHook);
        ObjectInteropHookUtility.DisposeHook(_textureOnLoadHook);
        _localFileTracker.Dispose();
        _createFileHook.Dispose();
        _localTextureLoadPending.Dispose();
    }

    public bool CanLoadLocalFilePath(string localFilePath)
        => TryGetLoadableLocalFileKind(localFilePath, out _, out _);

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
        if ((kind == ObjectLocalFileKind.Model && !CanLoadLocalModels())
         || (kind == ObjectLocalFileKind.Texture && !CanLoadLocalTextures())
         || kind == ObjectLocalFileKind.Sound)
        {
            return false;
        }

        return true;
    }

    private byte ReadSqPackDetour(nint resourceManager, ClientFileDescriptor* fileDescriptor, int priority, bool isSync)
    {
        if (IsDisposing
            || fileDescriptor == null
            || fileDescriptor->ResourceHandle == null)
        {
            return _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
        }

        string handlePath = fileDescriptor->ResourceHandle->FileName.ToString();
        bool hasScopedPath = ObjectScopedResourcePathUtility.TryParse(handlePath, out ObjectScopedResourcePath scopedPath);
        string normalizedPath = hasScopedPath
            ? scopedPath.Path
            : ObjectResourcePathUtility.NormalizeTrackedPath(handlePath);
        if (!ObjectResourcePathUtility.IsLocalFilePath(normalizedPath))
        {
            return hasScopedPath
                ? ReadSqPackWithTemporaryResourcePath(resourceManager, fileDescriptor, priority, isSync, normalizedPath)
                : _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
        }

        if (_readFile != null
            && (hasScopedPath || _localFileTracker.ContainsLocalFilePath(normalizedPath)))
        {
            return ReadLocalFile(resourceManager, fileDescriptor, priority, isSync, normalizedPath, hasScopedPath);
        }

        return hasScopedPath && !_penumbraPluginLoaded
            ? (byte)0
            : hasScopedPath
                ? ReadSqPackWithTemporaryResourcePath(resourceManager, fileDescriptor, priority, isSync, normalizedPath)
                : _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
    }

    private byte ReadSqPackWithTemporaryResourcePath(
        nint resourceManager,
        ClientFileDescriptor* fileDescriptor,
        int priority,
        bool isSync,
        string path)
    {
        var pathByteCount = Encoding.UTF8.GetByteCount(path);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(path, pathBytes, pathByteCount);

        fixed (byte* pathPointer = pathBytes)
        {
            using var resourcePath = new ObjectResourceHandlePathScope(fileDescriptor->ResourceHandle, pathPointer, pathByteCount);
            return _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
        }
    }

    private byte ReadLocalFile(
        nint resourceManager,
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
            ObjectResourceCreateFileHook.WritePtr(scratchPointer + CreateFilePathScratchOffset, pathPointer, pathByteCount);
            ObjectResourceCreateFileHook.WritePtr(GetFilePathPointer(fileDescriptor), pathPointer, pathByteCount);

            if (!restoreScopedPath)
            {
                return _readFile!(resourceManager, fileDescriptor, priority, isSync);
            }

            using var resourcePath = new ObjectResourceHandlePathScope(fileDescriptor->ResourceHandle, pathPointer, pathByteCount);
            return _readFile!(resourceManager, fileDescriptor, priority, isSync);
        }
    }

    private void HandlePenumbraPluginLoaded()
    {
        if (IsDisposing)
        {
            return;
        }

        _penumbraPluginLoaded = true;
        _localFileTracker.Refresh();
    }

    private void HandlePenumbraPluginDisposed()
    {
        if (IsDisposing)
        {
            return;
        }

        _penumbraPluginLoaded = false;
        _localFileTracker.Refresh();
    }

    private void RefreshPenumbraPluginLoaded(IDalamudPluginInterface pluginInterface)
    {
        if (IsDisposing)
        {
            return;
        }

        _penumbraPluginLoaded = IsPenumbraPluginLoaded(pluginInterface);
        _localFileTracker.Refresh();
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
                ObjectLocalFileKind.Texture when CanLoadLocalTextures() && TrySetTextureLocalLoadPending() => nint.Zero,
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

        return _loadMdlFileLocal != null
            ? _loadMdlFileLocal(handle, unknown0, unknown1)
            : (byte)0;
    }

    private byte TextureOnLoadDetour(TextureResourceHandle* handle, ClientFileDescriptor* descriptor, byte unknown0)
    {
        var result = _textureOnLoadHook!.Original(handle, descriptor, unknown0);
        if (!TryConsumeTextureLoadPending())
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

    private bool TrySetTextureLocalLoadPending()
    {
        if (IsDisposing)
        {
            return false;
        }

        return ObjectThreadLocalUtility.TryWrite(_localTextureLoadPending, true);
    }

    private bool TryConsumeTextureLoadPending()
    {
        if (IsDisposing)
        {
            return false;
        }

        if (!ObjectThreadLocalUtility.TryRead(_localTextureLoadPending, false, out var pending) || !pending)
        {
            return false;
        }

        _ = ObjectThreadLocalUtility.TryWrite(_localTextureLoadPending, false);
        return true;
    }

    private bool IsDisposing
        => _disposeState.IsDisposing;

    private static char* GetFilePathPointer(ClientFileDescriptor* fileDescriptor)
        => (char*)((byte*)fileDescriptor + FileDescriptorFilePathOffset);

    private bool CanLoadLocalModels()
        => _loadMdlFileExternHook != null && _loadMdlFileLocal != null;

    private bool CanLoadLocalTextures()
        => _textureOnLoadHook != null && _loadTexFileLocal != null;

    private bool CanLoadRootedLocalFiles()
        => _penumbraPluginLoaded || _readFile != null;

    private static bool IsPenumbraPluginLoaded(IDalamudPluginInterface pluginInterface)
        => pluginInterface.InstalledPlugins.Any(static plugin
            => plugin.IsLoaded && string.Equals(plugin.InternalName, "Penumbra", StringComparison.OrdinalIgnoreCase));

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

    private sealed class ObjectResourceCreateFileHook : IDisposable
    {
        private const int PointerPayloadSize = 28;
        private const int FileNameStorageSize = Utf8GamePath.MaxGamePathLength;
        private const char Prefix = (char)((byte)'L' | (('?' & 0x00FF) << 8));
        private static readonly nint InvalidHandleValue = new(-1);

        private delegate nint CreateFileWDelegate(char* fileName, uint access, uint shareMode, nint security, uint creation, uint flags, nint template);

        private readonly Hook<CreateFileWDelegate> _createFileHook;
        private readonly ThreadLocal<nint> _fileNameStorage = new(SetupStorage, true);
        private readonly ObjectDisposalState _disposeState = new();

        public ObjectResourceCreateFileHook(IGameInteropProvider gameInteropProvider)
        {
            _createFileHook = gameInteropProvider.HookFromImport<CreateFileWDelegate>(
                null,
                "KERNEL32.dll",
                "CreateFileW",
                0,
                CreateFileWDetour);
            _createFileHook.Enable();
        }

        public void Dispose()
        {
            if (!_disposeState.TryBeginDispose())
            {
                return;
            }

            ObjectInteropHookUtility.DisposeHook(_createFileHook);
            foreach (var pointer in _fileNameStorage.Values)
            {
                Marshal.FreeHGlobal(pointer);
            }

            _fileNameStorage.Dispose();
        }

        public static void WritePtr(char* buffer, byte* address, int length)
        {
            buffer[0] = Prefix;

            var ptr = (byte*)buffer;
            var addressValue = (ulong)address;
            var lengthValue = (uint)length;

            NativeMemory.Fill(ptr + 2, 23, 0xFF);

            ptr[2] = (byte)(addressValue >> 0);
            ptr[4] = (byte)(addressValue >> 8);
            ptr[6] = (byte)(addressValue >> 16);
            ptr[8] = (byte)(addressValue >> 24);
            ptr[10] = (byte)(addressValue >> 32);
            ptr[12] = (byte)(addressValue >> 40);
            ptr[14] = (byte)(addressValue >> 48);
            ptr[16] = (byte)(addressValue >> 56);

            ptr[18] = (byte)(lengthValue >> 0);
            ptr[20] = (byte)(lengthValue >> 8);
            ptr[22] = (byte)(lengthValue >> 16);
            ptr[24] = (byte)(lengthValue >> 24);

            ptr[PointerPayloadSize - 2] = 0;
            ptr[PointerPayloadSize - 1] = 0;
        }

        private static nint SetupStorage()
        {
            var pointer = (char*)Marshal.AllocHGlobal(2 * FileNameStorageSize);
            pointer[0] = '\\';
            pointer[1] = '\\';
            pointer[2] = '?';
            pointer[3] = '\\';
            pointer[4] = '\0';
            return (nint)pointer;
        }

        private nint CreateFileWDetour(char* fileName, uint access, uint shareMode, nint security, uint creation, uint flags, nint template)
        {
            if (CheckPointer(fileName, out var actualName))
            {
                return TryWriteFileName(actualName, out char* translatedPointer)
                    ? _createFileHook.OriginalDisposeSafe(translatedPointer, access, shareMode, security, creation, flags, template)
                    : InvalidHandleValue;
            }

            return _createFileHook.OriginalDisposeSafe(fileName, access, shareMode, security, creation, flags, template);
        }

        private bool TryWriteFileName(ReadOnlySpan<byte> actualName, out char* fileName)
        {
            fileName = null;
            if (_disposeState.IsDisposing
                || !ObjectThreadLocalUtility.TryRead(_fileNameStorage, nint.Zero, out var fileNameStorage)
                || fileNameStorage == nint.Zero)
            {
                return false;
            }

            var span = new Span<char>((char*)fileNameStorage + 4, FileNameStorageSize - 4);
            if (Encoding.UTF8.GetCharCount(actualName) >= span.Length)
            {
                return false;
            }

            var written = Encoding.UTF8.GetChars(actualName, span);
            for (var i = 0; i < written; ++i)
            {
                if (span[i] == '/')
                {
                    span[i] = '\\';
                }
            }

            span[written] = '\0';
            fileName = (char*)fileNameStorage;
            return true;
        }

        private static bool CheckPointer(char* buffer, out ReadOnlySpan<byte> fileName)
        {
            if (buffer == null || buffer[0] != Prefix)
            {
                fileName = ReadOnlySpan<byte>.Empty;
                return false;
            }

            var ptr = (byte*)buffer;

            var address = 0ul;
            address |= (ulong)ptr[2] << 0;
            address |= (ulong)ptr[4] << 8;
            address |= (ulong)ptr[6] << 16;
            address |= (ulong)ptr[8] << 24;
            address |= (ulong)ptr[10] << 32;
            address |= (ulong)ptr[12] << 40;
            address |= (ulong)ptr[14] << 48;
            address |= (ulong)ptr[16] << 56;

            var length = 0u;
            length |= (uint)ptr[18] << 0;
            length |= (uint)ptr[20] << 8;
            length |= (uint)ptr[22] << 16;
            length |= (uint)ptr[24] << 24;

            if (address == 0 || length == 0 || length > int.MaxValue)
            {
                fileName = ReadOnlySpan<byte>.Empty;
                return false;
            }

            fileName = new ReadOnlySpan<byte>((void*)address, (int)length);
            return true;
        }
    }
}
