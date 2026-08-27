using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.UI.FreyjaUI;
using System.Numerics;
using System.Linq;

namespace LightlessSync.UI;

internal sealed partial class CharaDataHubUi
{
    private string _createDescFilter = string.Empty;
    private string _createCodeFilter = string.Empty;
    private bool _createOnlyShowFav = false;
    private bool _createOnlyShowNotDownloadable = false;

    /// <summary>
    /// Draws the UI for the "Lightless Character Data Online" section.
    /// </summary>
    private void DrawMcdOnline()
    {
        // Draw the header for the "Lightless Character Data Online" section with a divider line.
        using var chromeScope = SettingsPageChromeScope.Push();
        using var buttonScope = SettingsActionButtonScope.Push();

        PageLineDivider.Draw("Lightless Character Data Online",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        DrawHelpFoldout("In this tab you can create, view and edit your own Lightless Character Data that is stored on the server." + Environment.NewLine + Environment.NewLine
            + "Lightless Character Data Online functions similar to the previous MCDF standard for exporting your character, except that you do not have to send a file to the other person but solely a code." + Environment.NewLine + Environment.NewLine
            + "There would be a bit too much to explain here on what you can do here in its entirety, however, all elements in this tab have help texts attached what they are used for. Please review them carefully." + Environment.NewLine + Environment.NewLine
            + "Be mindful that when you share your Character Data with other people there is a chance that, with the help of unsanctioned 3rd party plugins, your appearance could be stolen irreversibly, just like when using MCDF.");

        ImGuiHelpers.ScaledDummy(5);
        using (ImRaii.Disabled((!_charaDataManager.GetAllDataTask?.IsCompleted ?? false)
            || (_charaDataManager.DataGetTimeoutTask != null && !_charaDataManager.DataGetTimeoutTask.IsCompleted)))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleDown, "Download your Character Data from Server"))
            {
                _ = _charaDataManager.GetAllData(_disposalCts.Token);
            }
        }
        if (_charaDataManager.DataGetTimeoutTask != null && !_charaDataManager.DataGetTimeoutTask.IsCompleted)
        {
            UiSharedService.AttachToolTip("You can only refresh all character data from server every minute. Please wait.");
        }

        var tableWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
        var scale = ImGuiHelpers.GlobalScale;
        var tableAccent = UIColors.Get("LightlessPurple");
        using var tRowBg    = ImRaii.PushColor(ImGuiCol.TableRowBg,      new Vector4(0.09f, 0.09f, 0.12f, 0.95f));
        using var tRowBgAlt = ImRaii.PushColor(ImGuiCol.TableRowBgAlt,   new Vector4(0.11f, 0.10f, 0.14f, 0.95f));
        using var tHeaderBg = ImRaii.PushColor(ImGuiCol.TableHeaderBg,   Vector4.Lerp(new Vector4(0.12f, 0.09f, 0.18f, 0.98f), tableAccent, 0.22f));
        using var tBorderLt = ImRaii.PushColor(ImGuiCol.TableBorderLight, tableAccent with { W = 0.20f });
        using var tBorderSt = ImRaii.PushColor(ImGuiCol.TableBorderStrong, tableAccent with { W = 0.42f });
        using (var table = ImRaii.Table("Own Character Data", 6,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollY
            | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.BordersOuter,
            new Vector2(tableWidth, 140 * scale)))
        {
            if (table)
            {
                ImGui.TableSetupColumn("",            ImGuiTableColumnFlags.WidthFixed,   18 * scale);  // caret
                ImGui.TableSetupColumn("",            ImGuiTableColumnFlags.WidthFixed,   18 * scale);  // fav
                ImGui.TableSetupColumn("Code",        ImGuiTableColumnFlags.WidthFixed,  190 * scale);  // code
                ImGui.TableSetupColumn("Description", ImGuiTableColumnFlags.WidthStretch);              // desc
                ImGui.TableSetupColumn("Contents",    ImGuiTableColumnFlags.WidthFixed,   75 * scale);  // Glam / C+ / files
                ImGui.TableSetupColumn("",            ImGuiTableColumnFlags.WidthFixed,   22 * scale);  // expiry
                ImGui.TableSetupScrollFreeze(0, 2);
                ImGui.TableHeadersRow();

                // Filter row for the table
                using (SettingsInput.PushStyle())
                {
                    ImGui.TableNextColumn();
                    ImGui.Dummy(new(0, 0));
                    ImGui.TableNextColumn();
                    ImGui.Checkbox("###createOnlyShowfav", ref _createOnlyShowFav);
                    UiSharedService.AttachToolTip("Filter: favorites only");
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
                    ImGui.InputTextWithHint("###createFilterCode", "Filter by code", ref _createCodeFilter, 200);
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
                    ImGui.InputTextWithHint("###createFilterDesc", "Filter by description", ref _createDescFilter, 200);
                    ImGui.TableNextColumn();
                    ImGui.Checkbox("###createShowNotDl", ref _createOnlyShowNotDownloadable);
                    UiSharedService.AttachToolTip("Filter: not downloadable only");
                    ImGui.TableNextColumn();
                    ImGui.Dummy(new(0, 0));
                }

                // Data rows of the table
                foreach (var entry in _charaDataManager.OwnCharaData.Values
                    .Where(v =>
                    {
                        bool show = true;
                        if (!string.IsNullOrWhiteSpace(_createCodeFilter))
                            show &= v.FullId.Contains(_createCodeFilter, StringComparison.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(_createDescFilter))
                            show &= v.Description.Contains(_createDescFilter, StringComparison.OrdinalIgnoreCase);
                        if (_createOnlyShowFav)
                            show &= _configService.Current.FavoriteCodes.ContainsKey(v.FullId);
                        if (_createOnlyShowNotDownloadable)
                            show &= !(!v.HasMissingFiles && !string.IsNullOrEmpty(v.GlamourerData));
                        return show;
                    }).OrderBy(b => b.CreatedDate))
                {
                    bool isDownloadable = !entry.HasMissingFiles && !string.IsNullOrEmpty(entry.GlamourerData);

                    var uDto = _charaDataManager.GetUpdateDto(entry.Id);
                    ImGui.TableNextColumn();
                    if (string.Equals(entry.Id, SelectedDtoId, StringComparison.Ordinal))
                        _uiSharedService.IconText(FontAwesomeIcon.CaretRight, UIColors.Get("LightlessPurple"));

                    ImGui.TableNextColumn();
                    DrawAddOrRemoveFavorite(entry);

                    ImGui.TableNextColumn();
                    Vector4 codeColor;
                    string codeTooltip;
                    if (uDto?.HasChanges ?? false)
                    {
                        codeColor   = UIColors.Get("LightlessYellow");
                        codeTooltip = "This entry has unsaved changes";
                    }
                    else if (!isDownloadable)
                    {
                        codeColor   = ImGuiColors.DalamudRed;
                        codeTooltip = "Not downloadable: has missing files or no Glamourer data. Review this entry.";
                    }
                    else
                    {
                        codeColor   = ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
                        codeTooltip = string.Empty;
                    }
                    UiSharedService.ColorText(entry.FullId, codeColor);
                    if (ImGui.IsItemClicked()) OpenEditEntry(entry.Id);
                    if (!string.IsNullOrEmpty(codeTooltip))
                        UiSharedService.AttachToolTip(codeTooltip);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(entry.Description);
                    if (ImGui.IsItemClicked()) OpenEditEntry(entry.Id);
                    if (!string.IsNullOrEmpty(entry.Description))
                        UiSharedService.AttachToolTip(entry.Description);

                    ImGui.TableNextColumn();
                    bool hasGlam      = !string.IsNullOrEmpty(entry.GlamourerData);
                    bool hasCustomize = !string.IsNullOrEmpty(entry.CustomizeData);
                    int  fileCount    = entry.FileGamePaths.Concat(entry.FileSwaps).Count();

                    var activeColor  = UIColors.Get("LightlessBlue");
                    var inactiveColor = ImGuiColors.DalamudGrey3;

                    // Display icons for whether this character data entry has Glamourer data and Customize+ data, colored by whether they are present or not.
                    _uiSharedService.IconText(FontAwesomeIcon.Tshirt, hasGlam ? activeColor : inactiveColor);
                    UiSharedService.AttachToolTip(hasGlam ? "Has Glamourer data" : "No Glamourer data");
                    ImGui.SameLine(0, 4 * scale);
                    _uiSharedService.IconText(FontAwesomeIcon.Palette, hasCustomize ? activeColor : inactiveColor);
                    UiSharedService.AttachToolTip(hasCustomize ? "Has Customize+ data" : "No Customize+ data");
                    ImGui.SameLine(0, 4 * scale);
                    UiSharedService.ColorText(fileCount > 0 ? fileCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-",
                        fileCount > 0 ? activeColor : inactiveColor);
                    UiSharedService.AttachToolTip(fileCount == 0 ? "No files attached" : $"{fileCount} file path(s) attached");
                    if (ImGui.IsItemClicked()) OpenEditEntry(entry.Id);

                    ImGui.TableNextColumn();
                    if (!Equals(DateTime.MaxValue, entry.ExpiryDate))
                    {
                        _uiSharedService.IconText(FontAwesomeIcon.Clock, UIColors.Get("LightlessYellow"));
                        UiSharedService.AttachToolTip($"Expires on {entry.ExpiryDate.ToLocalTime()}");
                        if (ImGui.IsItemClicked()) OpenEditEntry(entry.Id);
                    }
                }
            }
        }

        using (ImRaii.Disabled(!_charaDataManager.Initialized || _charaDataManager.DataCreationTask != null || _charaDataManager.OwnCharaData.Count == _charaDataManager.MaxCreatableCharaData))
        {
            using (SettingsActionButtonScope.PushAccent(UIColors.Get("LightlessGreen")))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "New Character Data Entry"))
                {
                    _charaDataManager.CreateCharaDataEntry(_closalCts.Token);
                    _selectNewEntry = true;
                }
            }
        }
        if (_charaDataManager.DataCreationTask != null)
        {
            UiSharedService.AttachToolTip("You can only create new character data every few seconds. Please wait.");
        }
        if (!_charaDataManager.Initialized)
        {
            UiSharedService.AttachToolTip("Please use the button \"Get Own Chara Data\" once before you can add new data entries.");
        }

        if (_charaDataManager.Initialized)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            UiSharedService.TextWrapped($"Chara Data Entries on Server: {_charaDataManager.OwnCharaData.Count}/{_charaDataManager.MaxCreatableCharaData}");
            if (_charaDataManager.OwnCharaData.Count == _charaDataManager.MaxCreatableCharaData)
            {
                ImGui.AlignTextToFramePadding();
                UiSharedService.ColorTextWrapped("You have reached the maximum Character Data entries and cannot create more.", UIColors.Get("LightlessYellow"));
            }
        }

        var dataCreationTask = _charaDataManager.DataCreationTask;
        if (dataCreationTask is { IsCompleted: false })
        {
            UiSharedService.ColorTextWrapped("Creating new character data entry on server...", UIColors.Get("LightlessYellow"));
        }
        else if (dataCreationTask is { IsCompletedSuccessfully: true })
        {
            var color = dataCreationTask.Result.Success ? UIColors.Get("LightlessBlue") : UIColors.Get("DimRed");
            UiSharedService.ColorTextWrapped(dataCreationTask.Result.Output, color);
        }
        else if (dataCreationTask is { IsCompleted: true })
        {
            _ = dataCreationTask.Exception;
            UiSharedService.ColorTextWrapped("Failed to create character data.", UIColors.Get("DimRed"));
        }

        // Autoselect a freshly created entry and pop open its editor window.
        var charaDataEntries = _charaDataManager.OwnCharaData.Count;
        if (charaDataEntries != _dataEntries && _selectNewEntry && _charaDataManager.OwnCharaData.Any())
        {
            OpenEditEntry(_charaDataManager.OwnCharaData.OrderBy(o => o.Value.CreatedDate).Last().Value.Id);
            _selectNewEntry = false;
        }
        _dataEntries = _charaDataManager.OwnCharaData.Count;
    }

    bool _selectNewEntry = false;
    int _dataEntries = 0;
}
