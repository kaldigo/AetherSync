namespace LightlessSync.Services.Animation;

internal readonly record struct ExecutableBytePatch(
    string Name,
    nint Address,
    byte OriginalValue,
    byte ReplacementValue);

internal sealed class ExecutableBytePatchTransaction(
    IReadOnlyList<ExecutableBytePatch> patches,
    Func<nint, byte> readByte,
    Action<nint, byte> writeByte)
{
    public bool IsInstalled { get; private set; }
    public bool RequiresRestoration { get; private set; }

    public void Install()
    {
        if (IsInstalled)
            throw new InvalidOperationException("The executable byte patches are already installed");
        if (RequiresRestoration)
            throw new InvalidOperationException("The executable byte patches still require restoration");

        foreach (var patch in patches)
        {
            var current = readByte(patch.Address);
            if (current != patch.OriginalValue)
                throw UnexpectedByte(patch, patch.OriginalValue, current);
        }

        RequiresRestoration = true;
        try
        {
            foreach (var patch in patches)
            {
                var current = readByte(patch.Address);
                if (current != patch.OriginalValue)
                    throw UnexpectedByte(patch, patch.OriginalValue, current);

                writeByte(patch.Address, patch.ReplacementValue);
                current = readByte(patch.Address);
                if (current != patch.ReplacementValue)
                    throw UnexpectedByte(patch, patch.ReplacementValue, current);
            }

            IsInstalled = true;
        }
        catch (Exception installException)
        {
            try
            {
                _ = RestoreOwnedBytes();
                RequiresRestoration = false;
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Executable byte patch installation and rollback both failed",
                    installException,
                    rollbackException);
            }

            throw;
        }
    }

    public int Uninstall()
    {
        if (!RequiresRestoration)
            return 0;

        var conflicts = RestoreOwnedBytes();
        IsInstalled = false;
        RequiresRestoration = false;
        return conflicts;
    }

    private int RestoreOwnedBytes()
    {
        var conflicts = 0;
        foreach (var patch in patches)
        {
            var current = readByte(patch.Address);
            if (current == patch.OriginalValue)
                continue;

            if (current != patch.ReplacementValue)
            {
                conflicts++;
                continue;
            }

            writeByte(patch.Address, patch.OriginalValue);
            current = readByte(patch.Address);
            if (current != patch.OriginalValue)
                throw UnexpectedByte(patch, patch.OriginalValue, current);
        }

        return conflicts;
    }

    private static InvalidOperationException UnexpectedByte(
        ExecutableBytePatch patch,
        byte expected,
        byte actual)
        => new($"{patch.Name} at 0x{patch.Address:X} contained 0x{actual:X2}; expected 0x{expected:X2}");
}
