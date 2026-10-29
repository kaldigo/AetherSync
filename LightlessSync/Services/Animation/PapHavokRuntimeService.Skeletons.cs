using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Animation;

internal sealed partial class PapHavokRuntimeService
{
    // A null local path identifies a resource in the game archive.
    private sealed record SkeletonDefinitionSource(string Identity, string GamePath, string? LocalPath, string HashTag);

    private sealed class SkeletonDefinitionLoad(SkeletonDefinitionSource source)
    {
        public SkeletonDefinitionSource Source { get; } = source;
        public SkeletonDefinition? Definition;
        public byte[]? Bytes;
        public string FailureReason = string.Empty;
    }

    internal sealed class PreparedSkeletonReferencePose(SkeletonDefinition definition, AnimationSkeletonSourceFile? source)
    {
        public SkeletonDefinition Definition { get; } = definition;
        public AnimationSkeletonSourceFile? Source { get; } = source;
        public byte[]? Bytes;
        public string FailureReason = string.Empty;
    }

    /// <summary> Prepares only the missing reference poses needed by predictive or quantized track stripping. </summary>
    internal async Task<PreparedSkeletonReferencePose[]> ReadRequiredReferencePosesAsync(
        PapMetadata metadata, TargetSkeletonDefinitionSet targets,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingFiles, CancellationToken token)
    {
        List<PreparedSkeletonReferencePose>? missing = null;
        HashSet<string>? identities = null;
        foreach (var binding in metadata.Bindings)
        {
            token.ThrowIfCancellationRequested();
            if (binding.AnimationType is not ("PredictiveCompressedAnimation" or "QuantizedCompressedAnimation")
                || !TrySelectTargetSkeleton(binding, targets, out var target, out _)
                || (binding.MaxTransformBoneIndex < target.BoneCount && !binding.HasNegativeTransformBoneIndices)
                || !binding.TransformBoneIndices.Any(index => index < target.BoneCount)
                || TryGetCachedReferencePoses(target.Identity, out _))
                continue;

            identities ??= new(StringComparer.OrdinalIgnoreCase);
            if (!identities.Add(target.Identity))
                continue;
            if (!TryResolveSkeletonReferenceSource(target, incomingFiles, out var source))
            {
                (missing ??= []).Add(new(target, null)
                {
                    FailureReason = $"Reference pose source for skeleton '{target.Identity}' was not available",
                });
                continue;
            }
            (missing ??= []).Add(new(target, source));
        }

        if (missing is null)
            return [];

        try
        {
            await Task.Run(() =>
            {
                foreach (var load in missing)
                {
                    token.ThrowIfCancellationRequested();
                    if (!string.IsNullOrEmpty(load.FailureReason) || load.Source is not { } source
                        || TryGetCachedReferencePoses(load.Definition.Identity, out _))
                        continue;
                    _ = AnimationSkeletonUtility.IsVanillaSkeletonIdentity(load.Definition.Identity)
                        ? TryReadHavokBytesFromGameSklb(source.GamePath, out load.Bytes, out load.FailureReason)
                        : TryReadHavokBytesFromSklb(source.ResolvedPath, out load.Bytes, out load.FailureReason);
                }
                token.ThrowIfCancellationRequested();
            }, token).ConfigureAwait(false);
        }
        catch
        {
            foreach (var load in missing)
                load.Bytes = null;
            throw;
        }
        return [.. missing];
    }

    private async Task<SkeletonDefinitionLoad[]> LoadSkeletonDefinitionsAsync(
        SkeletonDefinitionSource[] sources, CancellationToken token)
    {
        var loads = new SkeletonDefinitionLoad[sources.Length];
        bool missing = false;
        for (int i = 0; i < sources.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var load = loads[i] = new(sources[i]);
            if (TryGetCachedSkeletonDefinition(load.Source.Identity, out var definition))
                load.Definition = definition;
            else
                missing = true;
        }

        if (!missing)
            return loads;

        int next = 0;
        try
        {
            while (next < loads.Length)
            {
                int first = next;
                await Task.Run(() =>
                {
                    long preparedBytes = 0;
                    while (next < loads.Length)
                    {
                        token.ThrowIfCancellationRequested();
                        var load = loads[next++];
                        if (load.Definition != null)
                            continue;
                        if (TryGetCachedSkeletonDefinition(load.Source.Identity, out var definition))
                        {
                            load.Definition = definition;
                            continue;
                        }

                        _ = load.Source.LocalPath is { } path
                            ? TryReadHavokBytesFromSklb(path, out load.Bytes, out load.FailureReason)
                            : TryReadHavokBytesFromGameSklb(load.Source.GamePath, out load.Bytes, out load.FailureReason);
                        preparedBytes += load.Bytes?.LongLength ?? 0;
                        // Finish this batch before reading another bounded payload.
                        if (preparedBytes >= MaxHavokPayloadBytes)
                            break;
                    }
                    token.ThrowIfCancellationRequested();
                }, token).ConfigureAwait(false);

                int end = next;
                bool needsParse = false;
                for (int i = first; i < end; ++i)
                    needsParse |= loads[i].Bytes is { Length: > 8 };
                if (needsParse)
                {
                    await RunOnHavokWorkerAsync(() =>
                    {
                        for (int i = first; i < end; ++i)
                        {
                            token.ThrowIfCancellationRequested();
                            var load = loads[i];
                            if (load.Bytes is not { Length: > 8 })
                                continue;

                            _ = TryGetOrParseSkeletonDefinition(load.Source, load.Bytes,
                                out load.Definition, out load.FailureReason);
                            load.Bytes = null;
                        }
                        return true;
                    }, token, "load target skeleton definitions", "penumbra.havok.sklb_parse").ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
            }
            return loads;
        }
        finally
        {
            foreach (var load in loads)
                load.Bytes = null;
        }
    }

    internal async Task<(TargetSkeletonDefinitionSet? Definitions, string FailureReason)> GetTargetSkeletonDefinitionsAsync(
        int papCount, IReadOnlyCollection<AnimationSkeletonSourceFile> incomingFiles,
        IReadOnlyCollection<string> vanillaPaths, string signature, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _havokWorkerDisposed) != 0, this);
        if (papCount == 0)
            return (null, string.Empty);
        if (TryGetAccessCachedValue(_targetSkeletonDefinitionCache, signature, out var cached))
            return (cached, string.Empty);

