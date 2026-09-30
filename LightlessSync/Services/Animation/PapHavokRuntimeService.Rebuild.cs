using Dalamud.Plugin.Services;
using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Container.String;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using FFXIVClientStructs.Havok.Common.Base.Object;
using FFXIVClientStructs.Havok.Common.Base.System.IO.IStream;
using FFXIVClientStructs.Havok.Common.Base.System.IO.OStream;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Havok.Common.Serialize.Resource;
using FFXIVClientStructs.Havok.Common.Serialize.Util;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.Animation;

internal sealed partial class PapHavokRuntimeService
{
    // created using https://github.com/0ceal0t/Dalamud-VFXEditor > full credit to 0ceal0t for VFXEeditor
    private const string HavokInterleavedVtblSig = "48 89 07 48 8B CD 48 89 77 38";
    private const string HavokSplineCtorSig = "48 89 5C 24 ?? 57 48 83 EC 40 48 8B DA 48 8B F9 E8 ?? ?? ?? ?? 48 8D 05 ?? ?? ?? ??";
    private const string HavokInterleavedConversionCtorSig = "48 89 5C 24 ?? 48 89 6C 24 ?? 56 57 41 55 41 56 41 57 48 83 EC ?? 0F 29 74 24";
    private const string PapAlreadyFitsIncomingTargetStateReason = "PAP already fit incoming target skeleton state";
    private const uint HavokPackfileMagic0 = 0x57E0E057;
    private const uint HavokPackfileMagic1 = 0x10C0C010;
    private const uint HavokTagfileMagic0 = 0xCAB00D1E;
    private const uint HavokTagfileMagic1 = 0xD011FACE;
    private const int HavokBinaryHeaderSize = 64;
    private const int MaxHavokPayloadBytes = 64 * 1024 * 1024;

    /// <summary>
    /// RebuildScope centralizes lifecycle management of different resources (output paths, allocated memory, etc.).
    /// Used to avoid having to carefully dispose things in the right order in multiple places.
    /// </summary>
    private sealed unsafe class RebuildScope : IDisposable
    {
        private bool _disposed;
        private hkResource* _resource;

        public PapRebuildAllocations Allocations { get; } = new();
        private PapAnimationReplacement? _replacements;
        public PapAnimationReplacement Replacements => _replacements ??= new(AnimationContainer);
        public string TempOutputPath { get; set; } = string.Empty;

        /// <summary>
        /// The root container from the loaded HKX resource. Only valid after TryLoadPapResource.
        /// </summary>
        public hkRootLevelContainer* RootContainer { get; private set; }

        /// <summary>
        /// The animation container from the loaded HKX resource. Only valid after TryLoadPapResource.
        /// </summary>
        public hkaAnimationContainer* AnimationContainer { get; private set; }
        public HashSet<nint> SharedInterleavedAnimations { get; private set; } = [];
        public PapAnnotationRepair AnnotationRepair { get; } = new();

        public void ApplyReplacements() => _replacements?.Apply(Allocations);

        /// <summary>
        /// Loads an HKX resource from PAP bytes, extracts the animation container, and tracks
        /// the resource for cleanup. Combines TryLoadHavokResourceFromBytes +
        /// TryGetHavokAnimationContainer into one call.
        /// </summary>
        public bool TryLoadPapResource(PreparedPapHavok papHavokBytes, out string failureReason)
        {
            if (!TryLoadPapHavokResourceFromBytes(papHavokBytes, out _resource, out failureReason))
                return false;

            if (!TryGetHavokAnimationContainer(_resource, out var rootContainer, out var animContainer, out failureReason))
                return false;

            RootContainer = rootContainer;
            AnimationContainer = animContainer;
            SharedInterleavedAnimations = FindSharedInterleavedAnimations(animContainer);
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            AnnotationRepair.Dispose();
            _replacements?.Dispose();
            if (_resource != null)
                ((hkReferencedObject*)_resource)->RemoveReference();
            Allocations.Dispose();

            DeleteTempFile(TempOutputPath);
        }
    }

    private sealed class AccessCacheEntry<TValue>
    {
        public AccessCacheEntry(TValue value)
        {
            Value = value;
            LastAccessUtc = DateTime.UtcNow;
        }

        public TValue Value { get; }
        public DateTime LastAccessUtc { get; set; }
    }

    private enum CompressedSalvageOutputKind
    {
        Interleaved,
        Spline,
    }

    private sealed record TargetSkeletonSelectionCacheEntry(
        bool Success,
        SkeletonDefinition? TargetDefinition,
        string FailureReason);

    private delegate bool TryReadSkeletonHavokBytesDelegate(out byte[]? havokBytes, out string failureReason);

    private sealed class TargetTrackStripPlan : IDisposable
    {
        private int[]? _keptTrackIndices;
        private short[]? _keptBoneIndices;

        public TargetTrackStripPlan(int[] keptTrackIndices, short[] keptBoneIndices, int keptCount, int removedTrackCount)
        {
            _keptTrackIndices = keptTrackIndices;
            _keptBoneIndices = keptBoneIndices;
            KeptCount = keptCount;
            RemovedTrackCount = removedTrackCount;
        }

        public int KeptCount { get; }
        public int RemovedTrackCount { get; }

        public ReadOnlySpan<int> KeptTrackIndices
            => _keptTrackIndices is null ? ReadOnlySpan<int>.Empty : _keptTrackIndices.AsSpan(0, KeptCount);

        public ReadOnlySpan<short> KeptBoneIndices
            => _keptBoneIndices is null ? ReadOnlySpan<short>.Empty : _keptBoneIndices.AsSpan(0, KeptCount);

        public void Dispose()
        {
            if (_keptTrackIndices != null)
            {
                ArrayPool<int>.Shared.Return(_keptTrackIndices);
                _keptTrackIndices = null;
            }

            if (_keptBoneIndices != null)
            {
                ArrayPool<short>.Shared.Return(_keptBoneIndices);
                _keptBoneIndices = null;
            }
        }
    }

    private readonly Dictionary<string, AccessCacheEntry<IReadOnlyDictionary<string, SkeletonDefinition>>> _incomingSkeletonDefinitionCache = new(StringComparer.Ordinal);
    private const int MaxIncomingSkeletonDefinitionCacheEntries = 128;
    private readonly Dictionary<string, AccessCacheEntry<TargetSkeletonDefinitionSet>> _targetSkeletonDefinitionCache = new(StringComparer.Ordinal);
    private const int MaxTargetSkeletonDefinitionCacheEntries = 128;
    private readonly Dictionary<string, AccessCacheEntry<hkQsTransformf[]>> _skeletonReferencePoseCache = new(StringComparer.Ordinal);
    private const int MaxSkeletonReferencePoseCacheEntries = 128;

    private unsafe delegate HkaSplineCompressedAnimation* HavokSplineCtorDelegate(
        HkaSplineCompressedAnimation* spline,
        HkaInterleavedUncompressedAnimation* interleaved);

    // hkaInterleavedUncompressedAnimation(const hkaAnimation& source) decompresses animations
    // to interleaved format by calling sampleTracks per frame.
    private unsafe delegate HkaInterleavedUncompressedAnimation* HavokInterleavedConversionCtorDelegate(
        HkaInterleavedUncompressedAnimation* destination,
        hkaAnimation* sourceAnimation);

    // Scalar deleting destructor from vtable[0]. flags=0 frees internal Havok-allocated
    // arrays (Transforms, Floats) without freeing the struct itself.
    private unsafe delegate void* HavokInterleavedDtorDelegate(
        HkaInterleavedUncompressedAnimation* animation,
        ulong flags);

    [StructLayout(LayoutKind.Sequential)]
    internal struct HkaInterleavedUncompressedAnimation
    {
        public hkaAnimation Animation;
        public hkArray<hkQsTransformf> Transforms;
        public hkArray<float> Floats;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HkaSplineCompressedAnimation
    {
        public hkaAnimation Animation;
        public int NumFrames;
        public int NumBlocks;
        public int MaxFramesPerBlock;
        public int MaskAndQuantizationSize;
        public float BlockDuration;
        public float BlockInverseDuration;
        public float FrameDuration;
        public uint Padding1;
        public hkArray<uint> BlockOffsets;
        public hkArray<uint> FloatBlockOffsets;
        public hkArray<uint> TransformOffsets;
        public hkArray<uint> FloatOffsets;
        public hkArray<byte> Data;
        public int Endian;
        public uint Padding2;
    }

