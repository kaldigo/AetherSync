namespace LightlessSync.Services.Animation;

internal sealed class PreparedPapHavok
{
    private readonly byte[] _bytes;
    private readonly bool _repaired;
    private readonly int _maximumBindingIndex;

    private PreparedPapHavok(byte[] bytes, bool repaired, int maximumBindingIndex)
    {
        _bytes = bytes;
        _repaired = repaired;
        _maximumBindingIndex = maximumBindingIndex;
    }

    internal ReadOnlySpan<byte> Bytes => _bytes;
    internal bool RequiresRepair => _repaired;

    internal async Task<PapHavokRebuildResult> CompleteRebuildAsync(PapHavokRebuildResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success)
            return result;

        if (!result.Changed)
            return _repaired
                ? new(true, true, (byte[])_bytes.Clone(), "Repaired PAP Havok payload; no skeleton rebuild was needed")
                : result;

        if (result.HavokBytes == null)
            return new(false, false, null, "PAP rebuild produced no Havok payload");

        (PreparedPapHavok? output, AnimationRejection? rejection) = await CreateAsync(
            result.HavokBytes, cancellationToken, _maximumBindingIndex).ConfigureAwait(false);

        return output == null
            ? new(false, false, null, $"Rebuilt PAP failed validation: {rejection!.Reason}")
            : result with { HavokBytes = output._bytes };
    }

    internal static Task<(PreparedPapHavok? Payload, AnimationRejection? Rejection)> CreateAsync(
        ReadOnlyMemory<byte> source, CancellationToken cancellationToken, int maximumBindingIndex = -1)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<(PreparedPapHavok?, AnimationRejection?)>(cancellationToken);

        if (source.Length > AnimationGuardPolicy.MaximumPapBytes)
            return Task.FromResult<(PreparedPapHavok?, AnimationRejection?)>((null,
                new(AnimationRejectionKind.LimitExceeded, "Havok payload exceeds the validation byte budget")));

        return CreateOwnedAsync(source.ToArray(), cancellationToken, maximumBindingIndex);
    }

    internal static Task<(PreparedPapHavok? Payload, AnimationRejection? Rejection)> CreateOwnedAsync(
        byte[] owned, CancellationToken cancellationToken, int maximumBindingIndex = -1)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<(PreparedPapHavok?, AnimationRejection?)>(cancellationToken);

        if (owned.Length > AnimationGuardPolicy.MaximumPapBytes)
            return Task.FromResult<(PreparedPapHavok?, AnimationRejection?)>((null,
                new(AnimationRejectionKind.LimitExceeded, "Havok payload exceeds the validation byte budget")));

        return Task.Run<(PreparedPapHavok?, AnimationRejection?)>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            AnimationRejection? rejection = HavokTagfilePreflight.Prepare(owned, out byte[]? repaired, maximumBindingIndex);
            cancellationToken.ThrowIfCancellationRequested();
            return rejection == null ? (new(repaired ?? owned, repaired != null, maximumBindingIndex), null) : (null, rejection);
        }, cancellationToken);
    }
}
