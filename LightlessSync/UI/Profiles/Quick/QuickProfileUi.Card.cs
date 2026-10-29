using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Profile;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using System.Numerics;

namespace LightlessSync.UI
{
    public sealed partial class QuickProfileUi
    {
        private const float QuickProfileWidth = 360f;
        private const float QuickProfileHeight = 560f;
        private const float QuickProfileRounding = 8f;
        private const float QuickProfileBorderThickness = 4f;
        private const float MinimumQuickProfileScale = 0.85f;
        private const float MaximumQuickProfileScale = 1.2f;

        private QuickProfileAction DrawQuickProfileCard(
            QuickProfileTarget target,
            bool pinned,
            float responsiveScale,
            float contentScale)
        {
            UserData user = target.User;
            Pair? pair = target.Pair;
            string? lightfinderCid = target.LightfinderCid;
            float scale = ImGuiHelpers.GlobalScale * contentScale;
            ImGuiStylePtr style = ImGui.GetStyle();
            ImDrawListPtr drawList = ImGui.GetWindowDrawList();
            Vector2 windowMin = ImGui.GetWindowPos();
            Vector2 windowSize = ImGui.GetWindowSize();
            Vector2 windowMax = windowMin + windowSize;
            float cardBorderThickness = QuickProfileBorderThickness * scale;
            float cardInset = MathF.Max(style.WindowBorderSize, scale);
            Vector2 frameMin = windowMin + new Vector2(cardInset);
            Vector2 frameMax = windowMax - new Vector2(cardInset);
            float frameRounding = QuickProfileRounding * scale;
            Vector2 cardMin = frameMin + new Vector2(cardBorderThickness);
            Vector2 cardMax = frameMax - new Vector2(cardBorderThickness);
            Vector2 cardSize = cardMax - cardMin;
            float cardRounding = MathF.Max(0f, frameRounding - cardBorderThickness);
            LightlessUserProfileData profile = lightfinderCid is null
                ? _lightlessProfileManager.GetLightlessUserProfile(user)
                : _lightlessProfileManager.GetLightfinderProfile(lightfinderCid);
            profile = ProfileEditorPreviewStore.Apply(user.UID, profile);
            user = ProfileEditorPreviewStore.ApplyUserData(user.UID, user);
            IDalamudTextureWrap? portrait = _imageAssets.GetTexture(profile.PortraitImage);
            IDalamudTextureWrap? portraitFrame = _imageAssets.GetTexture(profile.PortraitFrameImage);
            IDalamudTextureWrap? quickProfileFrame = _imageAssets.GetTexture(profile.QuickProfileFrameImage);
            IDalamudTextureWrap? avatar = null;
            if (portrait is null)
                avatar = _imageAssets.GetTexture(profile.AvatarImage);
            else if (profile.HasCustomAvatar)
                avatar = _imageAssets.GetVisibleTexture(profile.AvatarImage);
            IDalamudTextureWrap? supporter = _imageAssets.GetTexture(_lightlessProfileManager.GetVanityIcon(user));
            ProfileSide profileSide = profile.Presentation.QuickProfileSide;
            ProfileFrameSpec quickFrameSpec = ProfileFrameSpec.Get(ProfileFrameKind.QuickProfile);

            Vector4? customBackground = UIColors.HexToRgbaOrNull(profile.Colors?.BackgroundColorHex);
            Vector4? customAccent = UIColors.HexToRgbaOrNull(profile.Colors?.AccentColorHex);
            Vector4 fallbackBackground = style.Colors[(int)ImGuiCol.WindowBg];
            Vector4 fallbackAccent = UIColors.Get("LightlessPurpleDefault");
            fallbackAccent.W = MathF.Min(fallbackAccent.W, 0.72f);
            Vector4 background = customBackground ?? fallbackBackground;
            Vector4 accent = customAccent ?? fallbackAccent;
            Vector4 backgroundSurface = ProfileColorMath.CompositeOver(background, fallbackBackground);
            Vector4 buttonColor = customAccent.HasValue ? accent : style.Colors[(int)ImGuiCol.Button];
            Vector4 buttonSurface = ProfileColorMath.CompositeOver(buttonColor, backgroundSurface);
            Vector4 textColor = Luminance.MaximumContrastText(backgroundSurface);
            Vector4 buttonTextColor = Luminance.MaximumContrastText(buttonSurface);
            Vector4 buttonHoveredColor = customAccent.HasValue
                ? Vector4.Lerp(accent, buttonTextColor, 0.15f) with { W = accent.W }
                : style.Colors[(int)ImGuiCol.ButtonHovered];
            Vector4 buttonActiveColor = customAccent.HasValue
                ? Vector4.Lerp(accent, backgroundSurface, 0.18f) with { W = accent.W }
                : style.Colors[(int)ImGuiCol.ButtonActive];
            WindowBackdropRenderer.Draw(frameMin, frameMax, frameRounding);
            drawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(fallbackBackground), cardRounding);
            if (customBackground.HasValue)
                drawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(background), cardRounding);

