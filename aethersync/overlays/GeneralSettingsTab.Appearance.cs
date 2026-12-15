using AetherSync.PlayerData.Pairs;
using AetherSync.UI.FreyjaUI;
using AetherSync.UI.Style;
using Dalamud.Bindings.ImGui;

namespace AetherSync.UI.Settings.Tabs;

public sealed partial class GeneralSettingsTab
{
    private void DrawAetherformSection(string? selected)
    {
        using var section = BeginGeneralSection("Aetherform",selected);
        if (!section.Visible) return;
        var config = _ctx.ConfigService.Current;
        void Toggle(string text,bool value,Action<bool> save)
        {
            if (!UiSharedService.ToggleSwitch(text,ref value)) return;
            save(value);
            _ctx.ConfigService.Save();
        }
        Toggle("Native Aetherform integration",config.NativeAetherform,v => config.NativeAetherform = v);
        if (config.NativeAetherform)
        {
            Toggle("Reuse matching local Aetherform files",config.ReuseAetherformFiles,v => config.ReuseAetherformFiles = v);
            Toggle("Remember received clothing models",config.ReuseReceivedRefits,v => config.ReuseReceivedRefits = v);
        }
        ImGui.TextWrapped("Changes apply on the next sync. Only exact matches are eligible. Normal cache limits and file downloads still apply.");
        SubcategoryChip.Draw("This session", UIColors.Get("LightlessOrange"));
        ImGui.TextUnformatted($"Local AF matches  {AppearanceReuse.LocalHits:N0}    Clothing model hits  {AppearanceReuse.RefitHits:N0}");
        ImGui.TextUnformatted($"Models indexed  {AppearanceReuse.Indexed:N0}    Completed transfers  {AppearanceReuse.Completed:N0} / {AppearanceReuse.Requested:N0}");
        ImGui.TextUnformatted($"Local source data  {AppearanceReuse.LocalBytes / 1048576d:N1} MiB    Fallbacks  {AppearanceReuse.Misses:N0}");
        ImGui.TextUnformatted($"Corrective redraws  {AppearanceReuse.Corrections:N0}");
        ImGui.TextWrapped("Counts include compatible equipment from other mods. Local source size is measured before compression.");
        section.CloseWithSeparator(UIColors.Get("LightlessPurple"));
    }
}
