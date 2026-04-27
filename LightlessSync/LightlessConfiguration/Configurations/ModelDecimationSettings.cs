namespace LightlessSync.LightlessConfiguration.Configurations;

public static class ModelDecimationDefaults
{
    public const bool EnableAutoDecimation = false;
    public const int TriangleThreshold = 8_000;
    public const double TargetRatio = 0.8;
    // legacy default kept for backward compatibility
    public const bool NormalizeTangents = true;
    public const bool AvoidBodyIntersection = true;
    public const bool EnableGpuProcessing = true;

    /// <summary>Default triangle threshold for batch decimation (0 = no threshold).</summary>
    public const int BatchTriangleThreshold = 0;

    /// <summary>Default target triangle ratio for batch decimation.</summary>
    public const double BatchTargetRatio = 0.8;

    /// <summary>legacy default kept for backward compatibility</summary>
    public const bool BatchNormalizeTangents = true;

    /// <summary>Default body collision guard toggle for batch decimation.</summary>
    public const bool BatchAvoidBodyIntersection = true;

    /// <summary>Default display for the batch decimation warning overlay.</summary>
    public const bool ShowBatchDecimationWarning = true;

    public const bool KeepOriginalModelFiles = true;
    public const bool SkipPreferredPairs = true;
    public const bool AllowBody = false;
    public const bool AllowFaceHead = false;
    public const bool AllowTail = false;
    public const bool AllowClothing = true;
    public const bool AllowAccessories = true;
}

public sealed class ModelDecimationAdvancedSettings
{
    /// <summary>Minimum triangles per connected component before skipping decimation.</summary>
    public const int DefaultMinComponentTriangles = 6;

    /// <summary>Average-edge multiplier used to cap collapses.</summary>
    public const float DefaultMaxCollapseEdgeLengthFactor = 1.25f;

    /// <summary>Maximum normal deviation (degrees) allowed for a collapse.</summary>
    public const float DefaultNormalSimilarityThresholdDegrees = 60f;

    /// <summary>Minimum bone-weight overlap required to allow a collapse.</summary>
    public const float DefaultBoneWeightSimilarityThreshold = 0.85f;

    /// <summary>UV similarity threshold to protect seams.</summary>
    public const float DefaultUvSimilarityThreshold = 0.02f;

    /// <summary>UV seam cosine threshold for blocking seam collapses.</summary>
    public const float DefaultUvSeamAngleCos = 0.99f;

    /// <summary>Whether to block UV seam vertices from collapsing.</summary>
    public const bool DefaultBlockUvSeamVertices = true;

    /// <summary>Whether to allow collapses on boundary edges.</summary>
    public const bool DefaultAllowBoundaryCollapses = false;

    /// <summary>Body collision distance factor for the primary pass.</summary>
    public const float DefaultBodyCollisionDistanceFactor = 0.75f;

    /// <summary>Body collision distance factor for the relaxed fallback pass.</summary>
    public const float DefaultBodyCollisionNoOpDistanceFactor = 0.25f;

    /// <summary>Relax multiplier applied when the mesh is close to the body.</summary>
    public const float DefaultBodyCollisionAdaptiveRelaxFactor = 1.0f;

    /// <summary>Ratio of near-body vertices required to trigger relaxation.</summary>
    public const float DefaultBodyCollisionAdaptiveNearRatio = 0.4f;

    /// <summary>UV threshold for relaxed body-collision mode.</summary>
    public const float DefaultBodyCollisionAdaptiveUvThreshold = 0.08f;

    /// <summary>UV seam cosine threshold for relaxed body-collision mode.</summary>
    public const float DefaultBodyCollisionNoOpUvSeamAngleCos = 0.98f;

    /// <summary>Expansion factor for protected vertices near the body.</summary>
    public const float DefaultBodyCollisionProtectionFactor = 1.5f;

    /// <summary>Minimum ratio used when decimating the body proxy.</summary>
    public const float DefaultBodyProxyTargetRatioMin = 0.85f;

    /// <summary>Inflation applied to body collision distances.</summary>
    public const float DefaultBodyCollisionProxyInflate = 0.0005f;

    /// <summary>Body collision penetration factor used during collapse checks.</summary>
    public const float DefaultBodyCollisionPenetrationFactor = 0.75f;