            float topChromeEdge = MathF.Max(pinned ? 28f : 0f, supporter is not null ? 38f : 0f);
            float minimumHeaderY = topChromeEdge > 0f
                ? cardMin.Y + (10f + topChromeEdge + 12f) * scale
                : float.NegativeInfinity;
            if (quickProfileFrame is not null)
            {
                float safeInset = quickFrameSpec.LogicalInset * scale;
                minimumHeaderY = MathF.Max(minimumHeaderY, cardMin.Y + safeInset + 4f * scale);
            }
            if (portrait is not null)
            {
                (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(
                    portrait.Width,
                    portrait.Height,
                    cardSize.X,
                    cardSize.Y);
                drawList.AddImageRounded(
                    portrait.Handle,
                    cardMin,
                    cardMax,
                    uvMin,
                    uvMax,
                    uint.MaxValue,
                    cardRounding);
            }
            else if (avatar is not null)
            {
                float edge = 156f * scale;
                Vector2 imageMin = cardMin + new Vector2((cardSize.X - edge) * 0.5f, 42f * scale);
                Vector2 imageMax = imageMin + new Vector2(edge);
                (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(avatar.Width, avatar.Height, edge, edge);
                drawList.AddImageRounded(avatar.Handle, imageMin, imageMax, uvMin, uvMax, uint.MaxValue, 8f * scale);
                minimumHeaderY = MathF.Max(minimumHeaderY, imageMax.Y + 20f * scale);
            }

            QuickProfileVerticalLayout verticalLayout = QuickProfileVerticalLayout.Calculate(
                cardMin.Y,
                cardSize.Y,
                scale,
                profile.Presentation.QuickProfileContentOffset,
                minimumHeaderY);
            float scrimTop = verticalLayout.ScrimTop;
            if (portrait is not null)
                DrawBottomScrim(drawList, cardMin, cardMax, scrimTop, cardRounding, background);
            if (portrait is not null && portraitFrame is not null)
            {
                drawList.AddImageRounded(
                    portraitFrame.Handle,
                    cardMin,
                    cardMax,
                    Vector2.Zero,
                    Vector2.One,
                    uint.MaxValue,
                    cardRounding);
            }

            float borderInset = cardBorderThickness * 0.5f;
            drawList.AddRect(
                frameMin + new Vector2(borderInset),
                frameMax - new Vector2(borderInset),
                ImGui.GetColorU32(accent),
                MathF.Max(0f, frameRounding - borderInset),
                ImDrawFlags.None,
                cardBorderThickness);

            if (quickProfileFrame is not null)
            {
                float outset = quickFrameSpec.LogicalOutset * scale;
                Vector2 frameImageMin = cardMin - new Vector2(outset);
                Vector2 frameImageMax = cardMax + new Vector2(outset);
                ImGuiViewportPtr viewport = ImGui.GetMainViewport();
                drawList.PushClipRect(viewport.Pos, viewport.Pos + viewport.Size, false);
                drawList.AddImage(
                    quickProfileFrame.Handle,
                    frameImageMin,
                    frameImageMax,
                    Vector2.Zero,
                    Vector2.One,
                    uint.MaxValue);
                drawList.PopClipRect();
            }

            using var textColorScope = ImRaii.PushColor(ImGuiCol.Text, textColor);

            if (pinned)
            {
                float closeEdge = 28f * scale;
                ImGui.SetCursorScreenPos(new Vector2(cardMax.X - closeEdge - 10f * scale, cardMin.Y + 10f * scale));
                using var closeTextColorScope = ImRaii.PushColor(ImGuiCol.Text, buttonTextColor);
                using var closeButtonColorScope = ImRaii.PushColor(ImGuiCol.Button, buttonColor);
                using var closeButtonHoveredColorScope = ImRaii.PushColor(ImGuiCol.ButtonHovered, buttonHoveredColor);
                using var closeButtonActiveColorScope = ImRaii.PushColor(ImGuiCol.ButtonActive, buttonActiveColor);
                if (ImGui.Button("×##CloseQuickPortrait", new Vector2(closeEdge)))
                    return QuickProfileAction.Close;
            }

            float frameContentInset = quickProfileFrame is null
                ? 0f
                : quickFrameSpec.LogicalInset * scale;
            float padding = MathF.Max(18f * scale, frameContentInset + 4f * scale);
            float contentWidth = cardSize.X - padding * 2f;
            float headerY = verticalLayout.HeaderY;
            float avatarEdge = 64f * scale;
            bool hasHeaderAvatar = profile.HasCustomAvatar && portrait is not null && avatar is not null;
            QuickProfileContentLayout contentLayout = QuickProfileContentLayout.Calculate(
                profileSide,
                cardMin.X,
                cardMax.X,
                padding,
                avatarEdge,
                12f * scale,
                hasHeaderAvatar);
            if (hasHeaderAvatar && avatar is not null)
            {
                Vector2 avatarMin = new(contentLayout.AvatarX, headerY);
                Vector2 avatarMax = avatarMin + new Vector2(avatarEdge);
                (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(avatar.Width, avatar.Height, avatarEdge, avatarEdge);
                drawList.AddImageRounded(avatar.Handle, avatarMin, avatarMax, uvMin, uvMax, uint.MaxValue, 6f * scale);
            }

            string displayName = target.DisplayName;
            float nameX;
            using (_uiSharedService.UidFont.Push())
            {
                float nameWidth = ImGui.CalcTextSize(displayName).X;
                nameX = contentLayout.AlignIdentity(nameWidth);
                ImGui.SetCursorScreenPos(new Vector2(nameX, headerY + 3f * scale));
                Vector4? uidTextColor = user.HasVanity && lightfinderCid is null
                    ? UIColors.HexToRgbaOrNull(user.TextColorHex)
                    : null;
                Vector4? uidGlowColor = user.HasVanity && lightfinderCid is null
                    ? UIColors.HexToRgbaOrNull(user.TextGlowColorHex)
                    : null;
                if (uidTextColor.HasValue || uidGlowColor.HasValue)
                {
                    var formattedName = SeStringUtils.BuildFormattedPlayerName(displayName, uidTextColor, uidGlowColor);
                    SeStringUtils.RenderSeStringWithHitbox(
                        formattedName,
                        ImGui.GetCursorScreenPos(),
                        ImGui.GetFont(),
                        $"quickPortraitName_{user.UID}");
                }
                else
                {
                    ImGui.TextUnformatted(displayName);
                }
            }

            float headerBottom = ImGui.GetItemRectMax().Y;
            if (pair is not null)
            {
                string status = pair.IsVisible ? "Visible" : pair.IsOnline ? "Online" : "Offline";
                string statusText = pair.IsVisible ? $"{status} · {pair.PlayerName}" : status;
                float statusX = contentLayout.AlignIdentity(ImGui.CalcTextSize(statusText).X);
                ImGui.SetCursorScreenPos(new Vector2(statusX, headerBottom + 3f * scale));
                UiSharedService.ColorText(
                    statusText,
                    pair.IsVisible || pair.IsOnline ? UIColors.Get("PairBlue") : UIColors.Get("DimRed"));
                headerBottom = ImGui.GetItemRectMax().Y;
            }

            if (supporter is not null)
            {
                float iconEdge = 38f * scale;
                Vector2 iconMin = cardMin + new Vector2(10f * scale);
                drawList.AddImage(supporter.Handle, iconMin, iconMin + new Vector2(iconEdge));
            }

            float cursorY = MathF.Max(headerY + 68f * scale, headerBottom + 9f * scale);
            IReadOnlyList<ProfileTagDefinition> tags = ProfileTagService.ResolveTags(profile.Tags);
            if (tags.Count > 0)
            {
                bool expanded = responsiveScale >= 1.08f;
                Vector4 tagBackground = new(0.08f, 0.08f, 0.1f, 0.82f);
                if (customAccent.HasValue)
                {
                    tagBackground = ProfileColorMath.BlendTint(
                        tagBackground,
                        accent,
                        ProfileColorMath.BoostBlend(accent, 0.35f));
                }

                Vector4 tagText = Luminance.MaximumContrastText(
                    ProfileColorMath.CompositeOver(tagBackground, backgroundSurface));
                var tagContext = new ProfileTagRenderContext(
                    scale,
                    drawList,
                    style,
                    tagBackground,
                    accent,
                    tagText,
                    _tagSegments,
                    _uiSharedService.GetIconOrNull,
                    _logger);
                Vector2 tagStart = new(cardMin.X + padding, cursorY);
                Vector2 tagSize = ProfileTagRenderer.RenderWrapped(
                    tags,
                    tagStart,
                    contentWidth,
                    tagContext,
                    expanded ? 6 : 4,
                    contentLayout.AlignRight);
                cursorY += tagSize.Y + style.ItemSpacing.Y;
            }

            float buttonHeight = 34f * scale;
            float buttonY = cardMax.Y - padding - buttonHeight;
            float descriptionHeight = MathF.Max(0f, buttonY - cursorY - 10f * scale);
            string description = ResolveDescription(profile);
            if (!string.IsNullOrEmpty(description) && descriptionHeight > ImGui.GetTextLineHeight())
            {
                DrawDescription(
                    lightfinderCid ?? user.UID,
                    description,
                    new Vector2(cardMin.X + padding, cursorY),
                    new Vector2(contentWidth, descriptionHeight),
                    contentLayout.AlignRight,
                    scale);
            }

            ImGui.SetCursorScreenPos(new Vector2(cardMin.X + padding, buttonY));
            using var openTextColorScope = ImRaii.PushColor(ImGuiCol.Text, buttonTextColor);
            using var openButtonColorScope = ImRaii.PushColor(ImGuiCol.Button, buttonColor);
            using var openButtonHoveredColorScope = ImRaii.PushColor(ImGuiCol.ButtonHovered, buttonHoveredColor);
            using var openButtonActiveColorScope = ImRaii.PushColor(ImGuiCol.ButtonActive, buttonActiveColor);
            return ImGui.Button("Open full profile", new Vector2(contentWidth, buttonHeight))
                ? QuickProfileAction.OpenFullProfile
                : QuickProfileAction.None;
        }

        private void DrawDescription(
            string ownerKey,
            string description,
            Vector2 position,
            Vector2 size,
            bool alignRight,
            float pixelScale)
        {
            ImGui.SetCursorScreenPos(position);
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoBackground
                | ImGuiWindowFlags.NoScrollbar;
            Vector2 itemSpacing = ImGui.GetStyle().ItemSpacing;
            using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero))
            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(itemSpacing.X, 0f)))
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 0f))
            using (var child = ImRaii.Child("##QuickPortraitDescription", size, false, flags))
            {
                if (!child)
                    return;

                using (_uiSharedService.GameFont.Push())
                {
                    using var wrap = ImRaiiScope.TextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
                    SeStringUtils.RenderSeStringMarkupAtCursor(description, alignRight);
                }

                float scrollY = ImGui.GetScrollY();
                float maxScrollY = ImGui.GetScrollMaxY();
                bool userScrolled = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem)
                    && MathF.Abs(ImGui.GetIO().MouseWheel) > float.Epsilon;
                float nextScrollY = _descriptionScroll.Update(
                    ownerKey,
                    description,
                    scrollY,
                    maxScrollY,
                    ImGui.GetIO().DeltaTime,
                    pixelScale,
                    userScrolled);
                if (MathF.Abs(nextScrollY - scrollY) > float.Epsilon)
                    ImGui.SetScrollY(nextScrollY);
            }
        }

        private static unsafe void DrawBottomScrim(
            ImDrawListPtr drawList,
            Vector2 cardMin,
            Vector2 cardMax,
            float scrimTop,
            float rounding,
            Vector4 color)
        {
            float height = MathF.Max(0f, cardMax.Y - scrimTop);
            if (height <= 0f)
                return;

            int firstVertex = drawList.VtxBuffer.Size;
            drawList.AddRectFilled(
                new Vector2(cardMin.X, scrimTop),
                cardMax,
                ImGui.GetColorU32(color with { W = 1f }),
                rounding,
                ImDrawFlags.RoundCornersBottom);

            ImDrawVert* vertices = drawList.VtxBuffer.Data;
            for (int i = firstVertex; i < drawList.VtxBuffer.Size; i++)
            {
                float progress = Math.Clamp((vertices[i].Pos.Y - scrimTop) / height, 0f, 1f);
                float smooth = progress * progress * (3f - 2f * progress);
                float edgeAlpha = ImGui.ColorConvertU32ToFloat4(vertices[i].Col).W;
                float alpha = 0.96f * smooth * Math.Clamp(color.W, 0f, 1f) * edgeAlpha;
                vertices[i].Col = ImGui.ColorConvertFloat4ToU32(color with { W = alpha });
            }
        }

        private static string ResolveDescription(LightlessUserProfileData profile)
            => profile.State switch
            {
                ProfileDataState.Loading => "Loading profile information...",
                ProfileDataState.Unavailable => "Profile information is temporarily unavailable.",
                _ when string.IsNullOrWhiteSpace(profile.Description) => string.Empty,
                _ => profile.Description
            };
    }
}
