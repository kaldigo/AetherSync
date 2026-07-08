using LightlessSync.Services;

namespace LightlessSync.LightlessConfiguration.Configurations;

/// <summary>
/// Player Performance Configuration class representing the settings related to monitoring and managing player performance in the context of LightlessSync,
/// including thresholds for VRAM usage and triangle counts, auto-pause settings, texture optimization settings, model decimation settings, 
/// and tracking of auto-paused players and their history.
/// </summary>
public class PlayerPerformanceConfig : ILightlessConfiguration
{
    public int Version { get; set; } = 1;
    public bool ShowPerformanceIndicator { get; set; } = true;
    public bool ShowPerformanceUsageNextToName { get; set; } = false;
    public bool WarnOnExceedingThresholds { get; set; } = true;
    public bool WarnOnPreferredPermissionsExceedingThresholds { get; set; } = false;
    public int VRAMSizeWarningThresholdMiB { get; set; } = 375;
    public int TrisWarningThresholdThousands { get; set; } = 165;
    public bool AutoPausePlayersExceedingThresholds { get; set; } = false;
    public bool AutoPausePlayersWithPreferredPermissionsExceedingThresholds { get; set; } = false;
    public int VRAMSizeAutoPauseThresholdMiB { get; set; } = 550;
    public int TrisAutoPauseThresholdThousands { get; set; } = 250;
    public bool WarnOnExceedingHeightThresholds { get; set; } = false;
    public bool WarnOnPreferredPermissionsExceedingHeightThresholds { get; set; } = false;
    public bool AutoPausePlayersExceedingHeightThresholds { get; set; } = false;
    public bool AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds { get; set; } = false;
    public bool NotifyOnHeightAutoPause { get; set; } = true;
    public int HeightAutoPauseThresholdPercentV2 { get; set; } = 300;
    public bool HeightAutoPauseUseFixedHeightThreshold { get; set; } = false;
    public int HeightAutoPauseFixedHeightCentimetersV2 { get; set; } = 350;
    public HeightThresholdUnit HeightAutoPauseFixedHeightUnit { get; set; } = HeightThresholdUnit.Centimeters;
    public List<string> HeightAutoPauseIgnoredUIDs { get; set; } = [];
    public List<string> UIDsToIgnore { get; set; } = [];
    public bool PauseInInstanceDuty { get; set; } = false;
    public bool PauseWhilePerforming { get; set; } = true;
    public bool PauseInCombat { get; set; } = true;
    public bool EnableNonIndexTextureMipTrim { get; set; } = TextureOptimizationDefaults.EnableNonIndexTextureMipTrim;
    public bool EnableIndexTextureDownscale { get; set; } = TextureOptimizationDefaults.EnableIndexTextureDownscale;
    public int TextureDownscaleMaxDimension { get; set; } = TextureOptimizationDefaults.TextureDownscaleMaxDimension;
    public bool OnlyDownscaleUncompressedTextures { get; set; } = TextureOptimizationDefaults.OnlyDownscaleUncompressedTextures;
    public bool EnableUncompressedTextureCompression { get; set; } = TextureOptimizationDefaults.EnableUncompressedTextureCompression;
    public bool EnableGpuTextureProcessing { get; set; } = TextureOptimizationDefaults.EnableGpuTextureProcessing;
    public bool SkipUncompressedTextureCompressionMipMaps { get; set; } = TextureOptimizationDefaults.SkipUncompressedTextureCompressionMipMaps;
    public bool KeepOriginalTextureFiles { get; set; } = TextureOptimizationDefaults.KeepOriginalTextureFiles;
    public bool SkipTextureDownscaleForPreferredPairs { get; set; } = TextureOptimizationDefaults.SkipPreferredPairs;
    public bool OptimizeTexturesBeforeApply { get; set; } = TextureOptimizationDefaults.OptimizeTexturesBeforeApply;
    public int TextureQueueWorkerCount { get; set; } = OptimizationQueueThresholds.Defaults.TextureQueueWorkerCount;
    public int TextureDownscaleConcurrency { get; set; } = OptimizationQueueThresholds.Defaults.TextureDownscaleConcurrency;
    public int TextureCompressionConcurrency { get; set; } = OptimizationQueueThresholds.Defaults.TextureCompressionConcurrency;
    public bool EnableModelDecimation { get; set; } = ModelDecimationDefaults.EnableAutoDecimation;
    public int ModelDecimationTriangleThreshold { get; set; } = ModelDecimationDefaults.TriangleThreshold;
    public double ModelDecimationTargetRatio { get; set; } = ModelDecimationDefaults.TargetRatio;
    // legacy config key kept for backward compatibility
    public bool ModelDecimationNormalizeTangents { get; set; } = ModelDecimationDefaults.NormalizeTangents;
    public bool ModelDecimationAvoidBodyIntersection { get; set; } = ModelDecimationDefaults.AvoidBodyIntersection;
    public bool EnableGpuModelProcessing { get; set; } = ModelDecimationDefaults.EnableGpuProcessing;
    public ModelDecimationAdvancedSettings ModelDecimationAdvanced { get; set; } = new();
    public int BatchModelDecimationTriangleThreshold { get; set; } = ModelDecimationDefaults.BatchTriangleThreshold;
    public double BatchModelDecimationTargetRatio { get; set; } = ModelDecimationDefaults.BatchTargetRatio;
    // legacy config key kept for backward compatibility
    public bool BatchModelDecimationNormalizeTangents { get; set; } = ModelDecimationDefaults.BatchNormalizeTangents;
    public bool BatchModelDecimationAvoidBodyIntersection { get; set; } = ModelDecimationDefaults.BatchAvoidBodyIntersection;
    public bool ShowBatchModelDecimationWarning { get; set; } = ModelDecimationDefaults.ShowBatchDecimationWarning;
    public bool KeepOriginalModelFiles { get; set; } = ModelDecimationDefaults.KeepOriginalModelFiles;
    public bool SkipModelDecimationForPreferredPairs { get; set; } = ModelDecimationDefaults.SkipPreferredPairs;
    public int ModelQueueWorkerCount { get; set; } = OptimizationQueueThresholds.Defaults.ModelQueueWorkerCount;
    public int ModelDecimationConcurrency { get; set; } = OptimizationQueueThresholds.Defaults.ModelDecimationConcurrency;
    public bool ModelDecimationAllowBody { get; set; } = ModelDecimationDefaults.AllowBody;
    public bool ModelDecimationAllowFaceHead { get; set; } = ModelDecimationDefaults.AllowFaceHead;
    public bool ModelDecimationAllowTail { get; set; } = ModelDecimationDefaults.AllowTail;
    public bool ModelDecimationAllowClothing { get; set; } = ModelDecimationDefaults.AllowClothing;
    public bool ModelDecimationAllowAccessories { get; set; } = ModelDecimationDefaults.AllowAccessories;

    // Auto-pause related settings and data structures for tracking auto-paused players and their history
    public int AutoPauseExpirationHours { get; set; } = 0;
    // Grace period (in minutes) after manually unpausing a player during which threshold auto-pause is suppressed. 0 = disabled.
    public int AutoPauseGracePeriodMinutes { get; set; } = 0;
    public Dictionary<string, DateTime> AutoPausedPlayers { get; set; } = new(StringComparer.Ordinal);
    public List<AutoPauseHistoryEntry> AutoPauseHistory { get; set; } = [];
}
