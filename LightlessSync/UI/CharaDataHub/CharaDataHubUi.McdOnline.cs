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
    /// Draws the UI for editing a specific character data entry.
    /// </summary>
    /// <param name="dataDto">The character data DTO to edit.</param>
    private void DrawEditCharaData(CharaDataFullExtendedDto? dataDto)
    {
        using var imguiid = ImRaii.PushId(dataDto?.Id ?? "NoData");

        if (dataDto == null)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawGroupedCenteredColorText("Select an entry above to edit its data.", UIColors.Get("LightlessYellow"));
            return;
        }

        var updateDto = _charaDataManager.GetUpdateDto(dataDto.Id);

        if (updateDto == null)
        {
            UiSharedService.DrawGroupedCenteredColorText("Something went awfully wrong and there's no update DTO. Try updating Character Data via the button above.", UIColors.Get("LightlessYellow"));
            return;
        }

        int otherUpdates = 0;
        foreach (var item in _charaDataManager.OwnCharaData.Values.Where(v => !string.Equals(v.Id, dataDto.Id, StringComparison.Ordinal)))
        {
            if (_charaDataManager.GetUpdateDto(item.Id)?.HasChanges ?? false)
            {
                otherUpdates++;
            }
        }

        bool canUpdate = updateDto.HasChanges;
        if (canUpdate || otherUpdates > 0 || (!_charaDataManager.CharaUpdateTask?.IsCompleted ?? false))
        {
            ImGuiHelpers.ScaledDummy(5);
        }

        var indent = ImRaii.PushIndent(10f);
        if (canUpdate || _charaDataManager.UploadTask != null)
        {
            ImGuiHelpers.ScaledDummy(5);
            // Draws the save/undo options for the given character data.
            UiSharedService.DrawGrouped(() =>
            {
                if (canUpdate)
                {
                    ImGui.AlignTextToFramePadding();
                    UiSharedService.ColorTextWrapped("Warning: You have unsaved changes!", ImGuiColors.DalamudRed);
                    ImGui.SameLine();

                    // Disable the save and undo buttons while an update is in progress to prevent multiple concurrent updates and potential conflicts.
                    using (ImRaii.Disabled(_charaDataManager.CharaUpdateTask != null && !_charaDataManager.CharaUpdateTask.IsCompleted))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleUp, "Save to Server"))
                        {
                            _charaDataManager.UploadCharaData(dataDto.Id);
                        }
                        ImGui.SameLine();
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Undo all changes"))
                        {
                            updateDto.UndoChanges();
                        }
                    }
                    if (_charaDataManager.CharaUpdateTask != null && !_charaDataManager.CharaUpdateTask.IsCompleted)
                    {
                        UiSharedService.ColorTextWrapped("Updating data on server, please wait.", UIColors.Get("LightlessYellow"));
                    }
                }

                if (!_charaDataManager.UploadTask?.IsCompleted ?? false)
                {
                    // Disable the cancel upload button while the upload is not completed to prevent multiple concurrent cancellation attempts. Display the upload progress if available.
                    DisableUI(() =>
                    {
                        if (_charaDataManager.UploadProgress != null)
                        {
                            UiSharedService.ColorTextWrapped(_charaDataManager.UploadProgress.Value ?? string.Empty, UIColors.Get("LightlessYellow"));
                        }
                        if ((!_charaDataManager.UploadTask?.IsCompleted ?? false) && _uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Cancel Upload"))
                        {
                            _charaDataManager.CancelUpload();
                        }
                        else if (_charaDataManager.UploadTask?.IsCompleted ?? false)
                        {
                            var color = UiSharedService.GetBoolColor(_charaDataManager.UploadTask.Result.Success);
                            UiSharedService.ColorTextWrapped(_charaDataManager.UploadTask.Result.Output, color);
                        }
                    });
                }
                else if (_charaDataManager.UploadTask?.IsCompleted ?? false)
                {
                    var color = UiSharedService.GetBoolColor(_charaDataManager.UploadTask.Result.Success);
                    UiSharedService.ColorTextWrapped(_charaDataManager.UploadTask.Result.Output, color);
                }
            });
        }

        if (otherUpdates > 0)
        {
            ImGuiHelpers.ScaledDummy(5);
            // Draws the option to save all other character data entries with unsaved changes.
            UiSharedService.DrawGrouped(() =>
            {
                ImGui.AlignTextToFramePadding();
                UiSharedService.ColorTextWrapped($"You have {otherUpdates} other entries with unsaved changes.", UIColors.Get("LightlessYellow"));
                ImGui.SameLine();
                using (ImRaii.Disabled(_charaDataManager.CharaUpdateTask != null && !_charaDataManager.CharaUpdateTask.IsCompleted))
                {
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowAltCircleUp, "Save all to server"))
                    {
                        _charaDataManager.UploadAllCharaData();
                    }
                }
            });
        }
        indent.Dispose();

        if (canUpdate || otherUpdates > 0 || (!_charaDataManager.CharaUpdateTask?.IsCompleted ?? false))
        {
            ImGuiHelpers.ScaledDummy(5);
        }

        using var child = ImRaii.Child("editChild", new(0, 0), border: false, ImGuiWindowFlags.AlwaysAutoResize);

        // Draws the main content for editing the character data.
        DrawThemedCard(() =>
        {
            DrawEditCharaDataGeneral(dataDto, updateDto);
            ImGuiHelpers.ScaledDummy(5);
            DrawEditCharaDataAccessAndSharing(updateDto);
            ImGuiHelpers.ScaledDummy(5);
            DrawEditCharaDataAppearance(dataDto, updateDto);
            ImGuiHelpers.ScaledDummy(5);
            DrawEditCharaDataPoses(updateDto);
        });
    }

    /// <summary>
    /// Draws edit character data options related to access restrictions and sharing settings.
    /// </summary>
    /// <param name="updateDto">The character data DTO to update.</param>
    private void DrawEditCharaDataAccessAndSharing(CharaDataExtendedUpdateDto updateDto)
    {
        PageLineDivider.Draw("Access and Sharing",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        UiSharedService.ScaledNextItemWidth(200);
        var dtoAccessType = updateDto.AccessType;
        if (ImGui.BeginCombo("Access Restrictions", GetAccessTypeString(dtoAccessType)))
        {
            // Display the access type options in the combo box and update the DTO with the selected access type when an option is selected.
            foreach (var accessType in from accessType in Enum.GetValues<AccessTypeDto>().Cast<AccessTypeDto>()
                                       where ImGui.Selectable(GetAccessTypeString(accessType), accessType == dtoAccessType)
                                       select accessType)
            {
                updateDto.AccessType = accessType;
            }

            ImGui.EndCombo();
        }
        _uiSharedService.DrawHelpText("You can control who has access to your character data based on the access restrictions." + UiSharedService.TooltipSeparator
            + "Specified: Only people and syncshells you directly specify in 'Specific Individuals / Syncshells' can access this character data" + Environment.NewLine
            + "Direct Pairs: Only people you have directly paired can access this character data" + Environment.NewLine
            + "All Pairs: All people you have paired can access this character data" + Environment.NewLine
            + "Everyone: Everyone can access this character data" + UiSharedService.TooltipSeparator
            + "Note: To access your character data the person in question requires to have the code. Exceptions for 'Shared' data, see 'Sharing' below." + Environment.NewLine
            + "Note: For 'Direct' and 'All Pairs' the pause state plays a role. Paused people will not be able to access your character data." + Environment.NewLine
            + "Note: Directly specified Individuals or Syncshells in the 'Specific Individuals / Syncshells' list will be able to access your character data regardless of pause or pair state.");

        // Spacing between the access restrictions and sharing settings.
        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(20, 1);
        ImGui.SameLine();

        UiSharedService.ScaledNextItemWidth(200);
        var dtoShareType = updateDto.ShareType;
        if (ImGui.BeginCombo("Sharing", GetShareTypeString(dtoShareType)))
        {
            foreach (var shareType in Enum.GetValues<ShareTypeDto>().Cast<ShareTypeDto>())
            {
                if (ImGui.Selectable(GetShareTypeString(shareType), shareType == dtoShareType))
                {
                    updateDto.ShareType = shareType;
                }
            }

            ImGui.EndCombo();
        }
        _uiSharedService.DrawHelpText("This regulates how you want to distribute this character data." + UiSharedService.TooltipSeparator
            + "Code Only: People require to have the code to download this character data" + Environment.NewLine
            + "Shared: People that are allowed through 'Access Restrictions' will have this character data entry displayed in 'Shared with You' (it can also be accessed through the code)" + UiSharedService.TooltipSeparator
            + "Note: Shared with Access Restriction 'Everyone' is the same as shared with Access Restriction 'All Pairs', it will not show up for everyone but just your pairs.");

        DrawSpecific(updateDto);

        // Spacing between the sharing settings and the next section.
        ImGuiHelpers.ScaledDummy(5f);
    }

    /// <summary>
    /// Draws edit character data options related to the appearance data, including glamourer, customize+, manipulation, and associated files.
    /// </summary>
    /// <param name="dataDto">The full character data DTO.</param>
    /// <param name="updateDto">The character data update DTO.</param>
    private void DrawEditCharaDataAppearance(CharaDataFullExtendedDto dataDto, CharaDataExtendedUpdateDto updateDto)
    {
        PageLineDivider.Draw("Appearance",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowRight, "Set Appearance to Current Appearance"))
        {
            _charaDataManager.SetAppearanceData(dataDto.Id);
        }
        _uiSharedService.DrawHelpText("This will overwrite the appearance data currently stored in this Character Data entry with your current appearance.");
        ImGui.SameLine();

        // Disable the preview button if there are missing files required to preview the character data.
        using (ImRaii.Disabled(dataDto.HasMissingFiles || !updateDto.IsAppearanceEqual || _charaDataManager.DataApplicationTask != null))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.CheckCircle, "Preview Saved Apperance on Self"))
            {
                _charaDataManager.ApplyDataToSelf(dataDto);
            }
        }

        _uiSharedService.DrawHelpText("This will download and apply the saved character data to yourself. Once loaded it will automatically revert itself within 15 seconds." + UiSharedService.TooltipSeparator
            + "Note: Weapons will not be displayed correctly unless using the same job as the saved data.");

        // Spacing between the buttons and the indicators for what appearance data is included in this character data entry.
        ImGuiHelpers.ScaledDummy(2);

        bool hasGlamourer = !string.IsNullOrEmpty(updateDto.GlamourerData);
        bool hasCustomize = !string.IsNullOrEmpty(updateDto.CustomizeData);
        bool hasManip = !string.IsNullOrEmpty(updateDto.ManipulationData);
        bool hasFiles = (updateDto.FileGamePaths ?? []).Count != 0 || (dataDto.OriginalFiles.Count != 0);


        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Contains: ");
        ImGui.SameLine();

        _uiSharedService.BooleanToColoredIcon(hasGlamourer, inline: false);
        ImGui.SameLine();
        ImGui.TextUnformatted("Glamourer");

        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(10, 1);
        ImGui.SameLine();

        _uiSharedService.BooleanToColoredIcon(hasCustomize, inline: false);
        ImGui.SameLine();
        ImGui.TextUnformatted("Customize+");

        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(10, 1);
        ImGui.SameLine();

        _uiSharedService.BooleanToColoredIcon(hasManip, inline: false);
        ImGui.SameLine();
        ImGui.TextUnformatted("Manipulation");

        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(10, 1);
        ImGui.SameLine();

        _uiSharedService.BooleanToColoredIcon(hasFiles, inline: false);
        ImGui.SameLine();
        ImGui.TextUnformatted("Files");

        // If there are files associated with this character data entry, display indicators for how many unique file hashes are included, how many game paths are associated with those files, and how many file swaps are included.
        if (hasFiles && updateDto.IsAppearanceEqual)
        {
            var pos = ImGui.GetCursorPosX();
            ImGui.NewLine();
            ImGui.SameLine(pos + 10f * ImGuiHelpers.GlobalScale);
            ImGui.TextUnformatted($"{dataDto.FileGamePaths.DistinctBy(k => k.HashOrFileSwap).Count()} unique file hashes (original upload: {dataDto.OriginalFiles.DistinctBy(k => k.HashOrFileSwap).Count()} file hashes) | {dataDto.FileGamePaths.Count} associated game paths | {dataDto.FileSwaps!.Count} file swaps");
            ImGui.NewLine();
            ImGui.SameLine(pos + 10f * ImGuiHelpers.GlobalScale);
            if (!dataDto.HasMissingFiles)
            {
                UiSharedService.ColorTextWrapped("All files to download this character data are present on the server", UIColors.Get("LightlessBlue"));
            }
            else
            {
                UiSharedService.ColorTextWrapped($"{dataDto.MissingFiles.DistinctBy(k => k.HashOrFileSwap).Count()} files to download this character data are missing on the server", ImGuiColors.DalamudRed);
                ImGui.NewLine();
                ImGui.SameLine(pos + 10f * ImGuiHelpers.GlobalScale);
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleUp, "Attempt to upload missing files and restore Character Data"))
                {
                    _charaDataManager.UploadMissingFiles(dataDto.Id);
                }
            }
        }
        else if (hasFiles && !updateDto.IsAppearanceEqual)
        {
            var pos = ImGui.GetCursorPosX();
            ImGui.NewLine();
            ImGui.SameLine(pos + 10f * ImGuiHelpers.GlobalScale);
            UiSharedService.ColorTextWrapped("New data was set. It may contain files that require to be uploaded (will happen on Saving to server)", UIColors.Get("LightlessYellow"));
        }
    }

    /// <summary>
    /// Draws a themed card background for the given content, which is used for the character data editing UI to visually separate it from the rest of the interface.
    /// </summary>
    /// <param name="content">The content to display within the themed card.</param>
    private static void DrawThemedCard(Action content)
    {
        // Calculate the dimensions and positions for the card background based on the available content region and apply padding.
        var scale = ImGuiHelpers.GlobalScale;
        var padX = 10f * scale;
        var padY = 8f * scale;

        // Get the available width for the card content and the starting position for drawing the card.
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var cardMin = ImGui.GetCursorScreenPos();

        // Use ImGui's draw list channels to draw the card background behind the content.
        var cardDrawList = ImGui.GetWindowDrawList();
        cardDrawList.ChannelsSplit(2);
        cardDrawList.ChannelsSetCurrent(1);

        ImGui.SetCursorScreenPos(new Vector2(cardMin.X + padX, cardMin.Y + padY));
        float contentBottom;
        using (ImRaii.Group())
        {
            ImGui.PushTextWrapPos(cardMin.X + availableWidth - padX);
            content.Invoke();
            ImGui.PopTextWrapPos();
            contentBottom = ImGui.GetItemRectMax().Y;
        }

        // Draw the card background after the content is drawn so we can get the correct height of the content and adjust the card size accordingly.
        var cardMax = new Vector2(cardMin.X + availableWidth, contentBottom + padY);
        var cardAccent = UIColors.Get("LightlessPurple");
        var cardRound = 6f * scale;

        cardDrawList.ChannelsSetCurrent(0);
        var bodyFill = Vector4.Lerp(new Vector4(0.08f, 0.08f, 0.11f, 0.97f), cardAccent, 0.09f);
        bodyFill.W = 0.97f;
        cardDrawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(bodyFill), cardRound);
        cardDrawList.AddRectFilled(cardMin, new Vector2(cardMin.X + (3f * scale), cardMax.Y), ImGui.GetColorU32(cardAccent with { W = 0.82f }), cardRound, ImDrawFlags.RoundCornersLeft);
        cardDrawList.AddRect(cardMin, cardMax, ImGui.GetColorU32(cardAccent with { W = 0.38f }), cardRound);
        cardDrawList.ChannelsMerge();

        // Move cursor to the bottom of the card for the next content after the card.
        ImGui.SetCursorScreenPos(new Vector2(cardMin.X, cardMax.Y));
        ImGui.Dummy(new Vector2(availableWidth, 0));
    }

    /// <summary>
    /// Draws edit character data options related to general information about the character data entry, such as its code, creation and update times, description, expiration settings, and deletion option.
    /// </summary>
    /// <param name="dataDto">The full character data DTO.</param>
    /// <param name="updateDto">The character data update DTO.</param>
    private void DrawEditCharaDataGeneral(CharaDataFullExtendedDto dataDto, CharaDataExtendedUpdateDto updateDto)
    {
        // Draw the "General" section header with a divider line.
        PageLineDivider.Draw("General",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);
        string code = dataDto.FullId;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Code:");
        ImGui.SameLine();
        ImGui.TextColored(UIColors.Get("LightlessBlue"), code);
        ImGui.SameLine();
        if (_uiSharedService.IconButton(FontAwesomeIcon.Copy))
        {
            ImGui.SetClipboardText(code);
        }
        UiSharedService.AttachToolTip("Copy Code to Clipboard");

        // Spacing between the code and the creation/update time and download count information.
        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(15, 1);
        ImGui.SameLine();

        string creationTime = dataDto.CreatedDate.ToLocalTime().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string updateTime = dataDto.UpdatedDate.ToLocalTime().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string downloadCount = dataDto.DownloadCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

        ImGui.TextUnformatted($"Downloads: {downloadCount}");

        // Spacing between the download count and the creation/update time information.
        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(15, 1);
        ImGui.SameLine();

        ImGui.TextUnformatted($"Created: {creationTime}");

        // Spacing between the creation time and the update time information.
        ImGui.SameLine();
        ImGuiHelpers.ScaledDummy(15, 1);
        ImGui.SameLine();

        ImGui.TextUnformatted($"Updated: {updateTime}");

        string description = updateDto.Description;
        UiSharedService.ScaledNextItemWidth(735);
        if (ImGui.InputText("##Description", ref description, 200))
        {
            updateDto.Description = description;
        }

        ImGui.SameLine();
        ImGui.TextUnformatted("Description");
        _uiSharedService.DrawHelpText("Description for this Character Data." + UiSharedService.TooltipSeparator
            + "Note: the description will be visible to anyone who can access this character data. See 'Access Restrictions' and 'Sharing' below.");

        var expiryDate = updateDto.ExpiryDate;
        bool isExpiring = expiryDate != DateTime.MaxValue;
        if (ImGui.Checkbox("Expires", ref isExpiring))
        {
            updateDto.SetExpiry(isExpiring);
        }

        _uiSharedService.DrawHelpText("If expiration is enabled, the uploaded character data will be automatically deleted from the server at the specified date.");
        using (ImRaii.Disabled(!isExpiring))
        {
            ImGui.SameLine();
            UiSharedService.ScaledNextItemWidth(100);
            if (ImGui.BeginCombo("Year", expiryDate.Year.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            {
                for (int year = DateTime.UtcNow.Year; year < DateTime.UtcNow.Year + 4; year++)
                {
                    if (ImGui.Selectable(year.ToString(System.Globalization.CultureInfo.InvariantCulture), year == expiryDate.Year))
                    {
                        updateDto.SetExpiry(year, expiryDate.Month, expiryDate.Day);
                    }
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();

            int daysInMonth = DateTime.DaysInMonth(expiryDate.Year, expiryDate.Month);
            UiSharedService.ScaledNextItemWidth(100);
            if (ImGui.BeginCombo("Month", expiryDate.Month.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            {
                for (int month = 1; month <= 12; month++)
                {
                    if (ImGui.Selectable(month.ToString(System.Globalization.CultureInfo.InvariantCulture), month == expiryDate.Month))
                    {
                        updateDto.SetExpiry(expiryDate.Year, month, expiryDate.Day);
                    }
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();

            UiSharedService.ScaledNextItemWidth(100);
            if (ImGui.BeginCombo("Day", expiryDate.Day.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            {
                for (int day = 1; day <= daysInMonth; day++)
                {
                    if (ImGui.Selectable(day.ToString(System.Globalization.CultureInfo.InvariantCulture), day == expiryDate.Day))
                    {
                        updateDto.SetExpiry(expiryDate.Year, expiryDate.Month, day);
                    }
                }
                ImGui.EndCombo();
            }
        }

        ImGuiHelpers.ScaledDummy(5);

        using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Delete Character Data"))
            {
                _ = _charaDataManager.DeleteCharaData(dataDto);
                SelectedDtoId = string.Empty;
            }
        }
        if (!UiSharedService.CtrlPressed())
        {
            UiSharedService.AttachToolTip("Hold CTRL and click to delete the current data. This operation is irreversible.");
        }
    }

    /// <summary>
    /// Draw edit character data options related to pose entries, which allow attaching pose and world data to the character data entry for use in GPose. This includes options to add, edit, and delete pose entries, as well as attach the current pose and world data from GPose to a pose entry.
    /// It also displays indicators for whether each pose entry has pose data and world data attached, and allows showing the location of the world data on the map if available.
    /// </summary>
    /// <param name="updateDto">The update DTO for the character data</param>
    private void DrawEditCharaDataPoses(CharaDataExtendedUpdateDto updateDto)
    {
        PageLineDivider.Draw("Poses",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        var poseCount = updateDto.PoseList.Count();
        using (ImRaii.Disabled(poseCount >= _maxPoses))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Add new Pose"))
            {
                updateDto.AddPose();
            }
        }

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"), poseCount == _maxPoses))
            ImGui.TextUnformatted($"{poseCount}/{_maxPoses} poses attached");
        ImGuiHelpers.ScaledDummy(5);

        using var indent = ImRaii.PushIndent(10f);
        int poseNumber = 1;

        if (!_uiSharedService.IsInGpose && _charaDataManager.BrioAvailable)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawGroupedCenteredColorText("To attach pose and world data you need to be in GPose.", UIColors.Get("LightlessYellow"));
            ImGuiHelpers.ScaledDummy(5);
        }
        else if (!_charaDataManager.BrioAvailable)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawGroupedCenteredColorText("To attach pose and world data Brio requires to be installed.", ImGuiColors.DalamudRed);
            ImGuiHelpers.ScaledDummy(5);
        }

        foreach (var pose in updateDto.PoseList)
        {
            ImGui.AlignTextToFramePadding();
            using var id = ImRaii.PushId("pose" + poseNumber);
            ImGui.TextUnformatted(poseNumber.ToString());

            if (pose.Id == null)
            {
                UiSharedService.ScaledSameLine(50);
                _uiSharedService.IconText(FontAwesomeIcon.Plus, UIColors.Get("LightlessYellow"));
                UiSharedService.AttachToolTip("This pose has not been added to the server yet. Save changes to upload this Pose data.");
            }

            bool poseHasChanges = updateDto.PoseHasChanges(pose);
            if (poseHasChanges)
            {
                UiSharedService.ScaledSameLine(50);
                _uiSharedService.IconText(FontAwesomeIcon.ExclamationTriangle, UIColors.Get("LightlessYellow"));
                UiSharedService.AttachToolTip("This pose has changes that have not been saved to the server yet.");
            }

            UiSharedService.ScaledSameLine(75);
            if (pose.Description == null && pose.WorldData == null && pose.PoseData == null)
            {
                UiSharedService.ColorText("Pose scheduled for deletion", UIColors.Get("LightlessYellow"));
            }
            else
            {
                var desc = pose.Description;
                if (desc != null)
                {
                    if (ImGui.InputTextWithHint("##description", "Description", ref desc, 100))
                    {
                        pose.Description = desc;
                        updateDto.UpdatePoseList();
                    }
                    ImGui.SameLine();
                }

                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Delete"))
                {
                    updateDto.RemovePose(pose);
                }

                ImGui.SameLine();
                ImGuiHelpers.ScaledDummy(10, 1);
                ImGui.SameLine();

                bool hasPoseData = !string.IsNullOrEmpty(pose.PoseData);
                _uiSharedService.IconText(FontAwesomeIcon.Running, UiSharedService.GetBoolColor(hasPoseData));
                UiSharedService.AttachToolTip(hasPoseData
                    ? "This Pose entry has pose data attached"
                    : "This Pose entry has no pose data attached");
                ImGui.SameLine();

                using (ImRaii.Disabled(!_uiSharedService.IsInGpose || !(_charaDataManager.AttachingPoseTask?.IsCompleted ?? true) || !_charaDataManager.BrioAvailable))
                {
                    using var poseid = ImRaii.PushId("poseSet" + poseNumber);
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
                    {
                        _charaDataManager.AttachPoseData(pose, updateDto);
                    }
                    UiSharedService.AttachToolTip("Apply current pose data to pose");
                }

                ImGui.SameLine();
                using (ImRaii.Disabled(!hasPoseData))
                {
                    using var poseid = ImRaii.PushId("poseDelete" + poseNumber);
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Trash))
                    {
                        pose.PoseData = string.Empty;
                        updateDto.UpdatePoseList();
                    }
                    UiSharedService.AttachToolTip("Delete current pose data from pose");
                }

                ImGui.SameLine();
                ImGuiHelpers.ScaledDummy(10, 1);
                ImGui.SameLine();

                var worldData = pose.WorldData;
                bool hasWorldData = (worldData ?? default) != default;
                _uiSharedService.IconText(FontAwesomeIcon.Globe, UiSharedService.GetBoolColor(hasWorldData));
                var tooltipText = !hasWorldData ? "This Pose has no world data attached." : "This Pose has world data attached.";
                if (hasWorldData)
                {
                    tooltipText += UiSharedService.TooltipSeparator + "Click to show location on map";
                }

                UiSharedService.AttachToolTip(tooltipText);
                if (hasWorldData && ImGui.IsItemClicked(ImGuiMouseButton.Left))
                {
                    _dalamudUtilService.SetMarkerAndOpenMap(position: new Vector3(x: worldData.Value.PositionX, y: worldData.Value.PositionY, z: worldData.Value.PositionZ),
                        _dalamudUtilService.MapData.Value[worldData.Value.LocationInfo.MapId].Map);
                }

                ImGui.SameLine();
                using (ImRaii.Disabled(!_uiSharedService.IsInGpose || !(_charaDataManager.AttachingPoseTask?.IsCompleted ?? true) || !_charaDataManager.BrioAvailable))
                {
                    using var worldId = ImRaii.PushId("worldSet" + poseNumber);
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
                    {
                        _charaDataManager.AttachWorldData(pose, updateDto);
                    }
                    UiSharedService.AttachToolTip("Apply current world position data to pose");
                }

                ImGui.SameLine();
                using (ImRaii.Disabled(!hasWorldData))
                {
                    using var worldId = ImRaii.PushId("worldDelete" + poseNumber);
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Trash))
                    {
                        pose.WorldData = default(WorldData);
                        updateDto.UpdatePoseList();
                    }
                    UiSharedService.AttachToolTip("Delete current world position data from pose");
                }
            }

            if (poseHasChanges)
            {
                ImGui.SameLine();
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Undo"))
                {
                    updateDto.RevertDeletion(pose);
                }
            }

            poseNumber++;
        }
    }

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

                // filter row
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

                // data rows 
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

                    // Col 1 - selected indicator
                    ImGui.TableNextColumn();
                    if (string.Equals(entry.Id, SelectedDtoId, StringComparison.Ordinal))
                        _uiSharedService.IconText(FontAwesomeIcon.CaretRight, UIColors.Get("LightlessPurple"));

                    // Col 2 - favorite
                    ImGui.TableNextColumn();
                    DrawAddOrRemoveFavorite(entry);

                    // Col 3 - code, colored by state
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
                    if (ImGui.IsItemClicked()) SelectedDtoId = entry.Id;
                    if (!string.IsNullOrEmpty(codeTooltip))
                        UiSharedService.AttachToolTip(codeTooltip);

                    // Col 4 - description
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(entry.Description);
                    if (ImGui.IsItemClicked()) SelectedDtoId = entry.Id;
                    if (!string.IsNullOrEmpty(entry.Description))
                        UiSharedService.AttachToolTip(entry.Description);

                    // Col 5 - contents: Glam icon · C+ icon · file count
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
                    if (ImGui.IsItemClicked()) SelectedDtoId = entry.Id;

                    // Col 6 - expiry
                    ImGui.TableNextColumn();
                    if (!Equals(DateTime.MaxValue, entry.ExpiryDate))
                    {
                        _uiSharedService.IconText(FontAwesomeIcon.Clock, UIColors.Get("LightlessYellow"));
                        UiSharedService.AttachToolTip($"Expires on {entry.ExpiryDate.ToLocalTime()}");
                        if (ImGui.IsItemClicked()) SelectedDtoId = entry.Id;
                    }
                }
            }
        }

        using (ImRaii.Disabled(!_charaDataManager.Initialized || _charaDataManager.DataCreationTask != null || _charaDataManager.OwnCharaData.Count == _charaDataManager.MaxCreatableCharaData))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "New Character Data Entry"))
            {
                _charaDataManager.CreateCharaDataEntry(_closalCts.Token);
                _selectNewEntry = true;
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

        if (_charaDataManager.DataCreationTask != null && !_charaDataManager.DataCreationTask.IsCompleted)
        {
            UiSharedService.ColorTextWrapped("Creating new character data entry on server...", UIColors.Get("LightlessYellow"));
        }
        else if (_charaDataManager.DataCreationTask != null && _charaDataManager.DataCreationTask.IsCompleted)
        {
            var color = _charaDataManager.DataCreationTask.Result.Success ? UIColors.Get("LightlessBlue") : ImGuiColors.DalamudRed;
            UiSharedService.ColorTextWrapped(_charaDataManager.DataCreationTask.Result.Output, color);
        }

        // Spacing between the table of character data entries and the edit section for the selected character data entry.
        ImGuiHelpers.ScaledDummy(4);
        PageLineDivider.Draw("Edit Entry",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        var charaDataEntries = _charaDataManager.OwnCharaData.Count;
        if (charaDataEntries != _dataEntries && _selectNewEntry && _charaDataManager.OwnCharaData.Any())
        {
            SelectedDtoId = _charaDataManager.OwnCharaData.OrderBy(o => o.Value.CreatedDate).Last().Value.Id;
            _selectNewEntry = false;
        }
        _dataEntries = _charaDataManager.OwnCharaData.Count;

        _ = _charaDataManager.OwnCharaData.TryGetValue(SelectedDtoId, out var dto);
        DrawEditCharaData(dto);
    }

    bool _selectNewEntry = false;
    int _dataEntries = 0;

    /// <summary>
    /// Draws the UI for editing a character data entry, including general information, pose entries, and access restrictions for specific individuals and Syncshells. 
    /// This method is called when a character data entry is selected from the list of own character data entries.
    /// </summary>
    /// <param name="updateDto">The update DTO for the character data</param>
    private void DrawSpecific(CharaDataExtendedUpdateDto updateDto)
    {
        UiSharedService.DrawTree("Access for Specific Individuals / Syncshells", () =>
        {
            var snapshot = _pairUiService.GetSnapshot();
            using (ImRaii.PushId("user"))
            {
                using (ImRaii.Group())
                {
                    // Adds an combo box with autocomplete for adding specific individuals to the allowed list.
                    InputComboHybrid("##AliasToAdd", "##AliasToAddPicker", ref _specificIndividualAdd, snapshot.PairsWithGroups.Keys,
                        static pair => (pair.UserData.UID, pair.UserData.Alias, pair.UserData.AliasOrUID, pair.GetNote()));
                    ImGui.SameLine();
                    using (ImRaii.Disabled(string.IsNullOrEmpty(_specificIndividualAdd)
                        || updateDto.UserList.Any(f => string.Equals(f.UID, _specificIndividualAdd, StringComparison.Ordinal) || string.Equals(f.Alias, _specificIndividualAdd, StringComparison.Ordinal))))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
                        {
                            updateDto.AddUserToList(_specificIndividualAdd);
                            _specificIndividualAdd = string.Empty;
                        }
                    }
                    ImGui.SameLine();
                    ImGui.TextUnformatted("UID/Vanity UID to Add");
                    _uiSharedService.DrawHelpText("Users added to this list will be able to access this character data regardless of your pause or pair state with them." + UiSharedService.TooltipSeparator
                        + "Note: Mistyped entries will be automatically removed on updating data to server.");

                    // Displays the allowed individuals in a list box.
                    using (var lb = ImRaii.ListBox("Allowed Individuals", new(200 * ImGuiHelpers.GlobalScale, 200 * ImGuiHelpers.GlobalScale)))
                    {
                        foreach (var user in updateDto.UserList)
                        {
                            var userString = string.IsNullOrEmpty(user.Alias) ? user.UID : $"{user.Alias} ({user.UID})";
                            if (ImGui.Selectable(userString, string.Equals(user.UID, _selectedSpecificUserIndividual, StringComparison.Ordinal)))
                            {
                                _selectedSpecificUserIndividual = user.UID;
                            }
                        }
                    }

                    // Button to remove the selected individual from the allowed list.
                    using (ImRaii.Disabled(string.IsNullOrEmpty(_selectedSpecificUserIndividual)))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Remove selected User"))
                        {
                            updateDto.RemoveUserFromList(_selectedSpecificUserIndividual);
                            _selectedSpecificUserIndividual = string.Empty;
                        }
                    }

                    // Button to apply the current list of allowed individuals to all MCDO entries, with a warning tooltip and requiring CTRL to be held for activation.
                    using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ExclamationTriangle, "Apply current Allowed Individuals to all MCDO entries"))
                        {
                            // Iterates through all own character data entries except the current one and updates their allowed user lists to match the current entry's allowed user list.
                            foreach (var own in _charaDataManager.OwnCharaData.Values.Where(k => !string.Equals(k.Id, updateDto.Id, StringComparison.Ordinal)))
                            {
                                var otherUpdateDto = _charaDataManager.GetUpdateDto(own.Id);
                                if (otherUpdateDto == null) continue;
                                foreach (var user in otherUpdateDto.UserList.Select(k => k.UID).Concat(otherUpdateDto.AllowedUsers ?? []).Distinct(StringComparer.Ordinal).ToList())
                                {
                                    otherUpdateDto.RemoveUserFromList(user);
                                }
                                foreach (var user in updateDto.UserList.Select(k => k.UID).Concat(updateDto.AllowedUsers ?? []).Distinct(StringComparer.Ordinal).ToList())
                                {
                                    otherUpdateDto.AddUserToList(user);
                                }
                            }
                        }
                    }
                    UiSharedService.AttachToolTip("This will apply the current list of allowed specific individuals to ALL of your MCDO entries." + UiSharedService.TooltipSeparator
                        + "Hold CTRL to enable.");
                }
            }
            ImGui.SameLine();
            ImGuiHelpers.ScaledDummy(20);
            ImGui.SameLine();

            using (ImRaii.PushId("group"))
            {
                using (ImRaii.Group())
                {
                    // Adds an combo box with autocomplete for adding specific Syncshells (groups) to the allowed list.
                    InputComboHybrid("##GroupAliasToAdd", "##GroupAliasToAddPicker", ref _specificGroupAdd, snapshot.Groups,
                        group => (group.GID, group.GroupAliasOrGID, group.GroupAliasOrGID, _serverConfigurationManager.GetNoteForGid(group.GID)));
                    ImGui.SameLine();

                    // Disables the add button if the input is empty or if the Syncshell is already in the allowed list.
                    using (ImRaii.Disabled(string.IsNullOrEmpty(_specificGroupAdd)
                        || updateDto.GroupList.Any(f => string.Equals(f.GID, _specificGroupAdd, StringComparison.Ordinal) || string.Equals(f.Alias, _specificGroupAdd, StringComparison.Ordinal))))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
                        {
                            updateDto.AddGroupToList(_specificGroupAdd);
                            _specificGroupAdd = string.Empty;
                        }
                    }

                    ImGui.SameLine();
                    ImGui.TextUnformatted("GID/Vanity GID to Add");
                    _uiSharedService.DrawHelpText("Users in Syncshells added to this list will be able to access this character data regardless of your pause or pair state with them." + UiSharedService.TooltipSeparator
                        + "Note: Mistyped entries will be automatically removed on updating data to server.");

                    // Displays the allowed Syncshells in a list box.
                    using (var lb = ImRaii.ListBox("Allowed Syncshells", new(200 * ImGuiHelpers.GlobalScale, 200 * ImGuiHelpers.GlobalScale)))
                    {
                        foreach (var group in updateDto.GroupList)
                        {
                            var userString = string.IsNullOrEmpty(group.Alias) ? group.GID : $"{group.Alias} ({group.GID})";
                            if (ImGui.Selectable(userString, string.Equals(group.GID, _selectedSpecificGroupIndividual, StringComparison.Ordinal)))
                            {
                                _selectedSpecificGroupIndividual = group.GID;
                            }
                        }
                    }

                    // Button to remove the selected Syncshell from the allowed list.
                    using (ImRaii.Disabled(string.IsNullOrEmpty(_selectedSpecificGroupIndividual)))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Remove selected Syncshell"))
                        {
                            updateDto.RemoveGroupFromList(_selectedSpecificGroupIndividual);
                            _selectedSpecificGroupIndividual = string.Empty;
                        }
                    }

                    // Button to apply the current list of allowed Syncshells to all MCDO entries, with a warning tooltip and requiring CTRL to be held for activation.
                    using (ImRaii.Disabled(!UiSharedService.CtrlPressed()))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ExclamationTriangle, "Apply current Allowed Syncshells to all MCDO entries"))
                        {
                            foreach (var own in _charaDataManager.OwnCharaData.Values.Where(k => !string.Equals(k.Id, updateDto.Id, StringComparison.Ordinal)))
                            {
                                var otherUpdateDto = _charaDataManager.GetUpdateDto(own.Id);
                                if (otherUpdateDto == null) continue;
                                foreach (var group in otherUpdateDto.GroupList.Select(k => k.GID).Concat(otherUpdateDto.AllowedGroups ?? []).Distinct(StringComparer.Ordinal).ToList())
                                {
                                    otherUpdateDto.RemoveGroupFromList(group);
                                }
                                foreach (var group in updateDto.GroupList.Select(k => k.GID).Concat(updateDto.AllowedGroups ?? []).Distinct(StringComparer.Ordinal).ToList())
                                {
                                    otherUpdateDto.AddGroupToList(group);
                                }
                            }
                        }
                    }
                    UiSharedService.AttachToolTip("This will apply the current list of allowed specific syncshells to ALL of your MCDO entries." + UiSharedService.TooltipSeparator
                        + "Hold CTRL to enable.");
                }
            }

            ImGuiHelpers.ScaledDummy(5);
        });
    }

    /// <summary>
    /// Adds an input combo hybrid component, which consists of an input text field and a combo box that shows filtered entries based on the input.
    /// </summary>
    /// <typeparam name="T">The type of entries in the combo box</typeparam>
    /// <param name="inputId">The ID for the input text field</param>
    /// <param name="comboId">The ID for the combo box</param>
    /// <param name="value">The current value of the input text field</param>
    /// <param name="comboEntries">The list of entries to display in the combo box</param>
    /// <param name="parseEntry">A function to parse each entry into a tuple containing its ID, alias, alias or ID, and note</param>
    private void InputComboHybrid<T>(string inputId, string comboId, ref string value, IEnumerable<T> comboEntries,
        Func<T, (string Id, string? Alias, string AliasOrId, string? Note)> parseEntry)
    {
        const float ComponentWidth = 200;
        UiSharedService.ScaledNextItemWidth(ComponentWidth - ImGui.GetFrameHeight());
        ImGui.InputText(inputId, ref value, 20);
        ImGui.SameLine(0.0f, 0.0f);

        using var combo = ImRaii.Combo(comboId, string.Empty, ImGuiComboFlags.NoPreview | ImGuiComboFlags.PopupAlignLeft);
        if (!combo)
        {
            return;
        }

        if (_openComboHybridEntries is null || !string.Equals(_openComboHybridId, comboId, StringComparison.Ordinal))
        {
            var valueSnapshot = value;

            // Filters the combo entries based on whether their ID, alias, or note contains the current input value (case-insensitive), and orders them by note (or alias/ID if note is null) for display in the combo box.
            _openComboHybridEntries = [.. comboEntries
                .Select(parseEntry)
                .Where(entry => entry.Id.Contains(valueSnapshot, StringComparison.OrdinalIgnoreCase)
                    || (entry.Alias is not null && entry.Alias.Contains(valueSnapshot, StringComparison.OrdinalIgnoreCase))
                    || (entry.Note is not null && entry.Note.Contains(valueSnapshot, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(entry => entry.Note is null ? entry.AliasOrId : $"{entry.Note} ({entry.AliasOrId})", StringComparer.OrdinalIgnoreCase)];
            _openComboHybridId = comboId;
        }
        _comboHybridUsedLastFrame = true;

        // Displays the filtered entries in the combo box, showing the note (or alias/ID if note is null) as the selectable text. If an entry is selected, its alias or ID is set as the new value for the input text field.
        foreach (var (id, alias, aliasOrId, note) in _openComboHybridEntries)
        {
            var selected = !string.IsNullOrEmpty(value)
                && (string.Equals(id, value, StringComparison.Ordinal)
                    || string.Equals(alias, value, StringComparison.Ordinal));
            using var font = ImRaii.PushFont(UiBuilder.MonoFont, note is null);
            if (ImGui.Selectable(note is null ? aliasOrId : $"{note} ({aliasOrId})", selected))
            {
                value = aliasOrId;
            }
        }
    }
}