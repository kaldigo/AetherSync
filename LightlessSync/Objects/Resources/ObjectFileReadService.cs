using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using LightlessSync.Objects.Utils;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.String.Classes;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Objects.Resources;

/// <summary>
/// Tracks rooted local object resource paths and reports whether Lightless can load them.
/// </summary>
internal interface IObjectFileReadService : IDisposable
{
    /// <summary>
    /// Tries to track one rooted local file path so the native resource loader can recognize it later.
    /// </summary>
    /// <param name="localFilePath">The rooted local file path in object resource format</param>
    /// <returns>true when the local file path can be loaded by the active object resource hooks</returns>
    bool TryTrackLocalFilePath(string localFilePath);
}

internal sealed unsafe class ObjectFileReadService : DisposableMediatorSubscriberBase, IObjectFileReadService
{
    private const int CreateFilePathScratchOffset = 0x11;
    private const int CreateFilePathScratchSize = 0x11 + 0x0B + 14;
    private static readonly nint CustomModelFileFlag = new(0x0B1EC700);

    [StructLayout(LayoutKind.Explicit)]
#pragma warning disable S4487
    private struct SeFileDescriptor
    {
        [FieldOffset(0x00)] public FileMode FileMode;
        [FieldOffset(0x30)] public void* FileDescriptor;
        [FieldOffset(0x50)] public ResourceHandle* ResourceHandle;
        [FieldOffset(0x70)] public char Utf16FileName;
    }
#pragma warning restore S4487

    private enum FileMode : byte
    {
        LoadUnpackedResource = 0,
        LoadFileResource = 1,
        LoadIndexResource = 0xA,
        LoadSqPackResource = 0xB,
    }

    private enum CustomLocalFileKind
    {
        Unknown,
        Model,
        Texture,
        Sound,
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct TextureResourceHandleShim
    {
        [FieldOffset(0x0)] public TextureResourceHandle Handle;
        [FieldOffset(0x104)] public byte SomeLodFlag;

        public bool ChangeLod
            => (SomeLodFlag & 1) != 0;
    }

    private sealed class LodService
    {
        [Signature(ObjectSignatures.LodConfig)]
        private readonly nint _lodConfig = nint.Zero;

        public LodService(IGameInteropProvider gameInteropProvider)
            => gameInteropProvider.InitializeFromAttributes(this);

        public byte GetLod(TextureResourceHandle* handle)
        {
            if (((TextureResourceHandleShim*)handle)->ChangeLod)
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

    private delegate byte ReadSqPackDelegate(nint resourceManager, SeFileDescriptor* fileDescriptor, int priority, bool isSync);
    private delegate byte ReadFileDelegate(nint resourceManager, SeFileDescriptor* fileDescriptor, int priority, bool isSync);
    private delegate nint CheckFileStateDelegate(nint service, ulong crc64);
    private delegate byte LoadMdlFileExternDelegate(ResourceHandle* handle, nint unknown0, bool unknown1, nint state);
    private delegate byte LoadMdlFileLocalDelegate(ResourceHandle* handle, nint unknown0, bool unknown1);
    private delegate byte TextureOnLoadDelegate(TextureResourceHandle* handle, SeFileDescriptor* descriptor, byte unknown0);
    private delegate byte LoadTexFileLocalDelegate(TextureResourceHandle* handle, int lodLevel, SeFileDescriptor* descriptor, bool unknown0);
    private delegate void UpdateTextureCategoryDelegate(TextureResourceHandle* handle);

    private readonly ILogger<ObjectFileReadService> _logger;
    private volatile bool _penumbraPluginLoaded;
    private readonly ConcurrentDictionary<ulong, CustomLocalFileKind> _trackedLocalFileCrc = new();
    private readonly ThreadLocal<bool> _localTextureLoadPending = new(static () => default);
    private readonly LodService _lodService;
    private readonly ObjectResourceCreateFileHook _createFileHook;

    private readonly Hook<ReadSqPackDelegate>? _readSqPackHook;
    private readonly Hook<CheckFileStateDelegate>? _checkFileStateHook;
    private readonly Hook<LoadMdlFileExternDelegate>? _loadMdlFileExternHook;
    private readonly Hook<TextureOnLoadDelegate>? _textureOnLoadHook;
    private readonly ReadFileDelegate? _readFile;
    private readonly LoadMdlFileLocalDelegate? _loadMdlFileLocal;
    private readonly LoadTexFileLocalDelegate? _loadTexFileLocal;
    private readonly UpdateTextureCategoryDelegate? _updateTextureCategory;

    public ObjectFileReadService(
        ILogger<ObjectFileReadService> logger,
        LightlessMediator mediator,
        IDalamudPluginInterface pluginInterface,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner) : base(logger, mediator)
    {
        _logger = logger;
        _penumbraPluginLoaded = pluginInterface.InstalledPlugins.Any(static plugin
            => plugin.IsLoaded && string.Equals(plugin.InternalName, "Penumbra", StringComparison.OrdinalIgnoreCase));
        _lodService = new LodService(gameInteropProvider);
        _createFileHook = new ObjectResourceCreateFileHook(gameInteropProvider);

        Mediator.Subscribe<PenumbraInitializedMessage>(this, _ => _penumbraPluginLoaded = true);
        Mediator.Subscribe<PenumbraDisposedMessage>(this, _ => _penumbraPluginLoaded = false);

        _readSqPackHook = ObjectInteropHookUtility.CreateHook<ReadSqPackDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceReadSqPack.Signature,
            ReadSqPackDetour,
            ObjectSignatures.ResourceReadSqPack.Label);
        _checkFileStateHook = ObjectInteropHookUtility.CreateHook<CheckFileStateDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceCheckFileState.Signature,
            CheckFileStateDetour,
            ObjectSignatures.ResourceCheckFileState.Label);
        _loadMdlFileExternHook = ObjectInteropHookUtility.CreateHook<LoadMdlFileExternDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceLoadMdlFileExtern.Signature,
            LoadMdlFileExternDetour,
            ObjectSignatures.ResourceLoadMdlFileExtern.Label);
        _textureOnLoadHook = ObjectInteropHookUtility.CreateHook<TextureOnLoadDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ObjectSignatures.ResourceTextureOnLoad.Signature,
            TextureOnLoadDetour,
            ObjectSignatures.ResourceTextureOnLoad.Label);

