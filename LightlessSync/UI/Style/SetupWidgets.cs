using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using LightlessSync.UI.Tooltips;
using System.Numerics;

namespace LightlessSync.UI.Style
{
    internal sealed class SetupWidgets
    {
        private readonly UiSharedService _uiShared;

        public SetupWidgets(UiSharedService uiShared) => _uiShared = uiShared;

        public void Heading(string title)
        {
            float scale = ImGuiHelpers.GlobalScale;
            Vector2 start = ImGui.GetCursorScreenPos();
            float height = ImGui.GetTextLineHeight() + 12 * scale;
            Vector2 end = start + new Vector2(ImGui.GetContentRegionAvail().X, height);
            ImGui.GetWindowDrawList().AddRectFilled(start, end,
                ImGui.GetColorU32(PopupSurfaceStyle.Header));
            ImGui.GetWindowDrawList().AddLine(new Vector2(start.X, end.Y), end, ImGui.GetColorU32(PopupSurfaceStyle.Rule));
            ImGui.SetCursorScreenPos(start + new Vector2(6, 6) * scale);
            Vector2 center = start + new Vector2(10 * scale, height / 2);
            ImGui.GetWindowDrawList().AddQuadFilled(center - new Vector2(4 * scale, 0), center - new Vector2(0, 3 * scale),
                center + new Vector2(4 * scale, 0), center + new Vector2(0, 3 * scale), ImGui.GetColorU32(PopupSurfaceStyle.Accent));
            ImGui.SetCursorScreenPos(start + new Vector2(23, 6) * scale);
            using (_uiShared.SetupHeadingFont.Push()) ImGui.TextUnformatted(title);
            ImGui.SetCursorScreenPos(new Vector2(start.X, end.Y));
            ImGui.Dummy(Vector2.Zero);
        }

        public static void Section(string title, TooltipContent? tooltip = null)
        {
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 4 * ImGuiHelpers.GlobalScale);
            using IDisposable color = ImRaii.PushColor(ImGuiCol.Text, PopupSurfaceStyle.Accent);
            Vector2 start = ImGui.GetCursorScreenPos();
            float right = start.X + ImGui.GetContentRegionAvail().X;
            ImGui.TextUnformatted(title);
            if (tooltip is not null) UiSharedService.DrawTooltipHelpMarker(tooltip);
            float lineStart = ImGui.GetItemRectMax().X + 6 * ImGuiHelpers.GlobalScale;
            float y = start.Y + ImGui.GetTextLineHeight() / 2;
            if (lineStart < right)
                ImGui.GetWindowDrawList().AddLine(new Vector2(lineStart, y), new Vector2(right, y), ImGui.GetColorU32(PopupSurfaceStyle.Rule));
        }

        public static void Note(string text, bool option = false)
        {
            using IDisposable indent = ImRaii.PushIndent(option ? 23 * ImGuiHelpers.GlobalScale : 0);
            Vector2 start = ImGui.GetCursorScreenPos();
            using (ImRaii.PushIndent(8 * ImGuiHelpers.GlobalScale))
                UiSharedService.ColorTextWrapped(text, PopupSurfaceStyle.Muted);
            ImGui.GetWindowDrawList().AddLine(start, new Vector2(start.X, ImGui.GetItemRectMax().Y),
                ImGui.GetColorU32(PopupSurfaceStyle.Rule), 2 * ImGuiHelpers.GlobalScale);
        }

