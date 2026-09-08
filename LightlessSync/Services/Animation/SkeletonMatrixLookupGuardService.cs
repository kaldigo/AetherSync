using Dalamud.Plugin.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed class SkeletonMatrixLookupGuardService(
    ILogger<SkeletonMatrixLookupGuardService> logger,
    ISigScanner sigScanner,
    IFramework framework) : IHostedService, IDisposable
{
    private const string CommonLookupSignature = "76 ?? 8B C3 48 C1 E0 06";
    private const string PartialLookupSignature = "76 ?? 48 8B C7 48 C1 E0 06";

    private static readonly LookupPatchDefinition[] PatchDefinitions =
    [
        new("common skeleton lookup", CommonLookupSignature, -8, 0, 17, 21),
        new("partial skeleton lookup", PartialLookupSignature, -8, 0, 18, 22),
    ];

    private readonly Lock _lifecycleLock = new();
    private ExecutableBytePatchTransaction? _transaction;
    private bool _disposed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var patches = ResolvePatches(cancellationToken);
            var transaction = new ExecutableBytePatchTransaction(
                patches,
                NativeExecutableCodeMemory.ReadByte,
                NativeExecutableCodeMemory.WriteByte);

            await RunOnFrameworkThread(() => Install(transaction)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool restorationRequired;
            lock (_lifecycleLock)
                restorationRequired = _transaction?.RequiresRestoration == true;

            if (restorationRequired)
            {
                logger.LogError(ex,
                    "Skeleton matrix lookup safety check failed and still requires native-byte restoration");
                throw;
            }

            logger.LogWarning(ex, "Skeleton matrix lookup safety check could not be enabled");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => FrameworkThreadUtility.RunDuringShutdownAsync(framework, Uninstall);

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        try
        {
            FrameworkThreadUtility.RunDuringShutdown(framework, Uninstall);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not remove the skeleton matrix lookup safety check during disposal");
        }
    }

    internal static ExecutableBytePatch ResolvePatch(
        nint match,
        LookupPatchDefinition definition,
        Func<nint, byte> readByte)
    {
        ValidateBranchTarget(match, definition.Name, "missing handle", definition.MissingHandleBranchOffset,
            0x74, definition.IdentityBlockOffset, readByte);
        ValidateInstruction(match, definition.Name, "null result", definition.NullBlockOffset,
            readByte, 0x33, 0xC0);
        ValidateInstruction(match, definition.Name, "identity result", definition.IdentityBlockOffset,
            readByte, 0x48, 0x8D, 0x05);
        ValidateBranchTarget(match, definition.Name, "out of range", definition.RangeBranchOffset,
            0x76, definition.NullBlockOffset, readByte);

        var displacementAddress = match + definition.RangeBranchOffset + 1;
        var replacementDisplacement = checked(definition.IdentityBlockOffset - definition.RangeBranchOffset - 2);
        if (replacementDisplacement is < sbyte.MinValue or > sbyte.MaxValue)
            throw new InvalidOperationException($"{definition.Name} identity branch target is out of range");

        return new ExecutableBytePatch(
            definition.Name,
            displacementAddress,
            readByte(displacementAddress),
            unchecked((byte)(sbyte)replacementDisplacement));
    }

    private IReadOnlyList<ExecutableBytePatch> ResolvePatches(CancellationToken cancellationToken)
    {
        var patches = new List<ExecutableBytePatch>(PatchDefinitions.Length);
        foreach (var definition in PatchDefinitions)
        {
            var matches = sigScanner.ScanAllText(definition.Signature, cancellationToken).ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidOperationException(
                    $"{definition.Name} signature returned {matches.Length} matches; expected exactly one");
            }

            patches.Add(ResolvePatch(matches[0], definition, NativeExecutableCodeMemory.ReadByte));
        }

        return patches;
    }

    private void Install(ExecutableBytePatchTransaction transaction)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _transaction = transaction;
            try
            {
                transaction.Install();
            }
            catch
            {
                if (!transaction.RequiresRestoration)
                    _transaction = null;
                throw;
            }
        }

        logger.LogInformation("Enabled skeleton inverse matrix fallback for {count} native lookup sites",
            PatchDefinitions.Length);
    }

    private void Uninstall()
    {
        int conflicts;
        lock (_lifecycleLock)
        {
            if (_transaction is null)
                return;

            conflicts = _transaction.Uninstall();
            _transaction = null;
        }

        if (conflicts == 0)
        {
            logger.LogInformation("Removed skeleton inverse matrix fallback");
        }
        else
        {
            logger.LogWarning(
                "Removed skeleton inverse matrix fallback with {count} externally changed bytes left untouched",
                conflicts);
        }
    }

    private Task RunOnFrameworkThread(Action action)
    {
        if (framework.IsInFrameworkUpdateThread)
        {
            action();
            return Task.CompletedTask;
        }

        return framework.RunOnFrameworkThread(action);
    }

    private static void ValidateBranchTarget(
        nint match,
        string name,
        string branchName,
        int branchOffset,
        byte opcode,
        int targetOffset,
        Func<nint, byte> readByte)
    {
        var branchAddress = match + branchOffset;
        var actualOpcode = readByte(branchAddress);
        if (actualOpcode != opcode)
        {
            throw new InvalidOperationException(
                $"{name} {branchName} branch contained opcode 0x{actualOpcode:X2}; expected 0x{opcode:X2}");
        }

        var displacement = unchecked((sbyte)readByte(branchAddress + 1));
        var actualTarget = branchOffset + 2 + displacement;
        if (actualTarget != targetOffset)
        {
            throw new InvalidOperationException(
                $"{name} {branchName} branch targeted +0x{actualTarget:X}; expected +0x{targetOffset:X}");
        }
    }

    private static void ValidateInstruction(
        nint match,
        string name,
        string instructionName,
        int offset,
        Func<nint, byte> readByte,
        params byte[] expected)
    {
        for (var index = 0; index < expected.Length; index++)
        {
            var actual = readByte(match + offset + index);
            if (actual != expected[index])
            {
                throw new InvalidOperationException(
                    $"{name} {instructionName} instruction differed at byte {index}: "
                    + $"found 0x{actual:X2}, expected 0x{expected[index]:X2}");
            }
        }
    }

    internal readonly record struct LookupPatchDefinition(
        string Name,
        string Signature,
        int MissingHandleBranchOffset,
        int RangeBranchOffset,
        int NullBlockOffset,
        int IdentityBlockOffset);
}