        string incomingSignature = AnimationCacheUtility.BuildIncomingSkeletonSourceSignature(incomingFiles);
        bool cacheable = true;
        if (!TryGetAccessCachedValue(_incomingSkeletonDefinitionCache, incomingSignature, out var incoming))
        {
            var sources = new List<SkeletonDefinitionSource>();
            HashSet<string> gamePaths = new(StringComparer.OrdinalIgnoreCase);
            foreach (var source in incomingFiles)
            {
                if (string.IsNullOrWhiteSpace(source.GamePath) || string.IsNullOrWhiteSpace(source.ResolvedPath)
                    || !gamePaths.Add(source.GamePath))
                    continue;
                if (!AnimationSkeletonUtility.TryBuildIncomingSkeletonIdentity(source, out string identity))
                {
                    cacheable = false;
                    continue;
                }
                sources.Add(new(identity, source.GamePath, source.ResolvedPath, source.Hash!));
            }

            SkeletonDefinitionLoad[] loads = await LoadSkeletonDefinitionsAsync([.. sources], token).ConfigureAwait(false);
            Dictionary<string, SkeletonDefinition> definitions = new(StringComparer.OrdinalIgnoreCase);
            foreach (var load in loads)
            {
                if (load.Definition is { } definition)
                    definitions[definition.NormalizedName] = definition;
                else
                    cacheable = false;
            }
            incoming = definitions;
            if (cacheable)
                StoreAccessCachedValue(_incomingSkeletonDefinitionCache, incomingSignature, incoming, MaxIncomingSkeletonDefinitionCacheEntries);
        }

        token.ThrowIfCancellationRequested();
        if (TryBuildIncomingTargetSkeletonDefinitionSet(signature, incomingFiles, incoming,
                out var targets, out string failure))
        {
            if (cacheable)
                StoreAccessCachedValue(_targetSkeletonDefinitionCache, signature, targets, MaxTargetSkeletonDefinitionCacheEntries);
            return (targets, string.Empty);
        }

        if (!string.IsNullOrEmpty(failure))
        {
            _logger.LogDebug("Incoming target skeleton selection failed for {signature}: {reason} (incoming={incomingCount}, fallback={fallbackCount})",
                signature, failure, incomingFiles.Count, vanillaPaths.Count);
            return (null, failure);
        }

        var vanillaSources = vanillaPaths.Select(NormalizeGamePath)
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .Select(static path => new SkeletonDefinitionSource(AnimationSkeletonUtility.BuildVanillaSkeletonIdentity(path), path, null, path))
            .ToArray();
        SkeletonDefinitionLoad[] vanilla = await LoadSkeletonDefinitionsAsync(vanillaSources, token).ConfigureAwait(false);
        if (TryBuildVanillaTargetSkeletonDefinitionSet(signature, vanilla, out targets, out string vanillaFailure))
        {
            if (cacheable)
                StoreAccessCachedValue(_targetSkeletonDefinitionCache, signature, targets, MaxTargetSkeletonDefinitionCacheEntries);
            return (targets, string.Empty);
        }

        _logger.LogDebug("Vanilla target skeleton selection failed for {signature}: {reason} (incoming={incomingCount}, fallback={fallbackCount})",
            signature, vanillaFailure, incomingFiles.Count, vanillaPaths.Count);
        return (null, string.IsNullOrWhiteSpace(vanillaFailure) ? failure : vanillaFailure);
    }
}
