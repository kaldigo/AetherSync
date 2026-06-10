using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using LightlessSync.Objects.Utils;
using Penumbra.String.Classes;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Objects.Resources;

internal sealed unsafe class ObjectResourceCreateFileHook : IDisposable
{
    private const int PointerPayloadSize = 28;
    private const int FileNameStorageSize = Utf8GamePath.MaxGamePathLength;
    private const char PointerPayloadPrefix = (char)((byte)'L' | (('?' & 0x00FF) << 8));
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

    public static void WritePointerPayload(char* buffer, byte* address, int length)
    {
        buffer[0] = PointerPayloadPrefix;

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
        if (buffer == null || buffer[0] != PointerPayloadPrefix)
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