internal static partial class NativeExecutableCodeMemory
{
    private const uint PageExecuteReadWrite = 0x40;
    private const int PermissionRestoreAttempts = 3;
    private static readonly nint CurrentProcessPseudoHandle = new(-1);

    public static byte ReadByte(nint address)
        => Marshal.ReadByte(address);

    public static void WriteByte(nint address, byte value)
    {
        if (VirtualProtect(address, 1, PageExecuteReadWrite, out var originalProtection) == 0)
            throw Win32Failure("change executable memory protection");

        Exception? writeFailure = null;
        try
        {
            Marshal.WriteByte(address, value);
            if (FlushInstructionCache(CurrentProcessPseudoHandle, address, 1) == 0)
                throw Win32Failure("flush the instruction cache");
        }
        catch (Exception ex)
        {
            writeFailure = ex;
        }

        Exception? restoreFailure = null;
        for (var attempt = 0; attempt < PermissionRestoreAttempts; attempt++)
        {
            if (VirtualProtect(address, 1, originalProtection, out _) != 0)
            {
                restoreFailure = null;
                break;
            }

            restoreFailure = Win32Failure("restore executable memory protection");
        }

        if (writeFailure is not null && restoreFailure is not null)
            throw new AggregateException(writeFailure, restoreFailure);
        if (restoreFailure is not null)
            throw restoreFailure;
        if (writeFailure is not null)
            ExceptionDispatchInfo.Capture(writeFailure).Throw();
    }

    private static Win32Exception Win32Failure(string operation)
        => new(Marshal.GetLastWin32Error(), $"Could not {operation}");

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int VirtualProtect(
        nint address,
        nuint size,
        uint newProtection,
        out uint oldProtection);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int FlushInstructionCache(
        nint process,
        nint address,
        nuint size);
}