    // m_skeleton is null after HKX deserialization.
    // We set it to a dummy skeleton before calling the conversion ctor.
    [StructLayout(LayoutKind.Explicit, Size = 0xC0)]
    internal unsafe struct HkaPredictiveCompressedAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x48)] public hkArray<ushort> IntData;
        [FieldOffset(0x78)] public int RotationIndicesOffset;
        [FieldOffset(0x9C)] public int NumBones;
        [FieldOffset(0xA0)] public int NumFloatSlots;
        [FieldOffset(0xA4)] public int NumFrames;
        [FieldOffset(0xB0)] public hkaSkeleton* Skeleton;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x58)]
    internal unsafe struct HkaQuantizedCompressedAnimation
    {
        [FieldOffset(0x00)] public hkaAnimation Animation;
        [FieldOffset(0x38)] public hkArray<byte> Data;
        [FieldOffset(0x50)] public hkaSkeleton* Skeleton;
    }

    private IntPtr ResolveHavokInterleavedAnimationVtbl(ISigScanner sigScanner)
    {
        try
        {
            var interleavedVtbl = sigScanner.ScanText(HavokInterleavedVtblSig) - 4;
            var interleavedVtblOffset = Marshal.ReadInt32(interleavedVtbl);
            return interleavedVtbl + 4 + interleavedVtblOffset;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok interleaved animation vtable");
            return IntPtr.Zero;
        }
    }

    private HavokSplineCtorDelegate? ResolveHavokSplineCtor(ISigScanner sigScanner)
    {
        try
        {
            var splineCtorAddress = sigScanner.ScanText(HavokSplineCtorSig);
            return Marshal.GetDelegateForFunctionPointer<HavokSplineCtorDelegate>(splineCtorAddress);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok spline animation constructor");
            return null;
        }
    }

    private HavokInterleavedConversionCtorDelegate? ResolveHavokInterleavedConversionCtor(ISigScanner sigScanner)
    {
        try
        {
            var ctorAddress = sigScanner.ScanText(HavokInterleavedConversionCtorSig);
            return Marshal.GetDelegateForFunctionPointer<HavokInterleavedConversionCtorDelegate>(ctorAddress);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok interleaved animation conversion constructor");
            return null;
        }
    }

    private HavokInterleavedDtorDelegate? ResolveHavokInterleavedDtor()
    {
        if (_havokInterleavedAnimationVtbl == IntPtr.Zero)
            return null;

        try
        {
            // vtable[0] is the scalar deleting destructor
            var dtorAddress = Marshal.ReadIntPtr(_havokInterleavedAnimationVtbl);
            return Marshal.GetDelegateForFunctionPointer<HavokInterleavedDtorDelegate>(dtorAddress);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Havok interleaved animation destructor from vtable");
            return null;
        }
    }

    public static bool TryReadHavokBytesFromSklb(string sklbPath, out byte[]? havokBytes, out string failureReason)
    {
        havokBytes = null;
        failureReason = string.Empty;

        if (string.IsNullOrWhiteSpace(sklbPath))
        {
            failureReason = "SKLB path was empty";
            return false;
        }

        if (!File.Exists(sklbPath))
        {
            failureReason = "SKLB file missing on disk";
            return false;
        }

        byte[] sklbBytes;
        try
        {
            using FileStream stream = File.Open(sklbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxHavokPayloadBytes)
            {
                failureReason = "SKLB exceeds the validation byte budget";
                return false;
            }
            sklbBytes = new byte[(int)stream.Length];
            stream.ReadExactly(sklbBytes);
        }
        catch (Exception ex)
        {
            failureReason = $"Could not read SKLB file: {ex.GetType().Name}";
            return false;
        }

        return TryReadHavokBytesFromSklbData(sklbBytes, out havokBytes, out failureReason);
    }

    internal static bool TryReadHavokBytesFromSklbData(byte[] sklbBytes, out byte[]? havokBytes, out string failureReason)
    {
        havokBytes = null;
        failureReason = string.Empty;

        if (sklbBytes.Length < 12)
        {
            failureReason = $"SKLB header is truncated ({sklbBytes.Length} bytes)";
            return false;
        }

        if (sklbBytes.Length > MaxHavokPayloadBytes)
        {
            failureReason = "SKLB exceeds the validation byte budget";
            return false;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(sklbBytes) != 0x736B6C62)
        {
            failureReason = "Invalid SKLB header";
            return false;
        }
        var version = BinaryPrimitives.ReadInt32LittleEndian(sklbBytes.AsSpan(4));

        uint havokOffset;
        int headerSize;
        if (version is 0x31333030 or 0x31333031)
        {
            headerSize = 16;
            if (sklbBytes.Length < headerSize)
            {
                failureReason = $"SKLB header is truncated ({sklbBytes.Length} bytes)";
                return false;
            }
            havokOffset = BinaryPrimitives.ReadUInt32LittleEndian(sklbBytes.AsSpan(12));
        }
        else if (version is 0x31323030 or 0x31313130 or 0x31313030)
        {
            headerSize = 12;
            havokOffset = BinaryPrimitives.ReadUInt16LittleEndian(sklbBytes.AsSpan(10));
        }
        else
        {
            failureReason = $"Unsupported SKLB version 0x{version:X8}";
            return false;
        }

        if (havokOffset < headerSize || havokOffset >= sklbBytes.Length)
        {
            failureReason = $"Invalid SKLB HKX offset {havokOffset}";
            return false;
        }

        if (sklbBytes.Length - havokOffset <= 8)
        {
            failureReason = "SKLB HKX payload is empty";
            return false;
        }

        havokBytes = sklbBytes.AsSpan((int)havokOffset).ToArray();
        return true;
    }

    internal unsafe SkeletonDefinition? ParseSkeletonDefinitionFromHavokBytesOnFrameworkThread(
        byte[] havokData,
        string rawName,
        string hashTag,
        string? identity,
        string? gamePath,
        string? resolvedPath,
        out string failureReason)
    {
        failureReason = string.Empty;
        var bucketKey = PapValidationUtility.CanonicalizeSkeletonKey(rawName);
        if (string.IsNullOrEmpty(bucketKey))
        {
            failureReason = "Skeleton name could not be normalized";
            return null;
        }

        hkResource* resource = null;

        try
        {
            if (!TryLoadHavokResourceFromBytes(havokData, out resource, out failureReason))
            {
                return null;
            }

            if (!TryGetHavokAnimationContainer(resource, out _, out var animContainer, out failureReason))
                return null;

            if (animContainer->Skeletons.Length <= 0)
            {
                failureReason = "Havok animation container had no skeletons";
                return null;
            }

            var skeleton = animContainer->Skeletons[0].ptr;
            if (skeleton == null)
            {
                failureReason = "Havok skeleton pointer was null";
                return null;
            }

            var definition = AnimationSkeletonUtility.CreateSkeletonDefinition(
                rawName,
                bucketKey,
                skeleton,
                (uint)skeleton->Bones.Length,
                identity,
                gamePath,
                resolvedPath);
            if (definition == null)
            {
                failureReason = "Havok skeleton had no usable bone layout";
                return null;
            }
            if (!TryCacheSkeletonReferencePoses(definition.Identity, skeleton, out failureReason))
                return null;

            return definition;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not parse SKLB skeleton data: {ex.GetType().Name}";
            _logger.LogWarning(ex, "Could not parse SKLB skeleton data for {hashTag}", hashTag);
            return null;
        }
        finally
        {
            if (resource != null)
                ((hkReferencedObject*)resource)->RemoveReference();
        }
    }

    private bool TryGetCachedSkeletonDefinition(string identity, out SkeletonDefinition definition)
    {
        definition = null!;

        if (_skeletonCapabilityCache.TryGetValue(identity, out var cachedDefinition) && cachedDefinition != null)
        {
            var normalizedDefinition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(cachedDefinition);
            if (!ReferenceEquals(normalizedDefinition, cachedDefinition))
                _skeletonCapabilityCache[identity] = normalizedDefinition;

            definition = normalizedDefinition;
            return true;
        }

        if (!_animationRuntimeCacheManager.TryGetSkeletonCapability(identity, out var cached))
            return false;

        definition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(cached);
        _skeletonCapabilityCache[identity] = definition;
        return true;
    }

    private bool TryGetCachedReferencePoses(string identity, out hkQsTransformf[] referencePoses)
    {
        return TryGetAccessCachedValue(_skeletonReferencePoseCache, identity, out referencePoses)
               && referencePoses.Length > 0;
    }

    internal unsafe bool TryCacheSkeletonReferencePoses(string identity, hkaSkeleton* skeleton, out string failureReason)
    {
        failureReason = string.Empty;
        if (skeleton == null
         || !SkeletonMappingValidator.HasValidArrayShape(skeleton->Bones)
         || skeleton->Bones.Length is <= 0 or > short.MaxValue
         || !SkeletonMappingValidator.HasValidArrayShape(skeleton->ReferencePose)
         || skeleton->ReferencePose.Length < skeleton->Bones.Length
         || skeleton->ReferencePose.Length > short.MaxValue)
        {
            failureReason = "Skeleton reference pose array was invalid";
            return false;
        }

        if (!TryGetCachedReferencePoses(identity, out _))
        {
            hkQsTransformf[] poses = new ReadOnlySpan<hkQsTransformf>(
                skeleton->ReferencePose.Data, skeleton->ReferencePose.Length).ToArray();
            StoreAccessCachedValue(_skeletonReferencePoseCache, identity, poses, MaxSkeletonReferencePoseCacheEntries);
        }
        return true;
    }

    internal static bool TryResolveSkeletonReferenceSource(SkeletonDefinition definition,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingFiles, out AnimationSkeletonSourceFile source)
    {
        source = null!;
        if (AnimationSkeletonUtility.IsVanillaSkeletonIdentity(definition.Identity))
        {
            if (string.IsNullOrWhiteSpace(definition.GamePath)
             || !string.Equals(AnimationSkeletonUtility.BuildVanillaSkeletonIdentity(definition.GamePath),
                    definition.Identity, StringComparison.OrdinalIgnoreCase))
                return false;

            source = new(definition.GamePath, string.Empty, null);
            return true;
        }

        foreach (var candidate in incomingFiles)
        {
            if (!string.IsNullOrWhiteSpace(candidate.ResolvedPath)
             && AnimationSkeletonUtility.TryBuildIncomingSkeletonIdentity(candidate, out var identity)
             && string.Equals(identity, definition.Identity, StringComparison.OrdinalIgnoreCase))
            {
                source = candidate;
                return true;
            }
        }
        return false;
    }

    internal bool TryGetSkeletonReferencePosesOnFrameworkThread(SkeletonDefinition definition,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingFiles, out hkQsTransformf[] poses, out string failureReason)
    {
        failureReason = string.Empty;
        if (TryGetCachedReferencePoses(definition.Identity, out poses))
            return true;

        if (!TryResolveSkeletonReferenceSource(definition, incomingFiles, out var source))
        {
            failureReason = $"Reference pose source for skeleton '{definition.Identity}' was not available";
            return false;
        }

        var read = AnimationSkeletonUtility.IsVanillaSkeletonIdentity(definition.Identity)
            ? TryReadHavokBytesFromGameSklb(source.GamePath, out var bytes, out failureReason)
            : TryReadHavokBytesFromSklb(source.ResolvedPath, out bytes, out failureReason);
        if (!read || bytes == null)
            return false;

        var loaded = ParseSkeletonDefinitionFromHavokBytesOnFrameworkThread(bytes, definition.RawName,
            definition.Identity, definition.Identity, source.GamePath, source.ResolvedPath, out failureReason);
        if (loaded == null)
            return false;
        if (!AnimationSkeletonUtility.HasSameBoneLayout(definition, loaded))
        {
            _skeletonReferencePoseCache.Remove(definition.Identity);
            failureReason = $"Reference pose skeleton '{definition.Identity}' did not match its cached bone layout";
            return false;
        }

        if (TryGetCachedReferencePoses(definition.Identity, out poses))
            return true;
        failureReason = $"Reference poses for skeleton '{definition.Identity}' were not available";
        return false;
    }

    /// <summary>
    /// Reads the local player's base body skeleton reference poses from the live DrawObject
    /// and caches them under the given identity. Skips if already cached. Must run on framework thread.
    ///
    /// NOTE: Only used in debug code (track strip feature in the debug panel).
    /// </summary>
    private unsafe void TryCacheLocalPlayerReferencePoses(string cacheIdentity)
    {
        if (TryGetCachedReferencePoses(cacheIdentity, out _))
            return;

        if (!_actors.TryGetLiveLocalPlayer(out var localPlayer))
            return;

        var localPlayerObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)localPlayer;
        if (localPlayerObject->DrawObject == null)
            return;

        var chara = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)localPlayerObject->DrawObject;
        var skeleton = chara->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletonCount <= 0)
            return;

        var handle = *skeleton->SkeletonResourceHandles;
        if ((nint)handle == nint.Zero || (nint)handle->HavokSkeleton == nint.Zero)
            return;

        var havokSkel = handle->HavokSkeleton;
        if (TryCacheSkeletonReferencePoses(cacheIdentity, havokSkel, out _))
            _logger.LogDebug("[PapStrip] cached {count} reference poses from local player skeleton (identity={identity})",
                havokSkel->ReferencePose.Length, cacheIdentity);
    }

    private void StoreSkeletonDefinition(SkeletonDefinition definition)
    {
        definition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(definition);
        _skeletonCapabilityCache[definition.Identity] = definition;
        _animationRuntimeCacheManager.UpsertSkeletonCapability(definition.Identity, new CachedSkeletonCapabilityCacheEntry
        {
            RawName = definition.RawName,
            NormalizedName = definition.NormalizedName,
            BucketKey = definition.BucketKey,
            BoneCount = definition.BoneCount,
            Identity = definition.Identity,
            GamePath = definition.GamePath,
            ResolvedPath = definition.ResolvedPath,
            BoneNameToIndex = new Dictionary<string, ushort>(definition.BoneNameToIndex, StringComparer.OrdinalIgnoreCase),
            IndexToBoneName = new Dictionary<ushort, string>(definition.IndexToBoneName),
        });
    }

    private static bool TryGetAccessCachedValue<TValue>(
        IDictionary<string, AccessCacheEntry<TValue>> cache,
        string key,
        out TValue value)
    {
        if (cache.TryGetValue(key, out var cached))
        {
            cached.LastAccessUtc = DateTime.UtcNow;
            value = cached.Value;
            return true;
        }

        value = default!;
        return false;
    }

    private static void StoreAccessCachedValue<TValue>(
        IDictionary<string, AccessCacheEntry<TValue>> cache,
        string key,
        TValue value,
        int maxEntries)
    {
        cache[key] = new AccessCacheEntry<TValue>(value);
        TrimAccessOrderedCache(cache, maxEntries);
    }

    private static void TrimAccessOrderedCache<TValue>(
        IDictionary<string, AccessCacheEntry<TValue>> cache,
        int maxEntries)
    {
        if (cache.Count <= maxEntries)
            return;

        var keysToRemove = cache
            .OrderBy(static pair => pair.Value.LastAccessUtc)
            .Take(Math.Max(0, cache.Count - maxEntries))
            .Select(static pair => pair.Key)
            .ToList();

        foreach (var key in keysToRemove)
            cache.Remove(key);
    }

    private bool TryGetOrParseSkeletonDefinition(
        string identity,
        string rawName,
        string hashTag,
        string? gamePath,
        string? resolvedPath,
        TryReadSkeletonHavokBytesDelegate tryReadHavokBytes,
        out SkeletonDefinition? definition,
        out string failureReason)
    {
        definition = null;
        failureReason = string.Empty;

        if (TryGetCachedSkeletonDefinition(identity, out var cached))
        {
            definition = cached;
            return true;
        }

        if (!tryReadHavokBytes(out var havokBytes, out failureReason)
            || havokBytes is not { Length: > 8 })
        {
            if (string.IsNullOrWhiteSpace(failureReason))
                failureReason = "Skeleton Havok bytes were not available";

            return false;
        }

        definition = ParseSkeletonDefinitionFromHavokBytesOnFrameworkThread(
            havokBytes,
            rawName,
            hashTag,
            identity,
            gamePath,
            resolvedPath,
            out failureReason);
        if (definition == null)
        {
            if (string.IsNullOrWhiteSpace(failureReason))
                failureReason = $"Could not parse skeleton data for '{rawName}'";

            return false;
        }

        definition = AnimationSkeletonUtility.NormalizeSkeletonDefinitionForCache(definition);
        StoreSkeletonDefinition(definition);
        return true;
    }

    private bool TryGetOrParseSkeletonDefinitionFromIncoming(
        AnimationSkeletonSourceFile source,
        out SkeletonDefinition? definition)
    {
        definition = null;

        if (string.IsNullOrWhiteSpace(source.Hash))
            return false;

        if (!AnimationSkeletonUtility.TryBuildIncomingSkeletonIdentity(source, out var identity))
            return false;

        bool TryReadIncomingHavokBytes(out byte[]? havokBytes, out string failureReason)
            => TryReadHavokBytesFromSklb(source.ResolvedPath, out havokBytes, out failureReason);

        return TryGetOrParseSkeletonDefinition(
            identity,
            source.GamePath,
            source.Hash,
            source.GamePath,
            source.ResolvedPath,
            TryReadIncomingHavokBytes,
            out definition,
            out _);
    }

    private bool TryGetOrParseVanillaSkeletonDefinition(
        string gamePath,
        out SkeletonDefinition? definition,
        out string failureReason)
    {
        definition = null;
        failureReason = string.Empty;

        var normalizedPath = NormalizeGamePath(gamePath);
        if (string.IsNullOrEmpty(normalizedPath))
            return false;

        var identity = AnimationSkeletonUtility.BuildVanillaSkeletonIdentity(normalizedPath);
        bool TryReadVanillaHavokBytes(out byte[]? havokBytes, out string readFailureReason)
            => TryReadHavokBytesFromGameSklb(normalizedPath, out havokBytes, out readFailureReason);

        return TryGetOrParseSkeletonDefinition(
            identity,
            normalizedPath,
            normalizedPath,
            normalizedPath,
            null,
            TryReadVanillaHavokBytes,
            out definition,
            out failureReason);
    }

    private bool TryLoadIncomingSkeletonDefinitions(
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IDictionary<string, SkeletonDefinition> incomingExact)
    {
        var cacheable = true;

        foreach (var source in incomingSklbFiles
                     .Where(static entry => !string.IsNullOrWhiteSpace(entry.GamePath) && !string.IsNullOrWhiteSpace(entry.ResolvedPath))
                     .GroupBy(static entry => entry.GamePath, StringComparer.OrdinalIgnoreCase)
                     .Select(static group => group.First()))
        {
            if (!TryGetOrParseSkeletonDefinitionFromIncoming(source, out var definition) || definition is null)
            {
                cacheable = false;
                continue;
            }

            incomingExact[definition.NormalizedName] = definition;
        }

        return cacheable;
    }

    private IReadOnlyDictionary<string, SkeletonDefinition> GetOrLoadIncomingSkeletonDefinitions(
        string incomingSkeletonSignature,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        out bool cacheable)
    {
        if (TryGetAccessCachedValue(_incomingSkeletonDefinitionCache, incomingSkeletonSignature, out var cachedDefinitions))
        {
            cacheable = true;
            return cachedDefinitions;
        }

        var incomingExact = new Dictionary<string, SkeletonDefinition>(StringComparer.OrdinalIgnoreCase);
        cacheable = TryLoadIncomingSkeletonDefinitions(
            incomingSklbFiles,
            incomingExact);
        if (cacheable)
            StoreAccessCachedValue(_incomingSkeletonDefinitionCache, incomingSkeletonSignature, incomingExact, MaxIncomingSkeletonDefinitionCacheEntries);

        return incomingExact;
    }

    private bool TryGetTargetSkeletonDefinitions(
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        out TargetSkeletonDefinitionSet targetSkeletons,
        out string failureReason)
    {
        return TryBuildTargetSkeletonDefinitions(
            targetSkeletonSignature,
            incomingSklbFiles,
            fallbackVanillaSkeletonGamePaths,
            out targetSkeletons,
            out failureReason);
    }

    internal PapValidationResult ValidatePapAgainstTargetSkeletonsOnFrameworkThread(
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode)
    {
        if (!TryGetTargetSkeletonDefinitions(
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths,
                targetSkeletonSignature,
                out var targetSkeletons,
                out var failureReason))
        {
            return new PapValidationResult(false, failureReason);
        }

        return PapValidationUtility.IsPapCompatibleWithTargetSkeletons(
            papMetadata,
            targetSkeletons,
            mode,
            out var reason)
            ? new PapValidationResult(true, string.Empty)
            : new PapValidationResult(false, reason);
    }

    internal IReadOnlyList<PapValidationResult> ValidatePapsAgainstTargetSkeletonsOnFrameworkThread(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        AnimationValidationMode mode)
    {
        if (papMetadataEntries.Count == 0)
            return Array.Empty<PapValidationResult>();

        if (!TryGetTargetSkeletonDefinitions(
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths,
                targetSkeletonSignature,
                out var targetSkeletons,
                out var failureReason))
        {
            return CreateRepeatedResult(new PapValidationResult(false, failureReason), papMetadataEntries.Count);
        }

        var results = new PapValidationResult[papMetadataEntries.Count];
        for (var i = 0; i < papMetadataEntries.Count; i++)
        {
            results[i] = PapValidationUtility.IsPapCompatibleWithTargetSkeletons(
                    papMetadataEntries[i],
                    targetSkeletons,
                    mode,
                    out var reason)
                ? new PapValidationResult(true, string.Empty)
                : new PapValidationResult(false, reason);
        }

        return results;
    }

    internal PapTargetFitResult CheckPapFitsTargetSkeletonsOnFrameworkThread(
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature)
    {
        if (!TryGetTargetSkeletonDefinitions(
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths,
                targetSkeletonSignature,
                out var targetSkeletons,
                out var failureReason))
        {
            return new PapTargetFitResult(false, failureReason);
        }

        return PapValidationUtility.DoesPapFitTargetSkeletonsAsIs(
            papMetadata,
            targetSkeletons,
            out var reason)
            ? new PapTargetFitResult(true, PapAlreadyFitsIncomingTargetStateReason)
            : new PapTargetFitResult(false, reason);
    }

    internal IReadOnlyList<PapTargetFitResult> CheckPapsFitTargetSkeletonsOnFrameworkThread(
        IReadOnlyList<PapMetadata> papMetadataEntries,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature)
    {
        if (papMetadataEntries.Count == 0)
            return Array.Empty<PapTargetFitResult>();

        if (!TryGetTargetSkeletonDefinitions(
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths,
                targetSkeletonSignature,
                out var targetSkeletons,
                out var failureReason))
        {
            return CreateRepeatedResult(new PapTargetFitResult(false, failureReason), papMetadataEntries.Count);
        }

        var results = new PapTargetFitResult[papMetadataEntries.Count];
        for (var i = 0; i < papMetadataEntries.Count; i++)
        {
            results[i] = PapValidationUtility.DoesPapFitTargetSkeletonsAsIs(
                    papMetadataEntries[i],
                    targetSkeletons,
                    out var reason)
                ? new PapTargetFitResult(true, PapAlreadyFitsIncomingTargetStateReason)
                : new PapTargetFitResult(false, reason);
        }

        return results;
    }

    private static T[] CreateRepeatedResult<T>(T result, int count)
    {
        var results = new T[count];
        Array.Fill(results, result);
        return results;
    }

    private unsafe PapHavokRebuildResult TryRebuildPapHavokForIncomingSkeletonOnFrameworkThread(
        PreparedPapHavok papHavokBytes,
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        string hash,
        bool allowInterleavedTrackStrip)
    {
        if (!TryGetTargetSkeletonDefinitions(
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths,
                targetSkeletonSignature,
                out var targetSkeletons,
                out var targetSkeletonFailureReason))
        {
            return new PapHavokRebuildResult(false, false, null, targetSkeletonFailureReason);
        }

        using var scope = new RebuildScope
        {
            TempOutputPath = Path.Combine(Path.GetTempPath(), $"lightless_pap_out_{Guid.NewGuid():N}.hkx"),
        };
        Dictionary<string, TargetSkeletonSelectionCacheEntry> targetSelectionCache = new(StringComparer.Ordinal);
        var strippedTrackCount = 0;

        try
        {
            bool TrySelectTargetSkeletonCached(
                PapBindingMetadata bindingMetadata,
                out SkeletonDefinition targetDefinition,
                out string failureReason)
            {
                var cacheKey = BuildTargetSelectionCacheKey(bindingMetadata);
                if (targetSelectionCache.TryGetValue(cacheKey, out var cached))
                {
                    if (cached.Success)
                    {
                        targetDefinition = cached.TargetDefinition!;
                        failureReason = string.Empty;
                        return true;
                    }

                    targetDefinition = null!;
                    failureReason = cached.FailureReason;
                    return false;
                }

                if (TrySelectTargetSkeleton(bindingMetadata, targetSkeletons, out targetDefinition, out failureReason))
                {
                    targetSelectionCache[cacheKey] = new TargetSkeletonSelectionCacheEntry(true, targetDefinition, string.Empty);
                    return true;
                }

                targetSelectionCache[cacheKey] = new TargetSkeletonSelectionCacheEntry(false, null, failureReason);
                return false;
            }

            var fitResult = PapValidationUtility.DoesPapFitTargetSkeletonsAsIs(
                papMetadata,
                targetSkeletons,
                out string fitReason);
            if (fitResult)
                return new PapHavokRebuildResult(true, false, null, PapAlreadyFitsIncomingTargetStateReason);

            bool TryRebuildBinding(
                hkaAnimationContainer* animationContainer,
                int bindingIndex,
                out bool changed,
                out int strippedTracks,
                out string failureReason)
            {
                changed = false;
                strippedTracks = 0;
                failureReason = string.Empty;

                var binding = animationContainer->Bindings[bindingIndex].ptr;
                if (binding == null)
                    return true;

                var bindingMetadata = BuildBindingMetadata(binding);

                if (!TrySelectTargetSkeletonCached(bindingMetadata, out var targetDefinition, out failureReason))
                    return false;

                TargetTrackStripPlan? stripPlan = null;
                try
                {
                    if (!TryBuildTargetTrackStripPlan(
                            binding->TransformTrackToBoneIndices,
                            targetDefinition.BoneCount,
                            out stripPlan,
                            out failureReason))
                    {
                        return false;
                    }

                    if (stripPlan is null)
                        return true;

                    if (!allowInterleavedTrackStrip)
                    {
                        failureReason = $"PAP binding '{bindingMetadata.RawSkeletonName}' referenced {stripPlan.RemovedTrackCount} unsupported transform track(s) for target skeleton '{targetDefinition.RawName}'";
                        return false;
                    }

                    if (!TryStripUnsupportedTracksTargetOnly(
                            binding,
                            bindingMetadata,
                            targetDefinition,
                            incomingSklbFiles,
                            stripPlan.KeptTrackIndices,
                            stripPlan.KeptBoneIndices,
                            scope,
                            out failureReason))
                    {
                        return false;
                    }

                    strippedTracks = stripPlan.RemovedTrackCount;
                    changed = true;
                }
                finally
                {
                    stripPlan?.Dispose();
                }

                var targetRawName = targetDefinition.RawName;
                var currentRawName = binding->OriginalSkeletonName.String ?? string.Empty;
                if (string.Equals(currentRawName, targetRawName, StringComparison.OrdinalIgnoreCase))
                    return true;

                byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(targetRawName + '\0');
                nint stringHandle = scope.Allocations.Allocate(nameBytes.Length);
                Marshal.Copy(nameBytes, 0, stringHandle, nameBytes.Length);
                binding->OriginalSkeletonName = new hkStringPtr
                {
                    StringAndFlag = (byte*)stringHandle
                };
                return true;
            }

            if (!scope.TryLoadPapResource(papHavokBytes, out var loadReason))
                return new PapHavokRebuildResult(false, false, null, loadReason);

            var container = scope.RootContainer;
            var animContainer = scope.AnimationContainer;

            if (animContainer->Bindings.Length <= 0)
                return new PapHavokRebuildResult(true, false, null, PapAlreadyFitsIncomingTargetStateReason);

            var changed = false;
            for (int i = 0; i < animContainer->Bindings.Length; i++)
            {
                if (!TryRebuildBinding(animContainer, i, out var bindingChanged, out var bindingStrippedTracks, out var failureReason))
                    return new PapHavokRebuildResult(false, false, null, failureReason);

                strippedTrackCount += bindingStrippedTracks;
                changed |= bindingChanged;
            }

            if (!changed)
                return new PapHavokRebuildResult(true, false, null, PapAlreadyFitsIncomingTargetStateReason);

            scope.ApplyReplacements();
            if (!TrySaveHavokContainerToBytes(container, scope.TempOutputPath, out var rebuiltBytes, out var saveReason))
                return new PapHavokRebuildResult(false, false, null, saveReason);

            var resultReason = strippedTrackCount > 0
                ? $"Rebuilt PAP for incoming target skeleton, stripping {strippedTrackCount} unsupported transform track(s), because: {fitReason}"
                : $"Rebuilt PAP for incoming target skeleton state, because: {fitReason}";
            return new PapHavokRebuildResult(true, true, rebuiltBytes, resultReason);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rebuild PAP HKX for incoming target skeleton state {hash}", hash);
            return new PapHavokRebuildResult(false, false, null, ex is InvalidDataException ? ex.Message
                : $"Exception during PAP rebuild: {ex.GetType().Name}");
        }
    }

    internal async Task<PapHavokRebuildResult> TryRebuildPapHavokForIncomingSkeletonAsync(
        PreparedPapHavok payload,
        PapMetadata papMetadata,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        string targetSkeletonSignature,
        string hash,
        bool allowInterleavedTrackStrip,
        CancellationToken cancellationToken)
    {
        PapHavokRebuildResult result = await RunOnHavokWorkerAsync(
            () => TryRebuildPapHavokForIncomingSkeletonOnFrameworkThread(
                payload,
                papMetadata,
                incomingSklbFiles,
                fallbackVanillaSkeletonGamePaths,
                targetSkeletonSignature,
                hash,
                allowInterleavedTrackStrip),
            cancellationToken,
            $"rebuild PAP HKX {hash}",
            "penumbra.havok.pap_rebuild").ConfigureAwait(false);
        return await payload.CompleteRebuildAsync(result, cancellationToken).ConfigureAwait(false);
    }

