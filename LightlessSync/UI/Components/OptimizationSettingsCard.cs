using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Settings;
using System.Numerics;

namespace LightlessSync.UI.Components
{
    internal readonly ref struct OptimizationSettingsCard
    {
        private readonly string _title;
        private readonly string _searchKey;
        private readonly Vector2 _start;
        private readonly Vector4 _accent;
        private readonly SettingsContext? _drawingContext;
        private readonly float _cardWidth;
        private readonly float _contentX;
        private readonly float _right;
        private readonly IDisposable _cardIndent;

        public void AdvancedGroup(string title)
        {
            ImGui.SetCursorScreenPos(new Vector2(_contentX, ImGui.GetCursorScreenPos().Y));
            UiSharedService.ColorText(title, _accent);
            Vector2 end = ImGui.GetItemRectMax();
            float y = end.Y - ImGui.GetTextLineHeight() / 2;
            ImGui.GetWindowDrawList().AddLine(new Vector2(end.X + 10 * ImGuiHelpers.GlobalScale, y), new Vector2(_right, y), ImGui.GetColorU32(_accent with { W = 0.2f }));
        }

        public float ContentWidth => MathF.Max(1, _right - _contentX);

        public OptimizationSettingsCard(string title, string searchKey, Vector4 accent, SettingsContext? context)
        {
            _title = title;
            _searchKey = searchKey;
            _accent = accent;
            _drawingContext = context;
            float scale = ImGuiHelpers.GlobalScale;
            _start = ImGui.GetCursorScreenPos();
            _cardWidth = ImGui.GetContentRegionAvail().X;
            _contentX = _start.X + 16 * scale;
            _right = _start.X + _cardWidth - 16 * scale;
            ImGui.Dummy(new Vector2(0, SettingsCard.CalcHeaderReserve(title)));
            _cardIndent = ImRaii.PushIndent(16 * scale);
            ImGui.SetCursorScreenPos(new Vector2(_contentX, ImGui.GetCursorScreenPos().Y));
        }

        public void Dispose()
        {
            float scale = ImGuiHelpers.GlobalScale;
            Vector2 end = new(_start.X + _cardWidth, ImGui.GetCursorScreenPos().Y + 11 * scale);
            _cardIndent.Dispose();
            SettingsCardScope.DrawBackgroundCard(_title, _accent, _start, end);
            Highlight(_searchKey, _start, end);
            ImGui.SetCursorScreenPos(new Vector2(_start.X, end.Y));
            ImGui.Dummy(new Vector2(_cardWidth, 7 * scale));
        }

        public bool HeaderToggle(string label, bool value, bool defaultValue, ref bool changed)
        {
            bool before = value;
            SettingsCardScope.DrawHeaderToggle("##" + label, ref value, _accent, _start, _cardWidth);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) value = defaultValue;
            UiSharedService.AttachToolTip($"{label}. Right-click to reset to {(defaultValue ? "On" : "Off")}.");
            Highlight(label, ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
            changed |= before != value;
            return value;
        }

        public bool ToggleRow(string label, bool value, bool defaultValue, string? description, ref bool changed)
        {
            Vector2 start = new(_contentX, ImGui.GetCursorScreenPos().Y);
            ImGui.SetCursorScreenPos(start);
            using (ImRaii.TableDisposable table = ImRaii.Table(label, 2, ImGuiTableFlags.SizingStretchProp, new Vector2(ContentWidth, 0)))
            {
                if (table)
                {
                    ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthStretch);
                    ImGui.TableSetupColumn("Control", ImGuiTableColumnFlags.WidthFixed, ToggleSwitchControl.CalcSize().X);
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    UiSharedService.TextWrapped(label);
                    if (description is not null)
                    {
                        using IDisposable spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(4) * ImGuiHelpers.GlobalScale);
                        UiSharedService.ColorTextWrapped(description, new Vector4(0.68f, 0.68f, 0.73f, 1));
                    }
                    ImGui.TableNextColumn();
                    bool before = value;
                    UiSharedService.ToggleSwitch("##enabled", ref value, _accent);
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) value = defaultValue;
                    UiSharedService.AttachToolTip($"Right-click to reset to {(defaultValue ? "On" : "Off")}.");
                    changed |= before != value;
                }
            }
            if (description is not null)
            {
                float y = ImGui.GetCursorScreenPos().Y;
                ImGui.GetWindowDrawList().AddLine(new Vector2(_contentX, y), new Vector2(_right, y), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.06f)));
                ImGui.Dummy(new Vector2(0, 4 * ImGuiHelpers.GlobalScale));
            }
            Highlight(label, start, new Vector2(_right, ImGui.GetCursorScreenPos().Y));
            return value;
        }

        public void Help(string text)
        {
            ImGui.SetCursorScreenPos(new Vector2(_contentX, ImGui.GetCursorScreenPos().Y));
            DrawHelpText(text, ContentWidth);
        }

        internal static void DrawHelpText(string text, float width)
        {
            using IDisposable wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + MathF.Max(1, width));
            using IDisposable color = ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.76f, 0.76f, 0.8f, 1));
            ImGui.TextUnformatted(text);
        }

        public void Highlight(string key, Vector2 min, Vector2 max)
            => _drawingContext?.RegisterSearchHighlight(key, _accent, min, max);

        public bool Disclosure(ref bool expanded)
        {
            Vector2 content = ImGui.GetCursorScreenPos();
            string label = expanded ? "Hide options" : "Show options";
            Vector2 button = ImGuiHelpers.GetButtonSize(label);
            ImGui.SetCursorScreenPos(new Vector2(_right - button.X, _start.Y + 11 * ImGuiHelpers.GlobalScale));
            using (ImRaii.PushColor(ImGuiCol.Button, _accent with { W = 0.12f })
                .Push(ImGuiCol.ButtonHovered, _accent with { W = 0.22f })
                .Push(ImGuiCol.ButtonActive, _accent with { W = 0.32f }))
            using (ImRaii.PushColor(ImGuiCol.Text, _accent))
            {
                if (ImGui.Button(label)) expanded = !expanded;
            }
            ImGui.SetCursorScreenPos(content);
            if (!expanded) Help("Processing, original files and pair exceptions.");
            return expanded;
        }

    }
}