        _readFile = ObjectInteropHookUtility.CreateDelegate<ReadFileDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceReadFile.Signature,
            ObjectSignatures.ResourceReadFile.Label);
        _loadMdlFileLocal = ObjectInteropHookUtility.CreateDelegate<LoadMdlFileLocalDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceLoadMdlFileLocal.Signature,
            ObjectSignatures.ResourceLoadMdlFileLocal.Label);
        _loadTexFileLocal = ObjectInteropHookUtility.CreateDelegate<LoadTexFileLocalDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceLoadTexFileLocal.Signature,
            ObjectSignatures.ResourceLoadTexFileLocal.Label);
        _updateTextureCategory = ObjectInteropHookUtility.CreateDelegate<UpdateTextureCategoryDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceUpdateTextureCategory.Signature,
            ObjectSignatures.ResourceUpdateTextureCategory.Label);

        _readSqPackHook?.Enable();
        _checkFileStateHook?.Enable();
        _loadMdlFileExternHook?.Enable();
        _textureOnLoadHook?.Enable();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing)
        {
            return;
        }

        _readSqPackHook?.Dispose();
        _checkFileStateHook?.Dispose();
        _loadMdlFileExternHook?.Dispose();
        _textureOnLoadHook?.Dispose();
        _createFileHook.Dispose();
        _localTextureLoadPending.Dispose();
    }

    public bool TryTrackLocalFilePath(string localFilePath)
    {
        var normalizedLocalFilePath = ObjectResourcePathUtility.NormalizeLocalFilePath(localFilePath);
        if (normalizedLocalFilePath.Length == 0)
        {
            return false;
        }

        if (!CanLoadRootedLocalFiles())
        {
            return false;
        }

        var kind = ClassifyCustomLocalFile(normalizedLocalFilePath);
        if ((kind == CustomLocalFileKind.Model && !CanLoadLocalModels())
         || (kind == CustomLocalFileKind.Texture && !CanLoadLocalTextures())
         || kind == CustomLocalFileKind.Sound)
        {
            return false;
        }

        if (kind == CustomLocalFileKind.Unknown)
        {
            return true;
        }

        var crc64 = new FullPath(normalizedLocalFilePath).Crc64;
        _trackedLocalFileCrc.TryAdd(crc64, kind);
        return true;
    }

    private byte ReadSqPackDetour(nint resourceManager, SeFileDescriptor* fileDescriptor, int priority, bool isSync)
    {
        if (fileDescriptor == null
            || fileDescriptor->ResourceHandle == null)
        {
            return _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
        }

        var normalizedPath = ObjectResourcePathUtility.NormalizeTrackedPath(fileDescriptor->ResourceHandle->FileName.ToString());
        if (!ObjectResourcePathUtility.IsLocalFilePath(normalizedPath))
        {
            return _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
        }

        if (ShouldYieldRootedReadToPenumbra())
        {
            return _readSqPackHook!.Original(resourceManager, fileDescriptor, priority, isSync);
        }

        if (_readFile == null)
        {
            return 0;
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(normalizedPath);
        Span<byte> pathBytes = pathByteCount <= 1024
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        Encoding.UTF8.GetBytes(normalizedPath.AsSpan(), pathBytes[..pathByteCount]);
        pathBytes[pathByteCount] = 0;

        fileDescriptor->FileMode = FileMode.LoadUnpackedResource;
        Span<char> descriptorScratch = stackalloc char[CreateFilePathScratchSize];
        descriptorScratch.Clear();
        var fileNamePointer = &fileDescriptor->Utf16FileName;
        fixed (char* scratchPointer = descriptorScratch)
        fixed (byte* pathPointer = pathBytes)
        {
            fileDescriptor->FileDescriptor = (byte*)scratchPointer + 1;
            ObjectResourceCreateFileHook.WritePtr(scratchPointer + CreateFilePathScratchOffset, pathPointer, pathByteCount);
            ObjectResourceCreateFileHook.WritePtr(fileNamePointer, pathPointer, pathByteCount);
            return _readFile(resourceManager, fileDescriptor, priority, isSync);
        }
    }

    private bool ShouldYieldRootedReadToPenumbra()
        // penumbra rooted file reads still work when mods are disabled, so check whether the plugin is loaded :gulp:
        => _penumbraPluginLoaded;

    private nint CheckFileStateDetour(nint service, ulong crc64)
    {
        if (_trackedLocalFileCrc.TryGetValue(crc64, out var kind))
        {
            return kind switch
            {
                CustomLocalFileKind.Model when CanLoadLocalModels() => CustomModelFileFlag,
                CustomLocalFileKind.Texture when CanLoadLocalTextures() => SetTextureLocalLoadPending(),
                _ => _checkFileStateHook!.Original(service, crc64),
            };
        }

        return _checkFileStateHook!.Original(service, crc64);
    }

    private byte LoadMdlFileExternDetour(ResourceHandle* handle, nint unknown0, bool unknown1, nint state)
    {
        if (state != CustomModelFileFlag)
        {
            return _loadMdlFileExternHook!.Original(handle, unknown0, unknown1, state);
        }

        return _loadMdlFileLocal != null
            ? _loadMdlFileLocal(handle, unknown0, unknown1)
            : (byte)0;
    }

    private byte TextureOnLoadDetour(TextureResourceHandle* handle, SeFileDescriptor* descriptor, byte unknown0)
    {
        var result = _textureOnLoadHook!.Original(handle, descriptor, unknown0);
        if (!_localTextureLoadPending.Value)
        {
            return result;
        }

        _localTextureLoadPending.Value = false;
        if (_loadTexFileLocal == null)
        {
            return 0;
        }

        result = _loadTexFileLocal(handle, _lodService.GetLod(handle), descriptor, unknown0 != 0);
        _updateTextureCategory?.Invoke(handle);
        return result;
    }

    private nint SetTextureLocalLoadPending()
    {
        _localTextureLoadPending.Value = true;
        return nint.Zero;
    }

    private bool CanLoadLocalModels()
        => _loadMdlFileExternHook != null && _loadMdlFileLocal != null;

    private bool CanLoadLocalTextures()
        => _textureOnLoadHook != null && _loadTexFileLocal != null;

    private bool CanLoadRootedLocalFiles()
        => _penumbraPluginLoaded || _readFile != null;

    private static CustomLocalFileKind ClassifyCustomLocalFile(string path)
    {
        if (ObjectResourcePathUtility.HasExtension(path, ".mdl"))
        {
            return CustomLocalFileKind.Model;
        }

        if (ObjectResourcePathUtility.HasExtension(path, ".tex"))
        {
            return CustomLocalFileKind.Texture;
        }

        if (ObjectResourcePathUtility.HasExtension(path, ".scd"))
        {
            return CustomLocalFileKind.Sound;
        }

        return CustomLocalFileKind.Unknown;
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
            _createFileHook.Disable();
            _createFileHook.Dispose();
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
            var span = new Span<char>((char*)_fileNameStorage.Value + 4, FileNameStorageSize - 4);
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
            fileName = (char*)_fileNameStorage.Value;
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