#if DEBUG
    /// <summary>
    /// Debug tool: reads a PAP from disk, strips all transform tracks referencing bone indices
    /// >= maxBoneCount, recompresses, and writes the result to outputPapPath.
    /// </summary>
    internal async Task<string> DebugStripPapToMaxBoneIndexAsync(
        string inputPapPath,
        string outputPapPath,
        int maxBoneCount,
        CancellationToken cancellationToken)
    {
        var input = await Task.Run(() =>
        {
            bool read = PapFileUtility.TryReadHavokBytesFromPap(inputPapPath, out byte[]? bytes, out PapFileLayout? layout, out string reason);
            return (Read: read, Bytes: bytes, Layout: layout, Reason: reason);
        }, cancellationToken).ConfigureAwait(false);
        if (!input.Read || input.Bytes == null || input.Layout == null)
            return $"Failed to read PAP: {input.Reason}";
        (PreparedPapHavok? payload, AnimationRejection? rejection) = await PreparedPapHavok.CreateAsync(input.Bytes, cancellationToken, input.Layout.MaxHavokBindingIndex).ConfigureAwait(false);
        if (payload == null)
            return $"Failed to prepare HKX: {rejection!.Reason}";
        PapHavokRebuildResult result = await RunOnHavokWorkerAsync(
            () => DebugStripPapToMaxBoneIndexOnFrameworkThread(payload, maxBoneCount),
            cancellationToken,
            "debug PAP strip",
            "penumbra.havok.debug_strip").ConfigureAwait(false);
        result = await payload.CompleteRebuildAsync(result, cancellationToken).ConfigureAwait(false);
        if (!result.Success || result.HavokBytes == null)
            return result.Reason;
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PapFileUtility.TryRewritePapWithHavokPayload(input.Layout, result.HavokBytes, outputPapPath, out string reason)
                ? $"OK: {result.Reason}, written to {outputPapPath}"
                : $"Failed to write output PAP: {reason}";
        }, cancellationToken).ConfigureAwait(false);
    }

    private unsafe PapHavokRebuildResult DebugStripPapToMaxBoneIndexOnFrameworkThread(
        PreparedPapHavok papHavokBytes,
        int maxBoneCount)
    {
        using var scope = new RebuildScope
        {
            TempOutputPath = Path.Combine(Path.GetTempPath(), $"lightless_debug_pap_out_{Guid.NewGuid():N}.hkx"),
        };

        try
        {
            TryCacheLocalPlayerReferencePoses("debug");

            if (!scope.TryLoadPapResource(papHavokBytes, out string reason))
                return new(false, false, null, $"Failed to load HKX: {reason}");

            var animContainer = scope.AnimationContainer;

            if (animContainer->Bindings.Length <= 0)
                return new(false, false, null, "PAP HKX had no animation bindings");

            var totalStripped = 0;
            var bindingsProcessed = 0;

            for (int i = 0; i < animContainer->Bindings.Length; i++)
            {
                var binding = animContainer->Bindings[i].ptr;
                if (binding == null)
                    continue;

                var animation = binding->Animation.ptr;
                if (animation == null)
                    continue;

                if (!TryBuildTargetTrackStripPlan(
                        binding->TransformTrackToBoneIndices,
                        maxBoneCount,
                        out var stripPlan,
                        out reason))
                {
                    return new(false, false, null, $"Binding {i}: strip plan failed: {reason}");
                }

                if (stripPlan is null)
                {
                    bindingsProcessed++;
                    continue; // all tracks already fit
                }

                using (stripPlan)
                {
                    if (!TryStripUnsupportedTracksTargetOnly(
                            binding,
                            BuildBindingMetadata(binding),
                            new SkeletonDefinition("debug", "debug", "debug", maxBoneCount, "debug", null, null, new(), new()),
                            [],
                            stripPlan.KeptTrackIndices,
                            stripPlan.KeptBoneIndices,
                            scope,
                            out reason))
                    {
                        return new(false, false, null, $"Binding {i}: strip failed: {reason}");
                    }

                    totalStripped += stripPlan.RemovedTrackCount;
                }

                bindingsProcessed++;
            }

            scope.ApplyReplacements();
            if (!TrySaveHavokContainerToBytes(scope.RootContainer, scope.TempOutputPath, out var rebuiltBytes, out reason))
                return new(false, false, null, $"Failed to save HKX: {reason}");

            return new(true, true, rebuiltBytes, $"{bindingsProcessed} binding(s), {totalStripped} track(s) stripped");
        }
        catch (Exception ex)
        {
            return new(false, false, null, $"Exception: {ex.GetType().Name}: {ex.Message}");
        }
    }
