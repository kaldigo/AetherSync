using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.CharaData.Models;
using Microsoft.Extensions.Logging;
using System.Text;

namespace LightlessSync.UI;

internal sealed partial class CharaDataHubUi
{
    /// <summary>
    /// Gets the user-friendly string representation of the AccessTypeDto.
    /// </summary>
    /// <param name="dto">The AccessTypeDto to convert.</param>
    /// <returns>The user-friendly string representation.</returns>
    /// <exception cref="NotSupportedException"></exception>
    private static string GetAccessTypeString(AccessTypeDto dto) => dto switch
    {
        AccessTypeDto.AllPairs => "All Pairs",
        AccessTypeDto.ClosePairs => "Direct Pairs",
        AccessTypeDto.Individuals => "Specified",
        AccessTypeDto.Public => "Everyone",
        _ => throw new NotSupportedException()
    };

    /// <summary>
    /// Gets the user-friendly string representation of the ShareTypeDto.
    /// </summary>
    /// <param name="dto">The ShareTypeDto to convert.</param>
    /// <returns>The user-friendly string representation.</returns>
    /// <exception cref="NotSupportedException"></exception>
    private static string GetShareTypeString(ShareTypeDto dto) => dto switch
    {
        ShareTypeDto.Private => "Code Only",
        ShareTypeDto.Shared => "Shared",
        _ => throw new NotSupportedException()
    };

    /// <summary>
    /// Get world data tooltip text for a given PoseEntryExtended.
    /// </summary>
    /// <param name="poseEntry">PoseEntryExteneded entry</param>
    /// <returns>World data descriptor</returns>
    private static string GetWorldDataTooltipText(PoseEntryExtended poseEntry)
    {
        if (!poseEntry.HasWorldData) return "This Pose has no world data attached.";
        return poseEntry.WorldDataDescriptor;
    }


