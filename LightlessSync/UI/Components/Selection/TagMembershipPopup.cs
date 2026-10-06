using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Optimization;
using System.Numerics;

namespace LightlessSync.UI.Components.Selection;

internal sealed class TagMembershipPopup<TTarget>(UiSharedService uiSharedService)
    where TTarget : class
{
    private TTarget? _target;
    private string _tagNameToAdd = string.Empty;
    private bool _show;
    private string _popupName = string.Empty;

    public bool IsOpen => _target != null;

    public void Open(TTarget target)
    {
        _target = target;
        _tagNameToAdd = string.Empty;
        _show = true;
    }

    public void Draw(
        Func<TTarget, string> popupName,
        Func<TTarget, string> targetName,
        Func<IReadOnlyList<string>> tags,
        Func<TTarget, string> targetId,
        string idPrefix,
        Func<TTarget, string, bool> hasTag,
        Action<TTarget, string> addTag,
        Action<TTarget, string> removeTag,
        Action<string> createTag,
        Func<string, bool>? canCreateTag = null)
    {
        if (_target is not { } target)
        {
            return;
        }

        if (_show)
        {
            _popupName = popupName(target);
            ImGui.OpenPopup(_popupName);
            _show = false;
        }

        using var popupScope = ImRaii.Popup(_popupName);
        if (!popupScope)
        {
            if (!ImGui.IsPopupOpen(_popupName))
            {
                _target = null;
                _popupName = string.Empty;
            }
            return;
        }

        var name = targetName(target);
        DrawTagList(target, name, tags(), targetId(target), idPrefix, hasTag, addTag, removeTag);
        ImGui.Separator();
        ImGui.TextUnformatted($"Create a new group for {name}.");
        if (uiSharedService.IconButton(FontAwesomeIcon.Plus))
        {
            HandleAddTag(target, createTag, addTag, canCreateTag);
        }

        ImGui.SameLine();
        ImGui.InputTextWithHint("##category_name", "New Group", ref _tagNameToAdd, 20);
        if (ImGui.IsKeyDown(ImGuiKey.Enter))
        {
            HandleAddTag(target, createTag, addTag, canCreateTag);
        }
    }

    private static void DrawTagList(
        TTarget target,
        string name,
        IReadOnlyList<string> tags,
        string targetId,
        string idPrefix,
        Func<TTarget, string, bool> hasTag,
        Action<TTarget, string> addTag,
        Action<TTarget, string> removeTag)
    {
        var rowHeight = MathF.Max(1f, ImGui.GetFrameHeightWithSpacing());
        var childHeight = tags.Count == 0 ? rowHeight : MathF.Min(tags.Count * rowHeight, 100f * ImGuiHelpers.GlobalScale);
        var childSize = new Vector2(0f, childHeight);

        ImGui.TextUnformatted($"Select the groups you want {name} to be in.");
        using var list = ImRaii.Child($"{idPrefix}-{targetId}##listGroups", childSize);
        if (!list)
        {
            return;
        }

        UiVirtualList.Draw(
            tags,
            UiVirtualListOptions.Rows(rowHeight),
            (tag, _) =>
            {
                using var id = ImRaii.PushId($"{idPrefix}-{targetId}-{tag}");
                DrawTagCheckbox(target, tag, hasTag, addTag, removeTag);
            });
    }

    private static void DrawTagCheckbox(
        TTarget target,
        string tag,
        Func<TTarget, string, bool> hasTag,
        Action<TTarget, string> addTag,
        Action<TTarget, string> removeTag)
    {
        var assigned = hasTag(target, tag);
        if (!ImGui.Checkbox(tag, ref assigned))
        {
            return;
        }

        if (assigned)
        {
            addTag(target, tag);
            return;
        }

        removeTag(target, tag);
    }

    private void HandleAddTag(
        TTarget target,
        Action<string> createTag,
        Action<TTarget, string> addTag,
        Func<string, bool>? canCreateTag)
    {
        if (string.IsNullOrWhiteSpace(_tagNameToAdd) || !(canCreateTag?.Invoke(_tagNameToAdd) ?? true))
        {
            _tagNameToAdd = string.Empty;
            return;
        }

        createTag(_tagNameToAdd);
        addTag(target, _tagNameToAdd);
        _tagNameToAdd = string.Empty;
    }
}