#endif

    private bool TryReadHavokBytesFromGameSklb(string? gamePath, out byte[]? havokBytes, out string failureReason)
    {
        havokBytes = null;
        failureReason = string.Empty;

        var normalizedPath = NormalizeGamePath(gamePath);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            failureReason = "Skeleton game path was empty";
            return false;
        }

        try
        {
            var gameFile = _dataManager.GetFile(normalizedPath);
            if (gameFile?.Data is not { Length: > 12 } sklbBytes)
            {
                failureReason = $"Vanilla SKLB '{normalizedPath}' was not available";
                return false;
            }

            return TryReadHavokBytesFromSklbData(sklbBytes, out havokBytes, out failureReason);
        }
        catch (Exception ex)
        {
            failureReason = $"Could not load vanilla SKLB '{normalizedPath}': {ex.GetType().Name}";
            return false;
        }
    }

    private static string NormalizeGamePath(string? rawPath)
        => string.IsNullOrWhiteSpace(rawPath)
            ? string.Empty
            : rawPath.Replace('\\', '/').Trim().TrimStart('/');

    private bool TryBuildTargetSkeletonDefinitions(
        string targetSkeletonSignature,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        out TargetSkeletonDefinitionSet targetSkeletons,
        out string failureReason)
    {
        if (TryGetAccessCachedValue(_targetSkeletonDefinitionCache, targetSkeletonSignature, out var cachedTargetSkeletons))
        {
            targetSkeletons = cachedTargetSkeletons;
            failureReason = string.Empty;
            return true;
        }

        var incomingSkeletonSignature = AnimationCacheUtility.BuildIncomingSkeletonSourceSignature(incomingSklbFiles);
        var incomingDefinitionCache = GetOrLoadIncomingSkeletonDefinitions(
            incomingSkeletonSignature,
            incomingSklbFiles,
            out var cacheable);

        if (TryBuildIncomingTargetSkeletonDefinitionSet(
                targetSkeletonSignature,
                incomingSklbFiles,
                incomingDefinitionCache,
                out targetSkeletons,
                out failureReason))
        {
            if (cacheable)
                StoreAccessCachedValue(_targetSkeletonDefinitionCache, targetSkeletonSignature, targetSkeletons, MaxTargetSkeletonDefinitionCacheEntries);

            return true;
        }

        if (!string.IsNullOrEmpty(failureReason))
        {
            _logger.LogDebug(
                "Incoming target skeleton selection failed for {signature}: {reason} (incoming={incomingCount}, fallback={fallbackCount})",
                targetSkeletonSignature,
                failureReason,
                incomingSklbFiles.Count,
                fallbackVanillaSkeletonGamePaths.Count);
            targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
            return false;
        }

        if (TryBuildVanillaTargetSkeletonDefinitionSet(
                targetSkeletonSignature,
                fallbackVanillaSkeletonGamePaths,
                out targetSkeletons,
                out var vanillaFailureReason))
        {
            if (cacheable)
                StoreAccessCachedValue(_targetSkeletonDefinitionCache, targetSkeletonSignature, targetSkeletons, MaxTargetSkeletonDefinitionCacheEntries);

            failureReason = string.Empty;
            return true;
        }

        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
        _logger.LogDebug(
            "Vanilla target skeleton selection failed for {signature}: {reason} (incoming={incomingCount}, fallback={fallbackCount})",
            targetSkeletonSignature,
            vanillaFailureReason,
            incomingSklbFiles.Count,
            fallbackVanillaSkeletonGamePaths.Count);
        failureReason = vanillaFailureReason;
        return false;
    }

    private static TargetSkeletonDefinitionSet EmptyTargetSkeletonDefinitionSet(string targetSkeletonSignature)
        => new(
            targetSkeletonSignature,
            new Dictionary<string, SkeletonDefinition>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, List<SkeletonDefinition>>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<SkeletonDefinition>(),
            null);

    private static TargetSkeletonDefinitionSet BuildResolvedTargetSkeletonDefinitionSet(
        string targetSkeletonSignature,
        SkeletonDefinition? baseDefinition,
        SkeletonDefinition? faceDefinition,
        SkeletonDefinition? otherDefinition)
    {
        List<SkeletonDefinition> definitions = [];
        if (baseDefinition != null)
            definitions.Add(baseDefinition);
        if (faceDefinition != null)
            definitions.Add(faceDefinition);
        if (otherDefinition != null)
            definitions.Add(otherDefinition);

        if (definitions.Count == 0)
            return EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);

        var targetSkeletons = AnimationSkeletonUtility.BuildTargetSkeletonDefinitionSet(definitions);
        return targetSkeletons with { Signature = targetSkeletonSignature };
    }

    private static bool TryBuildIncomingTargetSkeletonDefinitionSet(
        string targetSkeletonSignature,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        IReadOnlyDictionary<string, SkeletonDefinition> incomingDefinitionCache,
        out TargetSkeletonDefinitionSet targetSkeletons,
        out string failureReason)
    {
        failureReason = string.Empty;
        SkeletonDefinition? baseDefinition = null;
        SkeletonDefinition? faceDefinition = null;
        SkeletonDefinition? otherDefinition = null;
        AnimationSkeletonSourceFile? baseSource = null;
        AnimationSkeletonSourceFile? faceSource = null;
        AnimationSkeletonSourceFile? otherSource = null;

        foreach (var source in incomingSklbFiles
                     .OrderBy(static entry => entry.GamePath, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static entry => entry.Hash, StringComparer.OrdinalIgnoreCase))
        {
            var normalizedName = AnimationSkeletonUtility.NormalizeSkeletonName(source.GamePath);
            if (!incomingDefinitionCache.TryGetValue(normalizedName, out var candidate))
                continue;

            switch (GetTargetSkeletonKind(source.GamePath))
            {
                case "base":
                    if (baseDefinition == null)
                    {
                        baseDefinition = candidate;
                        baseSource = source;
                        continue;
                    }

                    if (!string.Equals(baseDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleIncomingTargetSkeletonsReason(
                            "base",
                            baseSource,
                            baseDefinition,
                            source,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                case "face":
                    if (faceDefinition == null)
                    {
                        faceDefinition = candidate;
                        faceSource = source;
                        continue;
                    }

                    if (!string.Equals(faceDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleIncomingTargetSkeletonsReason(
                            "face",
                            faceSource,
                            faceDefinition,
                            source,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                default:
                    if (otherDefinition == null)
                    {
                        otherDefinition = candidate;
                        otherSource = source;
                        continue;
                    }

                    if (!string.Equals(otherDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleIncomingTargetSkeletonsReason(
                            "non base",
                            otherSource,
                            otherDefinition,
                            source,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
            }
        }

        targetSkeletons = BuildResolvedTargetSkeletonDefinitionSet(
            targetSkeletonSignature,
            baseDefinition,
            faceDefinition,
            otherDefinition);
        return targetSkeletons.Ordered.Count > 0;
    }

    private bool TryBuildVanillaTargetSkeletonDefinitionSet(
        string targetSkeletonSignature,
        IReadOnlyCollection<string> fallbackVanillaSkeletonGamePaths,
        out TargetSkeletonDefinitionSet targetSkeletons,
        out string failureReason)
    {
        failureReason = string.Empty;
        SkeletonDefinition? baseDefinition = null;
        SkeletonDefinition? faceDefinition = null;
        SkeletonDefinition? otherDefinition = null;
        string? baseGamePath = null;
        string? faceGamePath = null;
        string? otherGamePath = null;
        List<string> loadFailures = [];

        foreach (var gamePath in fallbackVanillaSkeletonGamePaths
                     .Select(NormalizeGamePath)
                     .Where(static path => !string.IsNullOrWhiteSpace(path))
                     .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (!TryGetOrParseVanillaSkeletonDefinition(gamePath, out var candidate, out var loadFailureReason) || candidate is null)
            {
                if (!string.IsNullOrWhiteSpace(loadFailureReason))
                    loadFailures.Add($"{gamePath}: {loadFailureReason}");

                continue;
            }

            switch (GetTargetSkeletonKind(gamePath))
            {
                case "base":
                    if (baseDefinition == null)
                    {
                        baseDefinition = candidate;
                        baseGamePath = gamePath;
                        continue;
                    }

                    if (!string.Equals(baseDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleVanillaTargetSkeletonsReason(
                            "base",
                            baseGamePath,
                            baseDefinition,
                            gamePath,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                case "face":
                    if (faceDefinition == null)
                    {
                        faceDefinition = candidate;
                        faceGamePath = gamePath;
                        continue;
                    }

                    if (!string.Equals(faceDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleVanillaTargetSkeletonsReason(
                            "face",
                            faceGamePath,
                            faceDefinition,
                            gamePath,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
                default:
                    if (otherDefinition == null)
                    {
                        otherDefinition = candidate;
                        otherGamePath = gamePath;
                        continue;
                    }

                    if (!string.Equals(otherDefinition.Identity, candidate.Identity, StringComparison.OrdinalIgnoreCase))
                    {
                        failureReason = BuildMultipleVanillaTargetSkeletonsReason(
                            "non base",
                            otherGamePath,
                            otherDefinition,
                            gamePath,
                            candidate);
                        targetSkeletons = EmptyTargetSkeletonDefinitionSet(targetSkeletonSignature);
                        return false;
                    }

                    continue;
            }
        }

        targetSkeletons = BuildResolvedTargetSkeletonDefinitionSet(
            targetSkeletonSignature,
            baseDefinition,
            faceDefinition,
            otherDefinition);
        if (targetSkeletons.Ordered.Count > 0)
            return true;

        failureReason = BuildMissingTargetSkeletonReason(loadFailures);
        return false;
    }

    private static string BuildMissingTargetSkeletonReason(IReadOnlyList<string> loadFailures)
    {
        const string baseReason = "No incoming or vanilla target skeletons were available";
        if (loadFailures.Count == 0)
            return baseReason;

        var shownFailures = loadFailures
            .Take(3)
            .ToArray();
        var detail = string.Join("; ", shownFailures);
        if (loadFailures.Count > shownFailures.Length)
            detail += $"; +{loadFailures.Count - shownFailures.Length} more";

        return $"{baseReason} ({detail})";
    }

    private static string GetTargetSkeletonKind(string? rawName)
    {
        if (AnimationTargetUtility.IsFaceSkeletonName(rawName))
            return "face";

        if (AnimationTargetUtility.IsBaseSkeletonName(rawName))
            return "base";

        return "other";
    }

    private static string BuildMultipleIncomingTargetSkeletonsReason(
        string kind,
        AnimationSkeletonSourceFile? firstSource,
        SkeletonDefinition firstDefinition,
        AnimationSkeletonSourceFile secondSource,
        SkeletonDefinition secondDefinition)
        => $"Multiple incoming {kind} target skeletons were collected for one object context (first={FormatIncomingTargetSkeletonCandidate(firstSource, firstDefinition)}, second={FormatIncomingTargetSkeletonCandidate(secondSource, secondDefinition)})";

    private static string BuildMultipleVanillaTargetSkeletonsReason(
        string kind,
        string? firstGamePath,
        SkeletonDefinition firstDefinition,
        string secondGamePath,
        SkeletonDefinition secondDefinition)
        => $"Multiple vanilla {kind} target skeletons were collected for one object context (first={FormatVanillaTargetSkeletonCandidate(firstGamePath, firstDefinition)}, second={FormatVanillaTargetSkeletonCandidate(secondGamePath, secondDefinition)})";

    private static string FormatIncomingTargetSkeletonCandidate(
        AnimationSkeletonSourceFile? source,
        SkeletonDefinition definition)
    {
        var sourcePath = source?.GamePath ?? definition.GamePath ?? "<unknown>";
        var sourceHash = string.IsNullOrWhiteSpace(source?.Hash) ? "<none>" : source!.Hash;
        return $"{sourcePath}|hash={sourceHash}|identity={definition.Identity}|bones={definition.BoneCount}";
    }

    private static string FormatVanillaTargetSkeletonCandidate(string? gamePath, SkeletonDefinition definition)
    {
        var sourcePath = string.IsNullOrWhiteSpace(gamePath) ? definition.GamePath ?? "<unknown>" : gamePath;
        return $"{sourcePath}|identity={definition.Identity}|bones={definition.BoneCount}";
    }

    internal static unsafe PapBindingMetadata BuildBindingMetadata(hkaAnimationBinding* binding)
    {
        var rawSkeletonName = binding->OriginalSkeletonName.String ?? string.Empty;
        var animation = binding->Animation.ptr;
        var animationType = animation != null ? animation->Type.ToString() : "Unknown";
        var maxTransformBoneIndex = -1;
        var hasNegativeTransformBoneIndices = false;
        HashSet<ushort> transformBoneIndices = [];

        for (int i = 0; i < binding->TransformTrackToBoneIndices.Length; i++)
        {
            var rawIndex = (int)binding->TransformTrackToBoneIndices[i];
            if (rawIndex < 0)
            {
                hasNegativeTransformBoneIndices = true;
                continue;
            }

            maxTransformBoneIndex = Math.Max(maxTransformBoneIndex, rawIndex);
            if ((uint)rawIndex <= ushort.MaxValue)
                transformBoneIndices.Add((ushort)rawIndex);
        }

        return new PapBindingMetadata(
            rawSkeletonName,
            AnimationSkeletonUtility.NormalizeSkeletonName(rawSkeletonName),
            binding->TransformTrackToBoneIndices.Length,
            maxTransformBoneIndex,
            [.. transformBoneIndices.Order()],
            hasNegativeTransformBoneIndices,
            binding->PartitionIndices.Length > 0,
            animation != null && animation->AnnotationTracks.Length > 0,
            animationType,
            animation != null && IsTrackStrippableCompressedAnimationType(animation->Type));
    }

    private static string BuildTargetSelectionCacheKey(PapBindingMetadata bindingMetadata)
        => string.Concat(bindingMetadata.NormalizedSkeletonName, "|", bindingMetadata.RawSkeletonName);

    private static bool TrySelectTargetSkeleton(
        PapBindingMetadata bindingMetadata,
        TargetSkeletonDefinitionSet targetSkeletons,
        out SkeletonDefinition targetDefinition,
        out string failureReason)
        => PapValidationUtility.TryResolveTargetSkeleton(
            bindingMetadata,
            targetSkeletons,
            out targetDefinition,
            out failureReason);

    private static bool TryBuildTargetTrackStripPlan(
        hkArray<short> transformTrackToBoneIndices,
        int targetBoneCount,
        out TargetTrackStripPlan? stripPlan,
        out string failureReason)
    {
        stripPlan = null;
        failureReason = string.Empty;

        if (targetBoneCount <= 0)
        {
            failureReason = "Target skeleton had no bones";
            return false;
        }

        var keptTrackCount = 0;
        var removedTrackCount = 0;
        for (int i = 0; i < transformTrackToBoneIndices.Length; i++)
        {
            var rawIndex = transformTrackToBoneIndices[i];
            if (rawIndex < 0 || rawIndex >= targetBoneCount)
            {
                removedTrackCount++;
                continue;
            }

            keptTrackCount++;
        }

        if (removedTrackCount == 0)
            return true;

        if (keptTrackCount == 0)
        {
            failureReason = "Track stripping removed every transform track";
            return false;
        }

        var keptTrackIndices = ArrayPool<int>.Shared.Rent(keptTrackCount);
        var keptBoneIndices = ArrayPool<short>.Shared.Rent(keptTrackCount);
        try
        {
            var keptIndex = 0;
            for (int i = 0; i < transformTrackToBoneIndices.Length; i++)
            {
                var rawIndex = transformTrackToBoneIndices[i];
                if (rawIndex < 0 || rawIndex >= targetBoneCount)
                    continue;

                keptTrackIndices[keptIndex] = i;
                keptBoneIndices[keptIndex] = rawIndex;
                keptIndex++;
            }

            stripPlan = new TargetTrackStripPlan(keptTrackIndices, keptBoneIndices, keptTrackCount, removedTrackCount);
            return true;
        }
        catch
        {
            ArrayPool<int>.Shared.Return(keptTrackIndices);
            ArrayPool<short>.Shared.Return(keptBoneIndices);
            throw;
        }
    }

    private unsafe bool TryStripUnsupportedTracksTargetOnly(
        hkaAnimationBinding* binding,
        PapBindingMetadata bindingMetadata,
        SkeletonDefinition targetDefinition,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        ReadOnlySpan<int> keptTrackIndices,
        ReadOnlySpan<short> keptBoneIndices,
        RebuildScope scope,
        out string failureReason)
    {
        if (!CanStripBindingTracks(binding, scope.SharedInterleavedAnimations, out failureReason))
            return false;

        var animation = binding->Animation.ptr;

        if (animation->Type == hkaAnimation.AnimationType.InterleavedAnimation)
        {
            return TryStripUnsupportedInterleavedTracksTargetOnly(
                binding,
                animation,
                keptTrackIndices,
                keptBoneIndices,
                scope.AnnotationRepair,
                out failureReason);
        }

        if (!IsTrackStrippableCompressedAnimationType(animation->Type))
        {
            failureReason = $"Unsupported Havok animation type '{animation->Type}' for track stripping";
            return false;
        }

        return TryStripUnsupportedCompressedTracksTargetOnly(
            binding,
            animation,
            bindingMetadata,
            targetDefinition,
            incomingSklbFiles,
            keptTrackIndices,
            keptBoneIndices,
            scope,
            out failureReason);
    }

    internal static unsafe HashSet<nint> FindSharedInterleavedAnimations(hkaAnimationContainer* container)
    {
        Dictionary<nint, nint> owners = [];
        HashSet<nint> shared = [];
        for (int i = 0; i < container->Bindings.Length; ++i)
        {
            hkaAnimationBinding* binding = container->Bindings[i].ptr;
            if (binding == null || binding->Animation.ptr == null
                || binding->Animation.ptr->Type != hkaAnimation.AnimationType.InterleavedAnimation)
                continue;
            nint animation = (nint)binding->Animation.ptr;
            if (owners.TryGetValue(animation, out nint owner) && owner != (nint)binding)
                shared.Add(animation);
            else
                owners[animation] = (nint)binding;
        }
        return shared;
    }

    internal static unsafe bool CanStripBindingTracks(hkaAnimationBinding* binding,
        IReadOnlySet<nint> sharedInterleavedAnimations, out string failureReason)
    {
        failureReason = string.Empty;

        if (binding == null || binding->Animation.ptr == null)
        {
            failureReason = "Binding animation pointer was null";
            return false;
        }

        if (binding->PartitionIndices.Length != 0)
        {
            failureReason = "Track stripping cannot preserve skeleton partition selection";
            return false;
        }

        if (sharedInterleavedAnimations.Contains((nint)binding->Animation.ptr))
        {
            failureReason = "Track stripping cannot modify an interleaved animation shared by another binding";
            return false;
        }

        return true;
    }

    private static bool IsTrackStrippableCompressedAnimationType(hkaAnimation.AnimationType animationType)
        => animationType is hkaAnimation.AnimationType.SplineCompressedAnimation
            or hkaAnimation.AnimationType.QuantizedCompressedAnimation
            or hkaAnimation.AnimationType.PredictiveCompressedAnimation;

    // Spline decompresses without a skeleton. Predictive and quantized require
    // a skeleton with reference poses; a dummy skeleton is injected before the
    // conversion ctor (see TryStripUnsupportedCompressedTracksTargetOnly).
    private static bool IsDecompressibleViaConversionCtor(hkaAnimation.AnimationType animationType)
        => animationType is hkaAnimation.AnimationType.SplineCompressedAnimation
            or hkaAnimation.AnimationType.QuantizedCompressedAnimation
            or hkaAnimation.AnimationType.PredictiveCompressedAnimation;

    private static bool RequiresSkeletonForDecompression(hkaAnimation.AnimationType animationType)
        => animationType is hkaAnimation.AnimationType.PredictiveCompressedAnimation
            or hkaAnimation.AnimationType.QuantizedCompressedAnimation;

    internal static unsafe bool TryGetDecompressionPoseCount(hkaAnimation* animation, int mappedBoneCount,
        out int poseCount, out string failureReason)
    {
        poseCount = 0;
        failureReason = string.Empty;
        if (animation == null || mappedBoneCount < 0 || mappedBoneCount > short.MaxValue + 1
            || animation->NumberOfTransformTracks is < 0 or > short.MaxValue)
        {
            failureReason = "Invalid decompression transform counts";
            return false;
        }
        if (animation->NumberOfFloatTracks != 0)
        {
            failureReason = "Decompression requires reference floats that are not available";
            return false;
        }
        int encodedBones;
        int encodedFloats;
        SkeletonMappingValidationFailure failure;
        if (animation->Type == hkaAnimation.AnimationType.PredictiveCompressedAnimation)
        {
            var predictive = (HkaPredictiveCompressedAnimation*)animation;
            encodedBones = predictive->NumBones;
            encodedFloats = predictive->NumFloatSlots;
            if (predictive->IntData.Length < 0 || predictive->IntData.Length > predictive->IntData.Capacity
                || predictive->IntData.Length > 0 && predictive->IntData.Data == null)
            {
                failureReason = "Invalid predictive decompression integer data";
                return false;
            }
            if (!SkeletonMappingValidator.TryValidatePredictiveRotationTable(
                    new ReadOnlySpan<ushort>(predictive->IntData.Data, predictive->IntData.Length),
                    predictive->RotationIndicesOffset, encodedBones, false, out failure))
            {
                failureReason = failure.Reason;
                return false;
            }
        }
        else if (animation->Type == hkaAnimation.AnimationType.QuantizedCompressedAnimation)
        {
            hkArray<byte> data = ((HkaQuantizedCompressedAnimation*)animation)->Data;
            if (data.Length < 40 || data.Length > data.Capacity || data.Data == null)
            {
                failureReason = "Invalid quantized decompression data";
                return false;
            }
            ReadOnlySpan<byte> bytes = new(data.Data, data.Length);
            encodedBones = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]);
            encodedFloats = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
            if (!SkeletonMappingValidator.TryValidateQuantizedData(bytes, encodedBones, encodedFloats, out failure))
            {
                failureReason = failure.Reason;
                return false;
            }
        }
        else
        {
            failureReason = "Animation does not use a decompression reference pose";
            return false;
        }
        if (encodedBones is < 0 or > short.MaxValue || encodedFloats != 0)
        {
            failureReason = "Encoded decompression reference counts are not supported";
            return false;
        }
        poseCount = Math.Max(mappedBoneCount, Math.Max(encodedBones, animation->NumberOfTransformTracks));
        return true;
    }

    /// <summary>
    /// Allocates a minimal native hkaSkeleton with reference poses for decompression
    /// of predictive/quantized animations. Uses the target skeleton's reference poses for shared
    /// bone indices and identity transforms for excess bones that will be stripped.
    /// </summary>
    private static unsafe hkaSkeleton* AllocateDummySkeleton(
        ReadOnlySpan<hkQsTransformf> targetReferencePoses,
        int animBoneCount,
        PapRebuildAllocations allocations)
    {
        var skeleton = (hkaSkeleton*)allocations.Allocate(sizeof(hkaSkeleton));
        new Span<byte>(skeleton, sizeof(hkaSkeleton)).Clear();

        var poseCount = animBoneCount;
        var poseArray = (hkQsTransformf*)allocations.Allocate(checked(poseCount * sizeof(hkQsTransformf)));

        // Copy target reference poses for shared bones
        var sharedCount = Math.Min(targetReferencePoses.Length, poseCount);
        if (sharedCount > 0)
            targetReferencePoses[..sharedCount].CopyTo(new Span<hkQsTransformf>(poseArray, sharedCount));

        // Fill identity transforms for excess bones (these tracks get stripped anyway)
        var identityTransform = new hkQsTransformf
        {
            Translation = new hkVector4f { X = 0f, Y = 0f, Z = 0f, W = 0f },
            Rotation = new hkQuaternionf { X = 0f, Y = 0f, Z = 0f, W = 1f },
            Scale = new hkVector4f { X = 1f, Y = 1f, Z = 1f, W = 0f },
        };
        for (var i = sharedCount; i < poseCount; i++)
            poseArray[i] = identityTransform;

        skeleton->ReferencePose.Data = poseArray;
        skeleton->ReferencePose.Length = poseCount;
        skeleton->ReferencePose.CapacityAndFlags = poseCount | unchecked((int)hkArray<hkQsTransformf>.hkArrayFlags.DontDeallocate);

        return skeleton;
    }

    /// <summary>
    /// Returns a pointer to the m_skeleton field within a predictive or quantized animation,
    /// or null if the animation type doesn't have one. Used by Set/Clear helpers.
    /// </summary>
    private static unsafe hkaSkeleton** GetAnimationSkeletonField(hkaAnimation* animation)
        => animation->Type switch
        {
            hkaAnimation.AnimationType.PredictiveCompressedAnimation
                => &((HkaPredictiveCompressedAnimation*)animation)->Skeleton,
            hkaAnimation.AnimationType.QuantizedCompressedAnimation
                => &((HkaQuantizedCompressedAnimation*)animation)->Skeleton,
            _ => null,
        };

    /// <summary>
    /// Sets m_skeleton on a predictive/quantized animation.
    /// Returns false if the field was unexpectedly non-null (offset validation safety check).
    /// </summary>
    private static unsafe bool TrySetAnimationSkeletonPointer(
        hkaAnimation* animation,
        hkaSkeleton* skeleton,
        ILogger logger)
    {
        var field = GetAnimationSkeletonField(animation);
        if (field == null)
            return false;

        if (*field != null)
        {
            logger.LogWarning(
                "[PapStrip] m_skeleton for {type} was non-null (0x{value:X}); aborting skeleton injection",
                animation->Type, (nint)(*field));
            return false;
        }

        *field = skeleton;
        return true;
    }

    private static unsafe void ClearAnimationSkeletonPointer(hkaAnimation* animation)
    {
        var field = GetAnimationSkeletonField(animation);
        if (field != null)
            *field = null;
    }

    private unsafe bool TryStripUnsupportedCompressedTracksTargetOnly(
        hkaAnimationBinding* binding,
        hkaAnimation* sourceAnimation,
        PapBindingMetadata bindingMetadata,
        SkeletonDefinition targetDefinition,
        IReadOnlyCollection<AnimationSkeletonSourceFile> incomingSklbFiles,
        ReadOnlySpan<int> keptTrackIndices,
        ReadOnlySpan<short> keptBoneIndices,
        RebuildScope scope,
        out string failureReason)
    {
        failureReason = string.Empty;

        if (_havokInterleavedAnimationVtbl == IntPtr.Zero)
        {
            failureReason = "Compressed PAP track stripping is unavailable because the Havok interleaved animation vtable was not resolved";
            return false;
        }

        if (!IsDecompressibleViaConversionCtor(sourceAnimation->Type))
        {
            failureReason = $"Animation type '{sourceAnimation->Type}' ({sourceAnimation->NumberOfTransformTracks} tracks, max bone {bindingMetadata.MaxTransformBoneIndex}, target {targetDefinition.BoneCount} bones) cannot be decompressed via conversion ctor";
            _logger.LogDebug("[PapStrip] {reason}", failureReason);
            return false;
        }

        // For predictive/quantized, inject a dummy skeleton with target reference poses
        // so sampleTracks can resolve reference-pose-relative compressed data.
        hkaSkeleton* dummySkeleton = null;
        if (RequiresSkeletonForDecompression(sourceAnimation->Type))
        {
            if (!TryGetSkeletonReferencePosesOnFrameworkThread(targetDefinition, incomingSklbFiles,
                    out var targetReferencePoses, out failureReason))
            {
                _logger.LogDebug("[PapStrip] {reason}", failureReason);
                return false;
            }

            if (!TryGetDecompressionPoseCount(sourceAnimation, bindingMetadata.MaxTransformBoneIndex + 1,
                    out int referenceCount, out failureReason))
                return false;
            dummySkeleton = AllocateDummySkeleton(targetReferencePoses, referenceCount, scope.Allocations);

            if (!TrySetAnimationSkeletonPointer(sourceAnimation, dummySkeleton, _logger))
            {
                failureReason = $"Skeleton pointer lookup failed for '{sourceAnimation->Type}'";
                return false;
            }
        }

        HkaInterleavedUncompressedAnimation* interleavedAnimation;
        bool decompressSuccess;
        try
        {
            decompressSuccess = TryDecompressCompressedAnimationToInterleaved(
                binding,
                sourceAnimation,
                scope.Allocations,
                out interleavedAnimation,
                out failureReason);
        }
        finally
        {
            if (dummySkeleton != null)
            {
                ClearAnimationSkeletonPointer(sourceAnimation);
                scope.Allocations.Release((nint)dummySkeleton->ReferencePose.Data);
                scope.Allocations.Release((nint)dummySkeleton);
            }
        }

        if (!decompressSuccess)
        {
            _logger.LogDebug("[PapStrip] decompression failed: {reason}", failureReason);
            return false;
        }

        if (!TryStripUnsupportedInterleavedTracksTargetOnly(
                binding,
                (hkaAnimation*)interleavedAnimation,
                keptTrackIndices,
                keptBoneIndices,
                scope.AnnotationRepair,
                out failureReason))
        {
            _logger.LogDebug("[PapStrip] interleaved track strip failed: {reason}", failureReason);
            return false;
        }

        if (!TryReplaceBindingAnimationWithCompressedSalvageOutput(
                scope.Replacements,
                binding,
                sourceAnimation->Type,
                interleavedAnimation,
                scope.Allocations,
                out failureReason))
        {
            _logger.LogDebug("[PapStrip] recompression failed: {reason}", failureReason);
            return false;
        }

        if (binding->Animation.ptr != (hkaAnimation*)interleavedAnimation)
        {
            if (interleavedAnimation->Animation.AnnotationTracks.Data != null)
                scope.AnnotationRepair.RestoreLatest((hkaAnimation*)interleavedAnimation);
            scope.Allocations.Release((nint)interleavedAnimation->Animation.AnnotationTracks.Data);
            scope.Allocations.Release((nint)interleavedAnimation->Transforms.Data);
            scope.Allocations.Release((nint)interleavedAnimation->Floats.Data);
            scope.Allocations.Release((nint)interleavedAnimation);
        }

        return true;
    }

    /// <summary> converts validated animation data after any required reference pose has been attached </summary>
    private unsafe bool TryDecompressCompressedAnimationToInterleaved(
        hkaAnimationBinding* binding,
        hkaAnimation* sourceAnimation,
        PapRebuildAllocations allocations,
        out HkaInterleavedUncompressedAnimation* interleavedAnimation,
        out string failureReason)
    {
        interleavedAnimation = null;
        failureReason = string.Empty;

        if (!TryGetDecompressedAnimationBytes(sourceAnimation, out long outputBytes, out failureReason))
            return false;

        allocations.EnsureAvailable(checked(2 * outputBytes
            + 2L * sizeof(HkaInterleavedUncompressedAnimation)
            + 2L * sourceAnimation->AnnotationTracks.Length * sizeof(hkaAnnotationTrack)));

        if (_havokInterleavedConversionCtor is null || _havokInterleavedDtor is null)
        {
            failureReason = "Compressed animation decompression unavailable: conversion constructor or destructor was not resolved";
            return false;
        }

        if (_havokInterleavedAnimationVtbl == IntPtr.Zero)
        {
            failureReason = "Compressed animation decompression unavailable: interleaved vtable was not resolved";
            return false;
        }

        // Allocate a temporary struct for the native ctor to fill. The ctor will internally
        // allocate Transforms/Floats arrays through the Havok allocator. We copy them
        // below and then free them via the dtor.
        var tempSize = Marshal.SizeOf<HkaInterleavedUncompressedAnimation>();
        var tempPtr = (HkaInterleavedUncompressedAnimation*)Marshal.AllocHGlobal(tempSize);

        try
        {
            *tempPtr = default;

            _havokInterleavedConversionCtor(tempPtr, sourceAnimation);

            var transformCount = tempPtr->Transforms.Length;
            var floatCount = tempPtr->Floats.Length;

            if (transformCount <= 0)
            {
                failureReason = "Conversion constructor produced no transform data";
                return false;
            }

            allocations.EnsureAvailable(checked(2 * (48L * transformCount + 4L * floatCount
                + (long)sourceAnimation->AnnotationTracks.Length * sizeof(hkaAnnotationTrack) + tempSize)));

            var transformSpan = new ReadOnlySpan<hkQsTransformf>(tempPtr->Transforms.Data, transformCount);
            var floatSpan = floatCount > 0
                ? new ReadOnlySpan<float>(tempPtr->Floats.Data, floatCount)
                : [];
            var annotationCount = sourceAnimation->AnnotationTracks.Length;
            var annotationSpan = annotationCount > 0
                ? new ReadOnlySpan<hkaAnnotationTrack>(sourceAnimation->AnnotationTracks.Data, annotationCount)
                : [];

            var flags = (uint)binding->TransformTrackToBoneIndices.Flags;

            // Build our own interleaved struct with copied data. We set each
            // field individually rather than struct-copying *tempPtr, because
            // the native ctor populates MemSizeAndRefCount, which corrupts
            // Havok's serializer if carried over to a non-Havok-managed
            // allocation.
            interleavedAnimation = (HkaInterleavedUncompressedAnimation*)allocations.Allocate(tempSize);
            *interleavedAnimation = default;

            interleavedAnimation->Animation.VirtualTable = (hkaAnimation.hkaAnimationVirtualTable*)_havokInterleavedAnimationVtbl;
            interleavedAnimation->Animation.Type = hkaAnimation.AnimationType.InterleavedAnimation;
            interleavedAnimation->Animation.Duration = tempPtr->Animation.Duration;
            interleavedAnimation->Animation.NumberOfTransformTracks = tempPtr->Animation.NumberOfTransformTracks;
            interleavedAnimation->Animation.NumberOfFloatTracks = tempPtr->Animation.NumberOfFloatTracks;
            interleavedAnimation->Animation.ExtractedMotion = tempPtr->Animation.ExtractedMotion;
            interleavedAnimation->Animation.AnnotationTracks = CreateArray(flags, annotationSpan, allocations);
            interleavedAnimation->Transforms = CreateArray(flags, transformSpan, allocations);
            interleavedAnimation->Floats = CreateArray(flags, floatSpan, allocations);

            // Null out ExtractedMotion on the temp before the dtor runs because we've taken
            // ownership of the raw pointer. The dtor calls RemoveReference on hkRefPtr
            // members, which would free the motion object and leave our copy dangling.
            tempPtr->Animation.ExtractedMotion = default;

            return true;
        }
        catch (Exception ex)
        {
            failureReason = ex is InvalidDataException ? ex.Message
                : $"Failed to decompress animation via conversion constructor: {ex.GetType().Name}";
            return false;
        }
        finally
        {
            // Free the Havok-allocated internal arrays. The dtor with flags=0 runs cleanup
            // (frees Transforms/Floats arrays via the Havok allocator) but does not attempt
            // to free the struct itself, which we allocated via Marshal.
            if (_havokInterleavedDtor is not null && tempPtr->Animation.VirtualTable != null)
                _havokInterleavedDtor(tempPtr, 0);

            Marshal.FreeHGlobal((IntPtr)tempPtr);
        }
    }

    internal static unsafe bool CanAllocateDecompressedAnimation(hkaAnimation* animation, out string failureReason)
        => TryGetDecompressedAnimationBytes(animation, out _, out failureReason);

    internal static unsafe bool TryGetDecompressedAnimationBytes(hkaAnimation* animation, out long outputBytes, out string failureReason)
    {
        outputBytes = 0;
        failureReason = string.Empty;
        if (animation == null || animation->NumberOfTransformTracks is <= 0 or > short.MaxValue
            || animation->NumberOfFloatTracks is < 0 or > short.MaxValue)
        {
            failureReason = "Invalid decompression track counts";
            return false;
        }
        int frames;
        switch (animation->Type)
        {
            case hkaAnimation.AnimationType.SplineCompressedAnimation:
                frames = ((HkaSplineCompressedAnimation*)animation)->NumFrames;
                break;
            case hkaAnimation.AnimationType.PredictiveCompressedAnimation:
                frames = ((HkaPredictiveCompressedAnimation*)animation)->NumFrames;
                break;
            case hkaAnimation.AnimationType.QuantizedCompressedAnimation:
                hkArray<byte> data = ((HkaQuantizedCompressedAnimation*)animation)->Data;
                if (data.Data == null || data.Length < 8 || data.Length > data.Capacity)
                {
                    failureReason = "Invalid quantized decompression header";
                    return false;
                }
                frames = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(data.Data + 6, 2));
                break;
            default:
                failureReason = "Unsupported decompression animation type";
                return false;
        }
        outputBytes = frames * (48L * animation->NumberOfTransformTracks + 4L * animation->NumberOfFloatTracks);
        if (frames < 2 || outputBytes > MaxHavokPayloadBytes)
        {
            failureReason = "Decompressed animation exceeds the supported frame or byte budget";
            return false;
        }
        return true;
    }

    private static unsafe bool TryLoadPapHavokResourceFromBytes(
        PreparedPapHavok havokBytes,
        out hkResource* resource,
        out string failureReason)
    {
        return TryLoadHavokResourceFromBytes(havokBytes.Bytes, out resource, out failureReason);
    }

    private static unsafe bool TryLoadHavokResourceFromBytes(
        ReadOnlySpan<byte> havokBytes,
        out hkResource* resource,
        out string failureReason)
    {
        resource = null;
        if (!TryValidateHavokPayload(havokBytes, out failureReason))
            return false;

        try
        {
            hkSerializeUtil.LoadOptions loadOptions = default;
            loadOptions.TypeInfoRegistry = hkBuiltinTypeRegistry.Instance()->GetTypeInfoRegistry();
            loadOptions.ClassNameRegistry = hkBuiltinTypeRegistry.Instance()->GetClassNameRegistry();
            loadOptions.Flags = new hkFlags<hkSerializeUtil.LoadOptionBits, int>
            {
                Storage = (int)hkSerializeUtil.LoadOptionBits.Default
            };

            hkSerializeUtil.ErrorDetails errorDetails = default;
            fixed (byte* data = havokBytes)
            {
                hkIstream* inputStream = stackalloc hkIstream[1];
                inputStream->Ctor3(data, havokBytes.Length);

                try
                {
                    if (inputStream->StreamReader.ptr == null)
                    {
                        failureReason = "Could not create Havok memory stream";
                        return false;
                    }

                    resource = hkSerializeUtil.Load(inputStream->StreamReader.ptr, &errorDetails, &loadOptions);
                }
                finally
                {
                    inputStream->Dtor();
                }
            }

            if (resource == null)
            {
                failureReason = FormatHavokLoadFailure(errorDetails);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not load Havok resource: {ex.GetType().Name}";
            return false;
        }
    }

    private static bool TryValidateHavokPayload(ReadOnlySpan<byte> havokBytes, out string failureReason)
    {
        failureReason = string.Empty;

        if (havokBytes.Length < HavokBinaryHeaderSize)
        {
            failureReason = $"HKX payload is truncated ({havokBytes.Length} bytes)";
            return false;
        }

        if (havokBytes.Length > MaxHavokPayloadBytes)
        {
            failureReason = $"HKX payload is too large ({havokBytes.Length} bytes)";
            return false;
        }

        var firstMagic = BinaryPrimitives.ReadUInt32LittleEndian(havokBytes[..4]);
        var secondMagic = BinaryPrimitives.ReadUInt32LittleEndian(havokBytes[4..8]);
        if ((firstMagic == HavokPackfileMagic0 && secondMagic == HavokPackfileMagic1)
            || (firstMagic == HavokTagfileMagic0 && secondMagic == HavokTagfileMagic1))
        {
            return true;
        }

        var start = 0;
        while (start < havokBytes.Length && char.IsWhiteSpace((char)havokBytes[start]))
            start++;

        havokBytes = havokBytes[start..];
        if (havokBytes.StartsWith("<?xml"u8) || havokBytes.StartsWith("<hkpackfile"u8))
            return true;

        failureReason = "HKX payload did not start with a recognized Havok packfile header";
        return false;
    }

    private static string FormatHavokLoadFailure(hkSerializeUtil.ErrorDetails errorDetails)
    {
        if (errorDetails.Id.Value == hkSerializeUtil.ErrorDetails.ErrorId.None)
            return "Could not load Havok resource";

        var message = errorDetails.DefaultMessage.String;
        return string.IsNullOrWhiteSpace(message)
            ? $"Could not load Havok resource: {errorDetails.Id.Value}"
            : $"Could not load Havok resource: {errorDetails.Id.Value}: {message}";
    }

    private static unsafe bool TryGetHavokAnimationContainer(
        hkResource* resource,
        out hkRootLevelContainer* rootContainer,
        out hkaAnimationContainer* animationContainer,
        out string failureReason)
    {
        rootContainer = null;
        animationContainer = null;
        failureReason = string.Empty;

        if (resource == null)
        {
            failureReason = "Havok resource pointer was null";
            return false;
        }

        var rootLevelName = @"hkRootLevelContainer"u8;
        fixed (byte* rootLevelPtr = rootLevelName)
        {
            rootContainer = (hkRootLevelContainer*)resource->GetContentsPointer(
                rootLevelPtr,
                hkBuiltinTypeRegistry.Instance()->GetTypeInfoRegistry());
            if (rootContainer == null)
            {
                failureReason = "Havok root container was missing";
                return false;
            }

            animationContainer = FindHavokAnimationContainer(rootContainer);
            if (animationContainer != null)
                return true;

            failureReason = "Havok animation container was missing";
            return false;
        }
    }

    internal static unsafe hkaAnimationContainer* FindHavokAnimationContainer(hkRootLevelContainer* rootContainer)
    {
        return (hkaAnimationContainer*)rootContainer->findObjectByType("hkaAnimationContainer", null);
    }

    private unsafe bool TryCreateSplineCompressedAnimation(
        HkaInterleavedUncompressedAnimation* interleavedAnimation,
        PapRebuildAllocations allocations,
        out HkaSplineCompressedAnimation* splineAnimation,
        out string failureReason)
    {
        splineAnimation = null;
        failureReason = string.Empty;

        if (_havokSplineCtor is null)
        {
            failureReason = "Havok spline animation constructor was not resolved";
            return false;
        }

        // Same pattern as TryDecompressCompressedAnimationToInterleaved: call the native
        // ctor on a temp struct, copy all data to Marshal memory, dtor the temp.
        var tempSize = Marshal.SizeOf<HkaSplineCompressedAnimation>();
        var tempPtr = (HkaSplineCompressedAnimation*)Marshal.AllocHGlobal(tempSize);

        try
        {
            *tempPtr = default;
            _havokSplineCtor(tempPtr, interleavedAnimation);

            long outputBytes = checked((long)tempPtr->Data.Length + tempSize
                + 4L * (tempPtr->BlockOffsets.Length + (long)tempPtr->FloatBlockOffsets.Length
                    + tempPtr->TransformOffsets.Length + tempPtr->FloatOffsets.Length)
                + (long)interleavedAnimation->Animation.AnnotationTracks.Length * sizeof(hkaAnnotationTrack));
            allocations.EnsureAvailable(checked(2 * outputBytes));

            // Same as interleaved: must set fields individually to avoid carrying over
            // hkReferencedObject runtime fields from the native ctor.
            splineAnimation = (HkaSplineCompressedAnimation*)allocations.Allocate(tempSize);
            *splineAnimation = default;

            // Base animation fields
            splineAnimation->Animation.VirtualTable = tempPtr->Animation.VirtualTable;
            splineAnimation->Animation.Type = tempPtr->Animation.Type;
            splineAnimation->Animation.Duration = tempPtr->Animation.Duration;
            splineAnimation->Animation.NumberOfTransformTracks = tempPtr->Animation.NumberOfTransformTracks;
            splineAnimation->Animation.NumberOfFloatTracks = tempPtr->Animation.NumberOfFloatTracks;
            splineAnimation->Animation.ExtractedMotion = tempPtr->Animation.ExtractedMotion;

            var flags = (uint)hkArray<byte>.hkArrayFlags.DontDeallocate;
            var annotationCount = interleavedAnimation->Animation.AnnotationTracks.Length;
            splineAnimation->Animation.AnnotationTracks = CreateArray(flags,
                annotationCount > 0
                    ? new ReadOnlySpan<hkaAnnotationTrack>(interleavedAnimation->Animation.AnnotationTracks.Data, annotationCount)
                    : [],
                allocations);

            // Spline scalar fields
            splineAnimation->NumFrames = tempPtr->NumFrames;
            splineAnimation->NumBlocks = tempPtr->NumBlocks;
            splineAnimation->MaxFramesPerBlock = tempPtr->MaxFramesPerBlock;
            splineAnimation->MaskAndQuantizationSize = tempPtr->MaskAndQuantizationSize;
            splineAnimation->BlockDuration = tempPtr->BlockDuration;
            splineAnimation->BlockInverseDuration = tempPtr->BlockInverseDuration;
            splineAnimation->FrameDuration = tempPtr->FrameDuration;
            splineAnimation->Endian = tempPtr->Endian;

            // copy native arrays before releasing the compression result and its input buffers
            splineAnimation->BlockOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->BlockOffsets.Data, tempPtr->BlockOffsets.Length), allocations);
            splineAnimation->FloatBlockOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->FloatBlockOffsets.Data, tempPtr->FloatBlockOffsets.Length), allocations);
            splineAnimation->TransformOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->TransformOffsets.Data, tempPtr->TransformOffsets.Length), allocations);
            splineAnimation->FloatOffsets = CreateArray(flags,
                new ReadOnlySpan<uint>(tempPtr->FloatOffsets.Data, tempPtr->FloatOffsets.Length), allocations);
            splineAnimation->Data = CreateArray(flags,
                new ReadOnlySpan<byte>(tempPtr->Data.Data, tempPtr->Data.Length), allocations);

            // Prevent dtor from RemoveReference'ing the motion object we took ownership of
            tempPtr->Animation.ExtractedMotion = default;

            return true;
        }
        catch (Exception ex)
        {
            failureReason = ex is InvalidDataException ? ex.Message
                : $"Could not recompress interleaved animation: {ex.GetType().Name}";
            return false;
        }
        finally
        {
            // Dtor frees Havok-allocated internal arrays. Reads the dtor from the
            // spline vtable (set by the ctor).
            if (tempPtr->Animation.VirtualTable != null)
            {
                var dtorAddress = Marshal.ReadIntPtr((IntPtr)tempPtr->Animation.VirtualTable);
                if (dtorAddress != IntPtr.Zero)
                {
                    var dtor = Marshal.GetDelegateForFunctionPointer<HavokInterleavedDtorDelegate>(dtorAddress);
                    dtor((HkaInterleavedUncompressedAnimation*)tempPtr, 0);
                }
            }

            Marshal.FreeHGlobal((IntPtr)tempPtr);
        }
    }
    private static void DeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static unsafe bool TryStripUnsupportedInterleavedTracksTargetOnly(
        hkaAnimationBinding* binding,
        hkaAnimation* animation,
        ReadOnlySpan<int> keptTrackIndices,
        ReadOnlySpan<short> keptBoneIndices,
        PapAnnotationRepair annotationRepair,
        out string failureReason)
    {
        failureReason = string.Empty;
        if (animation == null)
        {
            failureReason = "Binding animation pointer was null";
            return false;
        }

        if (animation->Type != hkaAnimation.AnimationType.InterleavedAnimation)
        {
            failureReason = $"Unsupported Havok animation type '{animation->Type}' for track stripping";
            return false;
        }

        var oldTrackCount = animation->NumberOfTransformTracks;
        if (oldTrackCount <= 0)
        {
            failureReason = "Interleaved animation had no transform tracks";
            return false;
        }

        if (binding->TransformTrackToBoneIndices.Length != oldTrackCount)
        {
            failureReason = $"Binding transform-track count {binding->TransformTrackToBoneIndices.Length} did not match animation track count {oldTrackCount}";
            return false;
        }

        if (keptTrackIndices.Length == 0)
        {
            failureReason = "Track stripping removed every transform track";
            return false;
        }

        var interleaved = (HkaInterleavedUncompressedAnimation*)animation;
        if (interleaved->Transforms.Length % oldTrackCount != 0)
        {
            failureReason = $"Interleaved transform buffer length {interleaved->Transforms.Length} was not divisible by track count {oldTrackCount}";
            return false;
        }

        var frameCount = interleaved->Transforms.Length / oldTrackCount;
        var compactedTransformCount = frameCount * keptTrackIndices.Length;

        if (!annotationRepair.TryRemap(animation, keptTrackIndices, oldTrackCount, out failureReason))
            return false;

        var transforms = interleaved->Transforms.Data;
        var compactedIdx = 0;
        for (int frame = 0; frame < frameCount; frame++)
        {
            var frameOffset = frame * oldTrackCount;
            for (int trackIndex = 0; trackIndex < keptTrackIndices.Length; trackIndex++)
                transforms[compactedIdx++] = transforms[frameOffset + keptTrackIndices[trackIndex]];
        }
        interleaved->Transforms.Length = compactedTransformCount;

        var trackToBone = binding->TransformTrackToBoneIndices.Data;
        for (int i = 0; i < keptBoneIndices.Length; i++)
            trackToBone[i] = keptBoneIndices[i];
        binding->TransformTrackToBoneIndices.Length = keptBoneIndices.Length;

        animation->NumberOfTransformTracks = keptTrackIndices.Length;
        return true;
    }

    private unsafe bool TryReplaceBindingAnimationWithCompressedSalvageOutput(
        PapAnimationReplacement replacements,
        hkaAnimationBinding* binding,
        hkaAnimation.AnimationType sourceAnimationType,
        HkaInterleavedUncompressedAnimation* interleavedAnimation,
        PapRebuildAllocations allocations,
        out string failureReason)
    {
        var outputKind = SelectCompressedSalvageOutputKind(sourceAnimationType);
        if (outputKind == CompressedSalvageOutputKind.Spline)
        {
            if (!TryCreateSplineCompressedAnimation(interleavedAnimation, allocations, out var splineAnimation, out failureReason))
                return false;

            return replacements.TryReplace(
                binding,
                (hkaAnimation*)splineAnimation,
                out failureReason);
        }

        return replacements.TryReplace(
            binding,
            (hkaAnimation*)interleavedAnimation,
            out failureReason);
    }

    private CompressedSalvageOutputKind SelectCompressedSalvageOutputKind(hkaAnimation.AnimationType sourceAnimationType)
        => sourceAnimationType == hkaAnimation.AnimationType.SplineCompressedAnimation && _havokSplineCtor is not null
            ? CompressedSalvageOutputKind.Spline
            : CompressedSalvageOutputKind.Interleaved;

    private static unsafe hkArray<T> CreateArray<T>(
        uint flags,
        ReadOnlySpan<T> data,
        PapRebuildAllocations allocations)
        where T : unmanaged
    {
        var count = data.Length;
        IntPtr arrayPtr = IntPtr.Zero;

        if (count > 0)
        {
            var elementSize = Marshal.SizeOf<T>();
            arrayPtr = allocations.Allocate(checked(elementSize * count));

            var destination = new Span<T>((void*)arrayPtr, count);
            data.CopyTo(destination);
        }

        // *We* allocate and deallocate Data with Marshal. Tell Havok not to touch it.
        const uint dontDeallocate = (uint)hkArray<T>.hkArrayFlags.DontDeallocate;

        return new hkArray<T>
        {
            CapacityAndFlags = (int)(flags | dontDeallocate | (uint)count),
            Length = count,
            Data = (T*)arrayPtr
        };
    }

    private static unsafe bool TrySaveHavokContainerToBytes(
        hkRootLevelContainer* container,
        string outputPath,
        out byte[]? havokBytes,
        out string failureReason)
    {
        havokBytes = null;
        failureReason = string.Empty;

        try
        {
            hkResult result = new() { Result = hkResult.hkResultEnum.Failure };
            var rootLevelName = @"hkRootLevelContainer"u8;
            fixed (byte* n1 = rootLevelName)
            {
                var className = hkBuiltinTypeRegistry.Instance()->GetClassNameRegistry()->GetClassByName(n1);
                if (className == null)
                {
                    failureReason = "Could not resolve Havok root container class";
                    return false;
                }

                var oStream = stackalloc hkOstream[1];
                oStream->Ctor(outputPath);

                try
                {
                    hkSerializeUtil.SaveOptions saveOptions = default;
                    saveOptions.Flags = new hkFlags<hkSerializeUtil.SaveOptionBits, int>
                    {
                        Storage = (int)hkSerializeUtil.SaveOptionBits.Default
                    };

                    hkSerializeUtil.Save(&result, container, className, oStream->StreamWriter.ptr, saveOptions);
                }
                finally
                {
                    oStream->Dtor();
                }
            }

            return TryReadSavedHavokPayload(outputPath, result.Result, out havokBytes, out failureReason);
        }
        catch (Exception ex)
        {
            failureReason = $"Could not save rebuilt Havok payload: {ex.GetType().Name}";
            return false;
        }
    }

    internal static bool TryReadSavedHavokPayload(string outputPath, hkResult.hkResultEnum saveResult,
        out byte[]? havokBytes, out string failureReason)
    {
        havokBytes = null;
        failureReason = string.Empty;
        if (saveResult != hkResult.hkResultEnum.Success)
        {
            failureReason = "Havok serialization failed";
            return false;
        }

        try
        {
            using FileStream stream = File.Open(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length <= 8)
            {
                failureReason = "Rebuilt Havok payload was empty";
                return false;
            }
            if (length > AnimationGuardPolicy.MaximumPapBytes)
            {
                failureReason = "Rebuilt Havok payload exceeds the validation byte budget";
                return false;
            }

            byte[] bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            havokBytes = bytes;
            return true;
        }
        catch (Exception ex)
        {
            failureReason = $"Could not read rebuilt Havok payload: {ex.GetType().Name}";
            return false;
        }
    }
}