        public static bool Toggle(string label, ref bool value, TooltipContent? tooltip = null, bool recommended = false)
        {
            bool changed = false;
            if (recommended) UiSharedService.ColoredSeparator(PopupSurfaceStyle.Accent, 1);
            using (ImRaii.TableDisposable table = ImRaii.Table(label, recommended ? 3 : 2, ImGuiTableFlags.SizingStretchProp))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Toggle", ImGuiTableColumnFlags.WidthFixed, 74 * ImGuiHelpers.GlobalScale);
                    ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthStretch);
                    if (recommended) ImGui.TableSetupColumn("Recommendation", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Recommended").X);
                    ImGui.TableNextColumn();
                    changed = UiSharedService.ToggleSwitch("##enabled", ref value, PopupSurfaceStyle.Accent);
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    float wrap = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - (tooltip is null ? 0 : 24 * ImGuiHelpers.GlobalScale);
                    UiSharedService.TextWrapped(label, wrap);
                    if (tooltip is not null) UiSharedService.DrawTooltipHelpMarker(tooltip);
                    if (recommended)
                    {
                        ImGui.TableNextColumn();
                        ImGui.AlignTextToFramePadding();
                        UiSharedService.ColorText("Recommended", PopupSurfaceStyle.Accent);
                    }
                }
            }
            return changed;
        }

        public void Link(string label, string url)
        {
            using IDisposable color = ImRaii.PushColor(ImGuiCol.Text, PopupSurfaceStyle.Accent);
            using IDisposable background = ImRaii.PushColor(ImGuiCol.Button, Vector4.Zero);
            using IDisposable padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero)
                .Push(ImGuiStyleVar.FrameBorderSize, 0);
            if (ImGui.Button(label)) Util.OpenLink(url);
            Vector2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, max.Y), max, ImGui.GetColorU32(PopupSurfaceStyle.Accent));
            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            UiSharedService.AttachToolTip(url);
        }

        public void RepositoryLink(string name, string repository)
        {
            using IDisposable id = ImRaii.PushId(name);
            using IDisposable color = ImRaii.PushColor(ImGuiCol.Text, PopupSurfaceStyle.Accent);
            using IDisposable padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero);
            if (ImGui.Button("↗", new Vector2(19 * ImGuiHelpers.GlobalScale))) Util.OpenLink("https://github.com/" + repository);
            UiSharedService.AttachToolTip("Open " + name + " repository");
        }

        public void SupportLink(string label, string url, FontAwesomeIcon icon)
        {
            float scale = ImGuiHelpers.GlobalScale;
            using IDisposable font = _uiShared.SetupHeadingFont.Push();
            using IDisposable colors = ImRaii.PushColor(ImGuiCol.Button, PopupSurfaceStyle.Header)
                .Push(ImGuiCol.ButtonHovered, PopupSurfaceStyle.Rule);
            using IDisposable border = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 0);
            Vector2 start = ImGui.GetCursorScreenPos();
            Vector2 textSize = ImGui.CalcTextSize(label);
            if (ImGui.Button("##support-" + label, new Vector2(textSize.X + 32 * scale, textSize.Y + 4 * scale)))
                Util.OpenLink(url);
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            uint color = ImGui.GetColorU32(PopupSurfaceStyle.Accent);
            using (_uiShared.IconFont.Push())
                draw.AddText(start + new Vector2(5, 2) * scale, color, icon.ToIconString());
            Vector2 text = start + new Vector2(27, 2) * scale;
            draw.AddText(text, color, label);
            draw.AddLine(text + new Vector2(0, textSize.Y), text + textSize, color);
            UiSharedService.AttachToolTip(url);
        }

        public void PluginRow(string name, bool available, string repository, string? description = null)
        {
            using IDisposable id = ImRaii.PushId(name);
            using IDisposable padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(4, 1) * ImGuiHelpers.GlobalScale);
            using ImRaii.TableDisposable table = ImRaii.Table("plugin", 2, ImGuiTableFlags.SizingStretchProp);
            if (!table) return;
            ImGui.TableSetupColumn("Plugin", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 20 * ImGuiHelpers.GlobalScale);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(name);
            ImGui.SameLine();
            RepositoryLink(name, repository);
            if (description is not null)
            {
                ImGui.SameLine();
                UiSharedService.ColorTextWrapped("/ " + description, PopupSurfaceStyle.Muted);
            }
            ImGui.TableNextColumn();
            _uiShared.IconText(available ? FontAwesomeIcon.Check : FontAwesomeIcon.Times, available ? SetupStyle.Positive : SetupStyle.Negative);
            UiSharedService.AttachToolTip(available ? "Ready" : "Not available. Install or enable this plugin to use its integration.");
        }

        public Vector2 AccountStep(int number, string title, string summary, bool done, bool active)
        {
            float scale = ImGuiHelpers.GlobalScale;
            Vector2 start = ImGui.GetCursorScreenPos();
            float width = ImGui.GetContentRegionAvail().X;
            Vector2 badgeSize = new(22 * scale);
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(start, start + badgeSize, ImGui.GetColorU32(active ? PopupSurfaceStyle.Rule : PopupSurfaceStyle.Control));
            draw.AddRect(start, start + badgeSize, ImGui.GetColorU32(active ? PopupSurfaceStyle.Accent : PopupSurfaceStyle.Rule));
            if (done)
            {
                draw.AddLine(start + new Vector2(6, 11) * scale, start + new Vector2(10, 15) * scale, ImGui.GetColorU32(SetupStyle.Positive), 1.5f * scale);
                draw.AddLine(start + new Vector2(10, 15) * scale, start + new Vector2(17, 6) * scale, ImGui.GetColorU32(SetupStyle.Positive), 1.5f * scale);
            }
            else
            {
                string marker = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                draw.AddText(start + (badgeSize - ImGui.CalcTextSize(marker)) / 2, ImGui.GetColorU32(active ? PopupSurfaceStyle.Accent : PopupSurfaceStyle.Muted), marker);
            }
            Vector2 text = start + new Vector2(30 * scale, (badgeSize.Y - ImGui.GetTextLineHeight()) / 2);
            using (_uiShared.SetupHeadingFont.Push())
                draw.AddText(text, ImGui.GetColorU32(active ? PopupSurfaceStyle.Accent : PopupSurfaceStyle.TextColor), title);
            float summaryStart = text.X + ImGui.CalcTextSize(title).X + 8 * scale;
            draw.PushClipRect(new Vector2(summaryStart, start.Y), start + new Vector2(width, badgeSize.Y), true);
            draw.AddText(new Vector2(MathF.Max(summaryStart, start.X + width - ImGui.CalcTextSize(summary).X), text.Y), ImGui.GetColorU32(PopupSurfaceStyle.Muted), summary);
            draw.PopClipRect();
            ImGui.Dummy(new Vector2(width, badgeSize.Y));
            return start;
        }

        public static void EndAccountStep(Vector2 start)
        {
            float scale = ImGuiHelpers.GlobalScale;
            float x = start.X + 11 * scale;
            ImGui.Dummy(new Vector2(0, 8 * scale));
            ImGui.GetWindowDrawList().AddLine(new Vector2(x, start.Y + 22 * scale), new Vector2(x, ImGui.GetCursorScreenPos().Y), ImGui.GetColorU32(PopupSurfaceStyle.Rule));
        }

        public bool ProviderButton(string label, FontAwesomeIcon icon, bool supported, float width)
        {
            using IDisposable disabled = ImRaii.Disabled(!supported);
            using IDisposable color = ImRaii.PushColor(ImGuiCol.Button, PopupSurfaceStyle.Header);
            Vector2 start = ImGui.GetCursorScreenPos();
            bool clicked = ImGui.Button("##" + label, new Vector2(width, ImGui.GetTextLineHeight() + 16 * ImGuiHelpers.GlobalScale));
            float scale = ImGuiHelpers.GlobalScale;
            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            using (_uiShared.IconFont.Push())
                draw.AddText(start + new Vector2(8, 8) * scale, ImGui.GetColorU32(PopupSurfaceStyle.Accent),
                    icon.ToIconString());
            draw.AddText(start + new Vector2(32, 8) * scale, ImGui.GetColorU32(PopupSurfaceStyle.TextColor), label);
            draw.AddText(start + new Vector2(width - 18 * scale, 8 * scale), ImGui.GetColorU32(PopupSurfaceStyle.Accent), "↗");
            return clicked;
        }

    }
}
