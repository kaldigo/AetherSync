using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData;

/// <summary> classifies penumbra mod changes for local outbound refresh handling </summary>
internal static class PenumbraModSettingRules
{
    /// <summary> checks whether this change can affect outbound penumbra state </summary>
    /// <param name="change">the penumbra change kind</param>
    /// <returns>true when paths and manipulations should be rebuilt from live penumbra data</returns>
    public static bool RequiresOutboundStateRefresh(ModSettingChange change)
        => change is ModSettingChange.Inheritance
            or ModSettingChange.EnableState
            or ModSettingChange.Priority
            or ModSettingChange.Setting
            or ModSettingChange.MultiInheritance
            or ModSettingChange.MultiEnableState
            or ModSettingChange.TemporaryMod
            or ModSettingChange.Edited
            or ModSettingChange.TemporarySetting;
}