    /// <summary>Minimum body collision distance threshold.</summary>
    public const float DefaultMinBodyCollisionDistance = 0.0001f;

    /// <summary>Minimum cell size for body collision spatial hashing.</summary>
    public const float DefaultMinBodyCollisionCellSize = 0.0001f;

    /// <summary>Whether to run the post-decimation output optimization pass.</summary>
    public const bool DefaultEnableOutputOptimization = true;

    /// <summary>Minimum triangles per connected component before skipping decimation.</summary>
    public int MinComponentTriangles { get; set; } = DefaultMinComponentTriangles;

    /// <summary>Average-edge multiplier used to cap collapses.</summary>
    public float MaxCollapseEdgeLengthFactor { get; set; } = DefaultMaxCollapseEdgeLengthFactor;

    /// <summary>Maximum normal deviation (degrees) allowed for a collapse.</summary>
    public float NormalSimilarityThresholdDegrees { get; set; } = DefaultNormalSimilarityThresholdDegrees;

    /// <summary>Minimum bone-weight overlap required to allow a collapse.</summary>
    public float BoneWeightSimilarityThreshold { get; set; } = DefaultBoneWeightSimilarityThreshold;

    /// <summary>UV similarity threshold to protect seams.</summary>
    public float UvSimilarityThreshold { get; set; } = DefaultUvSimilarityThreshold;

    /// <summary>UV seam cosine threshold for blocking seam collapses.</summary>
    public float UvSeamAngleCos { get; set; } = DefaultUvSeamAngleCos;

    /// <summary>Whether to block UV seam vertices from collapsing.</summary>
    public bool BlockUvSeamVertices { get; set; } = DefaultBlockUvSeamVertices;

    /// <summary>Whether to allow collapses on boundary edges.</summary>
    public bool AllowBoundaryCollapses { get; set; } = DefaultAllowBoundaryCollapses;

    /// <summary>Body collision distance factor for the primary pass.</summary>
    public float BodyCollisionDistanceFactor { get; set; } = DefaultBodyCollisionDistanceFactor;

    /// <summary>Body collision distance factor for the relaxed fallback pass.</summary>
    public float BodyCollisionNoOpDistanceFactor { get; set; } = DefaultBodyCollisionNoOpDistanceFactor;

    /// <summary>Relax multiplier applied when the mesh is close to the body.</summary>
    public float BodyCollisionAdaptiveRelaxFactor { get; set; } = DefaultBodyCollisionAdaptiveRelaxFactor;

    /// <summary>Ratio of near-body vertices required to trigger relaxation.</summary>
    public float BodyCollisionAdaptiveNearRatio { get; set; } = DefaultBodyCollisionAdaptiveNearRatio;

    /// <summary>UV threshold for relaxed body-collision mode.</summary>
    public float BodyCollisionAdaptiveUvThreshold { get; set; } = DefaultBodyCollisionAdaptiveUvThreshold;

    /// <summary>UV seam cosine threshold for relaxed body-collision mode.</summary>
    public float BodyCollisionNoOpUvSeamAngleCos { get; set; } = DefaultBodyCollisionNoOpUvSeamAngleCos;

    /// <summary>Expansion factor for protected vertices near the body.</summary>
    public float BodyCollisionProtectionFactor { get; set; } = DefaultBodyCollisionProtectionFactor;

    /// <summary>Minimum ratio used when decimating the body proxy.</summary>
    public float BodyProxyTargetRatioMin { get; set; } = DefaultBodyProxyTargetRatioMin;

    /// <summary>Inflation applied to body collision distances.</summary>
    public float BodyCollisionProxyInflate { get; set; } = DefaultBodyCollisionProxyInflate;

    /// <summary>Body collision penetration factor used during collapse checks.</summary>
    public float BodyCollisionPenetrationFactor { get; set; } = DefaultBodyCollisionPenetrationFactor;

    /// <summary>Minimum body collision distance threshold.</summary>
    public float MinBodyCollisionDistance { get; set; } = DefaultMinBodyCollisionDistance;

    /// <summary>Minimum cell size for body collision spatial hashing.</summary>
    public float MinBodyCollisionCellSize { get; set; } = DefaultMinBodyCollisionCellSize;

    /// <summary>Whether to run the post-decimation output optimization pass.</summary>
    public bool EnableOutputOptimization { get; set; } = DefaultEnableOutputOptimization;
}
