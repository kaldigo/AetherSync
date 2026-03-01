using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.UI.Style;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.UI.Settings;

public static class SettingsHelper
{
    public static Vector3 PackedColorToVector3(uint color)
        => new(
            (color & 0xFF) / 255f,
            ((color >> 8) & 0xFF) / 255f,
            ((color >> 16) & 0xFF) / 255f);

    public static uint Vector3ToPackedColor(Vector3 color)
    {
        static byte ToByte(float channel)
        {
            var scaled = MathF.Round(Math.Clamp(channel, 0f, 1f) * 255.0f);
            return (byte)Math.Clamp((int)scaled, 0, 255);
        }

        var r = ToByte(color.X);
        var g = ToByte(color.Y);
        var b = ToByte(color.Z);
        return (uint)(r | (g << 8) | (b << 16));
    }

    public static Vector4 PackedThemeColorToVector4(uint packed)
        => new(
            (packed & 0xFF) / 255f,
            ((packed >> 8) & 0xFF) / 255f,
            ((packed >> 16) & 0xFF) / 255f,
            ((packed >> 24) & 0xFF) / 255f);

    public static uint ThemeVector4ToPackedColor(Vector4 color)
    {
        static byte ToByte(float channel)
        {
            var scaled = MathF.Round(Math.Clamp(channel, 0f, 1f) * 255.0f);
            return (byte)Math.Clamp((int)scaled, 0, 255);
        }

        var r = ToByte(color.X);
        var g = ToByte(color.Y);
        var b = ToByte(color.Z);
        var a = ToByte(color.W);
        return (uint)(r | (g << 8) | (b << 16) | (a << 24));
    }

    public static DtrEntry.Colors SwapColorChannels(DtrEntry.Colors colors)
        => new(SwapColorChannels(colors.Foreground), SwapColorChannels(colors.Glow));

    public static uint SwapColorChannels(uint color)
    {
        if (color == 0)
            return 0;

        return ((color & 0xFFu) << 16) | (color & 0xFF00u) | ((color >> 16) & 0xFFu);
    }

    public static bool DrawDtrColorEditors(ref DtrEntry.Colors colors)
    {
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var foregroundColor = PackedColorToVector3(colors.Foreground);
        var glowColor = PackedColorToVector3(colors.Glow);

        const ImGuiColorEditFlags colorFlags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel;
        var changed = ImGui.ColorEdit3("###foreground", ref foregroundColor, colorFlags);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Foreground Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        changed |= ImGui.ColorEdit3("###glow", ref glowColor, colorFlags);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Glow Color - Set to pure black (#000000) to use the default color");

        if (changed)
            colors = new(Vector3ToPackedColor(foregroundColor), Vector3ToPackedColor(glowColor));

        return changed;
    }

    public static bool InputDtrColors(string label, ref DtrEntry.Colors colors)
    {
        using var id = ImRaii.PushId(label);
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var ret = DrawDtrColorEditors(ref colors);

        ImGui.SameLine(0.0f, innerSpacing);
        ImGui.TextUnformatted(label);

        return ret;
    }

    public static bool DrawStyleResetButton(string key, bool hasOverride, string? tooltipOverride = null)
    {
        using var id = ImRaii.PushId($"reset-{key}");
        using var disabled = ImRaii.Disabled(!hasOverride);
        var availableWidth = ImGui.GetContentRegionAvail().X;
        bool pressed = false;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button(FontAwesomeIcon.Undo.ToIconString(), new Vector2(availableWidth, 0)))
                pressed = true;
        }

        var tooltip = tooltipOverride ?? (hasOverride
            ? "Reset this style override to its default value."
            : "Value already matches the default.");
        UiSharedService.AttachToolTip(tooltip);
        return pressed;
    }

    public static void DrawEnabledDisabledText(bool enabled)
    {
        if (enabled)
        {
            ImGui.TextColored(UIColors.Get("LightlessGreen"), "Enabled");
        }
        else
        {
            ImGui.TextColored(UIColors.Get("DimRed"), "Disabled");
        }
    }

    public static string FormatTimestamp(DateTime? value)
    {
        return value is null ? "n/a" : value.Value.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);
    }

    public static string? FormatCountdown(double? remainingSeconds)
    {
        if (!remainingSeconds.HasValue)
            return "No";

        var secs = Math.Max(0, remainingSeconds.Value);
        var t = TimeSpan.FromSeconds(secs);

        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
    }

    public static string FormatBytes(long value) => value < 0 ? "n/a" : UiSharedService.ByteToString(value);

    public static string FormatBytesPerSecond(double value)
    {
        if (value <= 0)
            return "0 B/s";

        return $"{UiSharedService.ByteToString((long)Math.Round(value))}/s";
    }

    public static string FormatCharacterId(uint id) => id == uint.MaxValue ? "n/a" : $"{id} (0x{id:X8})";

    public static string FormatAddress(nint address) => address == nint.Zero ? "0" : $"0x{address:X}";

    public static string FormatBool(bool value) => value ? "Yes" : "No";

    public static string FormatValidationResults(List<FileCacheManager.ValidationFailure> failures)
    {
        static string ReasonToString(int count, FileCacheManager.ValidationFailure.Reason reason) => reason switch
        {
            FileCacheManager.ValidationFailure.Reason.HashMismatch => count > 1 ? "hash mismatches" : "hash mismatch",
            FileCacheManager.ValidationFailure.Reason.Missing => "missing",
            FileCacheManager.ValidationFailure.Reason.Error => count > 1 ? "errors" : "error",
            _ => reason.ToString(),
        };

        return string.Join(", ", failures
            .CountBy(f => f.FailureReason)
            .Select(f => $"{f.Value} {ReasonToString(f.Value, f.Key)}")
        );
    }

    public static void DrawPairPropertyRow(string label, string value, Vector4? colorOverride = null)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        if (colorOverride is { } color)
        {
            ImGui.TextColored(color, value);
        }
        else
        {
            ImGui.TextUnformatted(value);
        }
    }

    public static void DrawThemeCategoryRow(string label)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.TextColored(UIColors.Get("LightlessPurple"), label);
        ImGui.TableSetColumnIndex(1);
        ImGui.TableSetColumnIndex(2);
    }
}
