namespace LightlessSync.Services.Animation;

internal sealed class PreparedPapHavok : IDisposable
{
    private readonly PapHavokBuffer _buffer;
    private readonly bool _repaired;
    private readonly int _maximumBindingIndex;

    private PreparedPapHavok(PapHavokBuffer buffer, bool repaired, int maximumBindingIndex)
    {
        _buffer = buffer;
        _repaired = repaired;
        _maximumBindingIndex = maximumBindingIndex;
    }

    internal ReadOnlySpan<byte> Bytes => _buffer.Memory.Span;
    internal int Capacity => _buffer.Capacity;
    internal bool RequiresRepair => _repaired;

    internal PreparedPapHavok Retain()
        => new(_buffer.Retain(), _repaired, _maximumBindingIndex);

    public void Dispose()
        => _buffer.Dispose();

    internal async Task<PapHavokRebuildResult> CompleteRebuildAsync(PapHavokRebuildResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success)
            return result;

        if (!result.Changed)
            return _repaired
                ? new(true, true, Bytes.ToArray(), "Repaired PAP Havok payload; no skeleton rebuild was needed")
                : result;

        if (result.HavokBytes == null)
            return new(false, false, null, "PAP rebuild produced no Havok payload");

        (PreparedPapHavok? output, AnimationRejection? rejection) = await CreateOwnedAsync(
            result.HavokBytes.ToArray(), cancellationToken, _maximumBindingIndex).ConfigureAwait(false);

        using (output)
        {
            return output == null
                ? new(false, false, null, $"Rebuilt PAP failed validation: {rejection!.Reason}")
                : result with { HavokBytes = output._buffer.Array };
        }
    }

    internal static Task<(PreparedPapHavok? Payload, AnimationRejection? Rejection)> CreateAsync(
        ReadOnlyMemory<byte> source, CancellationToken cancellationToken, int maximumBindingIndex = -1)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<(PreparedPapHavok?, AnimationRejection?)>(cancellationToken);

        if (source.Length > AnimationGuardPolicy.MaximumPapBytes)
            return Task.FromResult<(PreparedPapHavok?, AnimationRejection?)>((null,
                new(AnimationRejectionKind.LimitExceeded, "Havok payload exceeds the validation byte budget")));

        PapHavokBuffer owned = PapHavokBuffer.Rent(source.Length);
        source.CopyTo(owned.Memory);
        return CreateOwnedAsync(owned, cancellationToken, maximumBindingIndex);
    }

    internal static Task<(PreparedPapHavok? Payload, AnimationRejection? Rejection)> CreateOwnedAsync(
        byte[] owned, CancellationToken cancellationToken, int maximumBindingIndex = -1)
        => CreateOwnedAsync(PapHavokBuffer.Own(owned), cancellationToken, maximumBindingIndex);

    internal static Task<(PreparedPapHavok? Payload, AnimationRejection? Rejection)> CreateOwnedAsync(
        PapHavokBuffer owned, CancellationToken cancellationToken, int maximumBindingIndex = -1)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            owned.Dispose();
            return Task.FromCanceled<(PreparedPapHavok?, AnimationRejection?)>(cancellationToken);
        }

        if (owned.Memory.Length > AnimationGuardPolicy.MaximumPapBytes)
        {
            owned.Dispose();
            return Task.FromResult<(PreparedPapHavok?, AnimationRejection?)>((null,
                new(AnimationRejectionKind.LimitExceeded, "Havok payload exceeds the validation byte budget")));
        }

        return Task.Run<(PreparedPapHavok?, AnimationRejection?)>(() =>
        {
            using (owned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AnimationRejection? rejection = HavokTagfilePreflight.Prepare(owned.Memory, out byte[]? repaired, maximumBindingIndex);
                cancellationToken.ThrowIfCancellationRequested();
                return rejection == null
                    ? (new(repaired is null ? owned.Retain() : PapHavokBuffer.Own(repaired), repaired != null, maximumBindingIndex), null)
                    : (null, rejection);
            }
        });
    }
}