    /// <summary>
    /// Gpose action wrapper that handles tooltip and disabled state based on the validity of the gpose target and presence of meta info.
    /// </summary>
    /// <param name="gposeActionDraw">The action to draw the GPose UI element.</param>
    /// <param name="actionDescription">The description of the action.</param>
    /// <param name="dto">The character data meta info extended DTO.</param>
    /// <param name="hasValidGposeTarget">Indicates if there is a valid GPose target.</param>
    /// <param name="isSpawning">Indicates if the character is being spawned.</param>
    private void GposeMetaInfoAction(Action<CharaDataMetaInfoExtendedDto?> gposeActionDraw, string actionDescription, CharaDataMetaInfoExtendedDto? dto, bool hasValidGposeTarget, bool isSpawning)
    {
        StringBuilder sb = new();

        sb.AppendLine(actionDescription);
        bool isDisabled = false;

        if (dto == null)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- No metainfo present");
            isDisabled = true;
        }
        if (!dto?.CanBeDownloaded ?? false)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Character is not downloadable");
            isDisabled = true;
        }
        if (!_uiSharedService.IsInGpose)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Requires to be in GPose");
            isDisabled = true;
        }
        if (!hasValidGposeTarget && !isSpawning)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Requires a valid GPose target");
            isDisabled = true;
        }
        if (isSpawning && !_charaDataManager.BrioAvailable)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Requires Brio to be installed.");
            isDisabled = true;
        }

        using (ImRaii.Group())
        {
            using var dis = ImRaii.Disabled(isDisabled);
            gposeActionDraw.Invoke(dto);
        }
        if (sb.Length > 0)
        {
            UiSharedService.AttachToolTip(sb.ToString());
        }
    }

    /// <summary>
    /// Adds a error header to the tooltip StringBuilder.
    /// </summary>
    /// <param name="sb"></param>
    private static void AddErrorStart(StringBuilder sb)
    {
        sb.Append(UiSharedService.TooltipSeparator);
        sb.AppendLine("Cannot execute:");
    }

    /// <summary>
    /// Gpose action wrapper that handles tooltip and disabled state based on the validity of the gpose target.
    /// </summary>
    /// <param name="poseActionDraw">The action to draw the GPose UI element.</param>
    /// <param name="poseDescription">The description of the pose.</param>
    /// <param name="hasValidGposeTarget">Indicates if there is a valid GPose target.</param>
    private void GposePoseAction(Action poseActionDraw, string poseDescription, bool hasValidGposeTarget)
    {
        StringBuilder sb = new();

        sb.AppendLine(poseDescription);
        bool isDisabled = false;

        // Check if the user is in GPose and if there is a valid GPose target.
        if (!_uiSharedService.IsInGpose)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Requires to be in GPose");
            isDisabled = true;
        }

        // If the action requires a valid GPose target and there isn't one.
        if (!hasValidGposeTarget)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Requires a valid GPose target");
            isDisabled = true;
        }

        // If the action involves spawning a character and Brio is not available.
        if (!_charaDataManager.BrioAvailable)
        {
            if (!isDisabled) AddErrorStart(sb);
            sb.AppendLine("- Requires Brio to be installed.");
            isDisabled = true;
        }

        using (ImRaii.Group())
        {
            using var dis = ImRaii.Disabled(isDisabled);
            poseActionDraw.Invoke();
        }
        if (sb.Length > 0)
        {
            UiSharedService.AttachToolTip(sb.ToString());
        }
    }

    /// <summary>
    /// Sets the window size constraints based on whether the UI is being rendered in the GPose tab or not.
    /// </summary>
    private void SetWindowSizeConstraints()
    {
        SizeConstraints = new()
        {
            MinimumSize = new(550, 450),
            MaximumSize = new(3840, 2160)
        };
    }

    /// <summary>
    /// Updates filtered favorites based on the current filter criteria asynchronously.
    /// </summary>
    private async Task UpdateFilteredFavoritesAsync()
    {
        long request = ++_favoriteFilterRequest;
        CancellationToken token = _closalCts.Token;
        try
        {
            if (_charaDataManager.DownloadMetaInfoTask is { IsCompleted: false } download)
            {
                await download.WaitAsync(token).ConfigureAwait(false);
                QueueUiAction(() =>
                {
                    if (!token.IsCancellationRequested && request == _favoriteFilterRequest)
                        _ = UpdateFilteredFavoritesAsync();
                });
                return;
            }

            string codeNote = _filterCodeNote;
            string description = _filterDescription;
            bool poseOnly = _filterPoseOnly;
            bool worldOnly = _filterWorldOnly;
            var favorites = _configService.Current.FavoriteCodes.Select(favorite =>
            {
                string uid = favorite.Key.Split(':')[0];
                bool hasMetaInfo = _charaDataManager.TryGetMetaInfo(favorite.Key, out var metaInfo);
                return new
                {
                    favorite.Key,
                    Value = (Favorite: favorite.Value, MetaInfo: metaInfo, DownloadedMetaInfo: hasMetaInfo),
                    Uid = uid,
                    Note = _serverConfigurationManager.GetNoteForUid(uid) ?? string.Empty,
                    Description = favorite.Value.CustomDescription,
                    MetaDescription = metaInfo?.Description ?? string.Empty,
                    HasPoses = metaInfo?.HasPoses == true,
                    HasWorldData = metaInfo?.HasWorldData == true,
                };
            }).ToArray();

            var filtered = await Task.Run(() =>
            {
                Dictionary<string, (CharaDataFavorite, CharaDataMetaInfoExtendedDto?, bool)> result = [];
                foreach (var favorite in favorites)
                {
                    token.ThrowIfCancellationRequested();
                    if ((string.IsNullOrEmpty(codeNote)
                            || favorite.Note.Contains(codeNote, StringComparison.OrdinalIgnoreCase)
                            || favorite.Uid.Contains(codeNote, StringComparison.OrdinalIgnoreCase))
                        && (string.IsNullOrEmpty(description)
                            || favorite.Description.Contains(description, StringComparison.OrdinalIgnoreCase)
                            || favorite.MetaDescription.Contains(description, StringComparison.OrdinalIgnoreCase))
                        && (!poseOnly || favorite.HasPoses)
                        && (!worldOnly || favorite.HasWorldData))
                        result[favorite.Key] = favorite.Value;
                }
                return result;
            }, token).ConfigureAwait(false);

            QueueUiAction(() =>
            {
                var currentFavorites = _configService.Current.FavoriteCodes;
                if (!token.IsCancellationRequested && request == _favoriteFilterRequest
                    && string.Equals(codeNote, _filterCodeNote, StringComparison.Ordinal)
                    && string.Equals(description, _filterDescription, StringComparison.Ordinal)
                    && poseOnly == _filterPoseOnly && worldOnly == _filterWorldOnly
                    && currentFavorites.Count == favorites.Length
                    && favorites.All(favorite => currentFavorites.TryGetValue(favorite.Key, out var current)
                        && ReferenceEquals(current, favorite.Value.Favorite)
                        && string.Equals(current.CustomDescription, favorite.Description, StringComparison.Ordinal)))
                    _filteredFavorites = filtered;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not filter character data favorites");
        }
    }

    /// <summary>
    /// Updates the filtered "Shared With You" items based on the current filter criteria.
    /// </summary>
    private void UpdateFilteredItems()
    {
        if (_charaDataManager.GetSharedWithYouTask == null)
        {
            // If the shared with you data hasn't been loaded yet, we can't filter it, so we set the filtered dictionary to empty.
            _filteredDict = _charaDataManager.SharedWithYouData
                .SelectMany(k => k.Value)
                .Where(k =>
                    (!_sharedWithYouDownloadableFilter || k.CanBeDownloaded)
                    && (string.IsNullOrEmpty(_sharedWithYouDescriptionFilter) || k.Description.Contains(_sharedWithYouDescriptionFilter, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(k => k.Uploader)
                .ToDictionary(k =>
                {
                    var note = _serverConfigurationManager.GetNoteForUid(k.Key.UID);
                    if (note == null) return k.Key.AliasOrUID;
                    return $"{note} ({k.Key.AliasOrUID})";
                }, k => k.ToList(), StringComparer.OrdinalIgnoreCase)
                .Where(k => (string.IsNullOrEmpty(_sharedWithYouOwnerFilter) || k.Key.Contains(_sharedWithYouOwnerFilter, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).ToDictionary();
        }
    }
}
