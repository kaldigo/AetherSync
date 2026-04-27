using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData;

/// <summary> classifies penumbra mod changes for local outbound refresh handling </summary>
internal static class PenumbraModSettingRules
{
    /// <summary> checks whether this change can affect outbound penumbra derived state </summary>
    /// <param name="change">the penumbra change kind</param>
    /// <returns>true when local outbound fragments should be rebuilt from live penumbra data</returns>
    public static bool RequiresOutboundFragmentRefresh(ModSettingChange change)
        => change is ModSettingChange.Inheritance
            or ModSettingChange.EnableState
            or ModSettingChange.Priority
            or ModSettingChange.Setting
            or ModSettingChange.MultiInheritance
            or ModSettingChange.MultiEnableState
            or ModSettingChange.TemporaryMod
            or ModSettingChange.Edited
            or ModSettingChange.TemporarySetting;

    /// <summary> checks whether this change should refresh outbound modded path state </summary>
    /// <param name="change">the penumbra change kind</param>
    /// <returns>true when outbound modded paths should be rebuilt</returns>
    public static bool RequiresOutboundModdedPathRefresh(ModSettingChange change)
        => change is ModSettingChange.Inheritance
            or ModSettingChange.EnableState
            or ModSettingChange.Priority
            or ModSettingChange.Setting
            or ModSettingChange.MultiInheritance
            or ModSettingChange.MultiEnableState
            or ModSettingChange.TemporaryMod
            or ModSettingChange.TemporarySetting;

    /// <summary> checks whether this change should refresh outbound manipulation state </summary>
    /// <param name="change">the penumbra change kind</param>
    /// <returns>true when outbound manipulation should be rebuilt</returns>
    public static bool RequiresOutboundManipulationRefresh(ModSettingChange change)
        => change is ModSettingChange.Edited;
}
