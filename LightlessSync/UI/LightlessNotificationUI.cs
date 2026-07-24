using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Models;
using LightlessSync.UI.Style;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

public class LightlessNotificationUi : WindowMediatorSubscriberBase
{
    private const float _notificationMinHeight = 60f;
    private const float _notificationMaxHeight = 250f;
    private const float _windowPaddingOffset = 6f;
    private const float _slideAnimationDistance = 100f;
    private const float _outAnimationSpeedMultiplier = 0.7f;
    private const float _contentPaddingX = 12f;
    private const float _contentPaddingY = 10f;
    private const float _titleMessageSpacing = 8f;
    private const float _notificationRounding = 7f;
    private const float _borderSize = 1f;
    private const float _borderAlpha = 0.55f;
    private const float _actionButtonSpacing = 6f;
    private const float _bottomPadding = 2f;
    private const float _avatarSize = 54f;
    private const float _avatarGap = 10f;
    private const float _glassBlurStrength = 2.5f;
    private const float _glassNoiseOpacity = 0.12f;
    private const float _glassBackgroundOpacity = 185f / 255f;
    private const float _solidBackgroundOpacity = 0.95f;

    private readonly List<LightlessNotification> _notifications = [];
    private readonly Lock _notificationLock = new();
    private readonly LightlessConfigService _configService;
    private readonly LightlessProfileManager _lightlessProfileManager;
    private readonly ImageAssetService _imageAssets;
    private readonly Dictionary<string, float> _notificationYOffsets = [];
    private readonly Dictionary<string, float> _notificationTargetYOffsets = [];
    private readonly Dictionary<string, Vector4> _notificationBackgrounds = [];

    public LightlessNotificationUi(ILogger<LightlessNotificationUi> logger, LightlessMediator mediator, PerformanceCollectorService performanceCollector,
        LightlessConfigService configService, LightlessProfileManager lightlessProfileManager,
        ImageAssetService imageAssets)
        : base(logger, mediator, "Lightless Notifications##LightlessNotifications", performanceCollector)
    {
        _configService = configService;
        _lightlessProfileManager = lightlessProfileManager;
        _imageAssets = imageAssets;
        Flags = ImGuiWindowFlags.NoDecoration |
                ImGuiWindowFlags.NoMove | 
                ImGuiWindowFlags.NoResize | 
                ImGuiWindowFlags.NoSavedSettings |
                ImGuiWindowFlags.NoFocusOnAppearing |
                ImGuiWindowFlags.NoNav |
                ImGuiWindowFlags.NoBackground |
                ImGuiWindowFlags.NoCollapse |
                ImGuiWindowFlags.NoTitleBar |
                ImGuiWindowFlags.NoScrollbar |
                ImGuiWindowFlags.NoFocusOnAppearing |
                ImGuiWindowFlags.AlwaysAutoResize; 
                
                
        PositionCondition = ImGuiCond.Always;
        SizeCondition = ImGuiCond.FirstUseEver;
        IsOpen = false;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
        
        Mediator.Subscribe<LightlessNotificationMessage>(this, HandleNotificationMessage);
        Mediator.Subscribe<LightlessNotificationDismissMessage>(this, HandleNotificationDismissMessage);
        Mediator.Subscribe<ClearAllNotificationsMessage>(this, HandleClearAllNotifications);
    }
    private void HandleNotificationMessage(LightlessNotificationMessage message) => AddNotification(message.Notification);
    private void HandleNotificationDismissMessage(LightlessNotificationDismissMessage message) => RemoveNotification(message.NotificationId);
    private void HandleClearAllNotifications(ClearAllNotificationsMessage message) => ClearAllNotifications();

    public void AddNotification(LightlessNotification notification)
    {
        lock (_notificationLock)
        {
            var existingNotification = _notifications.FirstOrDefault(n => string.Equals(n.Id, notification.Id, StringComparison.Ordinal));
            if (existingNotification != null)
            {
                UpdateExistingNotification(existingNotification, notification);
            }
            else
            {
                _notifications.Add(notification);
                _logger.LogTrace("Added new notification: {Title}", notification.Title);
            }
            
            if (!IsOpen) IsOpen = true;
        }
    }
    
    private void UpdateExistingNotification(LightlessNotification existing, LightlessNotification updated)
    {
        existing.Message = updated.Message;
        existing.Progress = updated.Progress;
        existing.ShowProgress = updated.ShowProgress;
        existing.Title = updated.Title;
        
        // Reset the duration timer on every update for download notifications
        if (updated.Type == NotificationType.Download)
        {
            existing.CreatedAt = DateTime.UtcNow;
        }
        
        _logger.LogTrace("Updated existing notification: {Title}", updated.Title);
    }

    public void RemoveNotification(string id)
    {
        lock (_notificationLock)
        {
            var notification = _notifications.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (notification != null)
            {
                StartOutAnimation(notification);
            }
        }
    }
    
    public void ClearAllNotifications()
    {
        lock (_notificationLock)
        {
            foreach (var notification in _notifications)
            {
                StartOutAnimation(notification);
            }
        }
    }
    
    private static void StartOutAnimation(LightlessNotification notification)
    {
        notification.IsAnimatingOut = true;
        notification.IsAnimatingIn = false;
    }
    
    private static bool ShouldRemoveNotification(LightlessNotification notification) =>
        notification.IsAnimatingOut && notification.AnimationProgress <= 0.01f;

    protected override void DrawInternal()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);

        lock (_notificationLock)
        {
            UpdateNotifications();

            if (_notifications.Count == 0)
            {
                ImGui.PopStyleVar();
                IsOpen = false;
                return;
            }

            var viewport = ImGui.GetMainViewport();
            
            // Window auto-resizes based on content (AlwaysAutoResize flag)
            Position = CalculateWindowPosition(viewport);
            PositionCondition = ImGuiCond.Always;
            
            DrawAllNotifications();
        }

        ImGui.PopStyleVar();
    }
    
    private Vector2 CalculateWindowPosition(ImGuiViewportPtr viewport)
    {
        var corner = _configService.Current.NotificationCorner;
        var offsetX = _configService.Current.NotificationOffsetX;
        var offsetY = _configService.Current.NotificationOffsetY;
        var width = _configService.Current.NotificationWidth;

        float posX = corner == NotificationCorner.Left
            ? viewport.WorkPos.X + offsetX - _windowPaddingOffset
            : viewport.WorkPos.X + viewport.WorkSize.X - width - offsetX - _windowPaddingOffset;

        float posY = viewport.WorkPos.Y + offsetY;

        return new Vector2(posX, posY);
    }
    
    private void DrawAllNotifications()
    {
        var startY = ImGui.GetCursorPosY();

        for (int i = 0; i < _notifications.Count; i++)
        {
            var notification = _notifications[i];

            if (_notificationYOffsets.TryGetValue(notification.Id, out var yOffset))
                ImGui.SetCursorPosY(startY + yOffset);

            DrawNotification(notification);
        }
    }

    private void UpdateNotifications()
    {
        var deltaTime = ImGui.GetIO().DeltaTime;
        EnforceMaxNotificationLimit();
        UpdateAnimationsAndRemoveExpired(deltaTime);
    }
    
    private void EnforceMaxNotificationLimit()
    {
        var maxNotifications = _configService.Current.MaxSimultaneousNotifications;
        while (_notifications.Count(n => !n.IsAnimatingOut) > maxNotifications)
        {
            var oldestNotification = _notifications
                .Where(n => !n.IsAnimatingOut)
                .OrderBy(n => n.CreatedAt)
                .FirstOrDefault();
            
            if (oldestNotification != null)
            {
                StartOutAnimation(oldestNotification);
            }
        }
    }
    
    private void UpdateAnimationsAndRemoveExpired(float deltaTime)
    {
        UpdateTargetYPositions();
        
        for (int i = _notifications.Count - 1; i >= 0; i--)
        {
            var notification = _notifications[i];
            UpdateNotificationAnimation(notification, deltaTime);
            UpdateNotificationYOffset(notification, deltaTime);
            
            if (ShouldRemoveNotification(notification))
            {
                _notifications.RemoveAt(i);
                _notificationYOffsets.Remove(notification.Id);
                _notificationTargetYOffsets.Remove(notification.Id);
                _notificationBackgrounds.Remove(notification.Id);
            }
        }
    }
    
    private void UpdateTargetYPositions()
    {
        float currentY = 0f;
        
        for (int i = 0; i < _notifications.Count; i++)
        {
            var notification = _notifications[i];
            
            if (!_notificationTargetYOffsets.ContainsKey(notification.Id))
            {
                _notificationTargetYOffsets[notification.Id] = currentY;
                _notificationYOffsets[notification.Id] = currentY;
            }
            else
            {
                _notificationTargetYOffsets[notification.Id] = currentY;
            }
            
            currentY += CalculateNotificationHeight(notification) + _configService.Current.NotificationSpacing;
        }
    }
    
    private void UpdateNotificationYOffset(LightlessNotification notification, float deltaTime)
    {
        if (!_notificationYOffsets.ContainsKey(notification.Id) || !_notificationTargetYOffsets.ContainsKey(notification.Id))
            return;
        
        var current = _notificationYOffsets[notification.Id];
        var target = _notificationTargetYOffsets[notification.Id];
        var diff = target - current;
        
        if (Math.Abs(diff) < 0.5f)
        {
            _notificationYOffsets[notification.Id] = target;
        }
        else
        {
            var speed = _configService.Current.NotificationSlideSpeed;
            _notificationYOffsets[notification.Id] = current + (diff * deltaTime * speed);
        }
    }
    
    private void UpdateNotificationAnimation(LightlessNotification notification, float deltaTime)
    {
        if (notification.IsAnimatingIn && notification.AnimationProgress < 1f)
        {
            notification.AnimationProgress = Math.Min(1f, 
                notification.AnimationProgress + deltaTime * _configService.Current.NotificationAnimationSpeed);
        }
        else if (notification.IsAnimatingOut && notification.AnimationProgress > 0f)
        {
            notification.AnimationProgress = Math.Max(0f, 
                notification.AnimationProgress - deltaTime * _configService.Current.NotificationAnimationSpeed * _outAnimationSpeedMultiplier);
        }
        else if (!notification.IsAnimatingOut && !notification.IsDismissed)
        {
            notification.IsAnimatingIn = false;
            
            if (notification.IsExpired)
            {
                StartOutAnimation(notification);
            }
        }
    }
    
    private Vector2 CalculateSlideOffset(float alpha)
    {
        var distance = (1f - alpha) * _slideAnimationDistance;
        var corner = _configService.Current.NotificationCorner;
        return corner == NotificationCorner.Left ? new Vector2(-distance, 0) : new Vector2(distance, 0);
    }

    private void DrawNotification(LightlessNotification notification)
    {
        var alpha = notification.AnimationProgress;
        if (alpha <= 0f) return;

        var slideOffset = CalculateSlideOffset(alpha);
        var originalCursorPos = ImGui.GetCursorPos();
        ImGui.SetCursorPos(originalCursorPos + slideOffset);

        var notificationHeight = CalculateNotificationHeight(notification);
        var notificationWidth = _configService.Current.NotificationWidth;
        
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        
        using var child = ImRaii.Child($"notification_{notification.Id}", 
            new Vector2(notificationWidth, notificationHeight), 
            false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoBackground);
            
        if (child.Success)
        {
            DrawNotificationContent(notification, alpha);
        }
        
        ImGui.PopStyleVar();
    }

    private void DrawNotificationContent(LightlessNotification notification, float alpha)
    {
        var drawList = ImGui.GetWindowDrawList();
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        
        var accentColor = GetNotificationAccentColor(notification.Type);
        var bgColor = CalculateBackgroundColor(notification, alpha, ImGui.IsWindowHovered(), accentColor);
        var accentColorWithAlpha = accentColor;
        accentColorWithAlpha.W *= alpha;
        
        var cornerFlags = GetEdgeAwareCornerFlags();

        HandleClickToDismiss(notification);
        DrawGlassBackdrop(drawList, windowPos, windowSize, alpha);
        DrawBackground(drawList, windowPos, windowSize, bgColor, cornerFlags);
        DrawDurationProgressBar(notification, alpha, windowPos, windowSize, drawList, accentColorWithAlpha);
        
        // Draw download progress bar above duration bar for download notifications
        if (notification.Type == NotificationType.Download && notification.ShowProgress)
        {
            DrawDownloadProgressBar(notification, alpha, windowPos, windowSize, drawList);
        }
        
        // Draw border last so it's always on top
        DrawBorder(drawList, windowPos, windowSize, accentColor, alpha, cornerFlags);
        DrawAvatar(notification, drawList, windowPos, windowSize, alpha, accentColor);
        DrawNotificationText(notification, alpha, accentColorWithAlpha);
    }

    private static bool HasAvatar(LightlessNotification notification) => notification.ProfileUser is not null;

    private static float ContentLeftPad(LightlessNotification notification)
        => _contentPaddingX + (HasAvatar(notification) ? _avatarSize + _avatarGap : 0f);

    private static float ContentWidthFor(LightlessNotification notification, float windowWidth)
        => windowWidth - ContentLeftPad(notification) - _contentPaddingX;

    private void DrawAvatar(LightlessNotification notification, ImDrawListPtr drawList, Vector2 windowPos, Vector2 windowSize, float alpha, Vector4 accentColor)
    {
        if (!HasAvatar(notification))
        {
            return;
        }

        var texture = GetAvatarTexture(notification);
        if (texture is null)
        {
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var avatarY = (windowSize.Y - _avatarSize) * 0.5f;
        var min = windowPos + new Vector2(_contentPaddingX, avatarY);
        var max = min + new Vector2(_avatarSize, _avatarSize);
        var radius = _avatarSize * 0.5f;
        var center = min + new Vector2(radius);
        var tint = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, alpha));

        drawList.AddImageRounded(texture.Handle, min, max, Vector2.Zero, Vector2.One, tint, radius);
        var ringColor = new Vector4(accentColor.X, accentColor.Y, accentColor.Z, 0.82f * alpha);
        drawList.AddCircle(center, radius, ImGui.ColorConvertFloat4ToU32(ringColor), 32, 1.5f * scale);
    }

    private IDalamudTextureWrap? GetAvatarTexture(LightlessNotification notification)
    {
        if (notification.ProfileUser is null)
        {
            return null;
        }

        var profile = _lightlessProfileManager.GetLightlessUserProfile(notification.ProfileUser);
        return profile.ProfileImage.IsEmpty ? null : _imageAssets.GetTexture(profile.ProfileImage);
    }
    
    private Vector4 CalculateBackgroundColor(LightlessNotification notification, float alpha, bool isHovered, Vector4 accentColor)
    {
        var baseOpacity = MainStyle.ShouldUseTheme ? _glassBackgroundOpacity : _solidBackgroundOpacity;
        var finalOpacity = baseOpacity * alpha;
        
        float boost = Luminance.ComputeHighlight(null, accentColor);
        
        var baseBg = new Vector4(
            30f/255f + boost,
            30f/255f + boost,
            30f/255f + boost,
            finalOpacity
        );
        
        if (!_notificationBackgrounds.ContainsKey(notification.Id))
        {
            _notificationBackgrounds[notification.Id] = baseBg;
        }
        
        var currentBg = _notificationBackgrounds[notification.Id];
        var bgColor = Luminance.BackgroundContrast(null, accentColor, baseBg, ref currentBg);
        _notificationBackgrounds[notification.Id] = currentBg;
        
        bgColor.W = finalOpacity;
        if (isHovered)
        {
            bgColor = new Vector4(
                bgColor.X * 1.1f,
                bgColor.Y * 1.1f,
                bgColor.Z * 1.1f,
                Math.Min(bgColor.W, 0.98f)
            );
        }
        
        return bgColor;
    }
    
    private void HandleClickToDismiss(LightlessNotification notification)
    {
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        bool hovered = ImGui.IsMouseHoveringRect(pos, new Vector2(pos.X + size.X, pos.Y + size.Y));

        if ((hovered || ImGui.IsWindowHovered()) && 
            _configService.Current.DismissNotificationOnClick && 
            notification.Actions.Count == 0 && 
            ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            notification.IsDismissed = true;
            StartOutAnimation(notification);
        }
    }
    
    private static void DrawGlassBackdrop(ImDrawListPtr drawList, Vector2 windowPos, Vector2 windowSize, float alpha)
    {
        if (!MainStyle.ShouldUseTheme
            || ImGui.GetWindowViewport().ID != ImGui.GetMainViewport().ID)
        {
            return;
        }

        var rounding = _notificationRounding * ImGuiHelpers.GlobalScale;
        ImGuiHelpers.PrependBlurBehind(
            drawList,
            windowPos,
            windowPos + windowSize,
            _glassBlurStrength * alpha,
            rounding,
            noiseOpacity: _glassNoiseOpacity * alpha);
    }

    private static void DrawBackground(ImDrawListPtr drawList, Vector2 windowPos, Vector2 windowSize, Vector4 bgColor, ImDrawFlags cornerFlags)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var rounding = _notificationRounding * scale;
        drawList.AddRectFilled(
            windowPos,
            windowPos + windowSize,
            ImGui.ColorConvertFloat4ToU32(bgColor),
            rounding,
            cornerFlags
        );
    }
    
    private static void DrawBorder(ImDrawListPtr drawList, Vector2 windowPos, Vector2 windowSize, Vector4 accentColor, float alpha, ImDrawFlags cornerFlags)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var rounding = _notificationRounding * scale;
        var borderThickness = _borderSize * scale;
        var borderColor = new Vector4(accentColor.X, accentColor.Y, accentColor.Z, _borderAlpha * alpha);
        drawList.AddRect(
            windowPos,
            windowPos + windowSize,
            ImGui.ColorConvertFloat4ToU32(borderColor),
            rounding,
            cornerFlags,
            borderThickness
        );
    }
    
    private void DrawDurationProgressBar(LightlessNotification notification, float alpha, Vector2 windowPos, Vector2 windowSize, ImDrawListPtr drawList, Vector4 accentColor)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var progress = CalculateDurationProgress(notification);
        var progressWidth = _configService.Current.NotificationDurationBarWidth * scale;
        
        var corner = _configService.Current.NotificationCorner;
        var isLeft = corner == NotificationCorner.Left;
        
        // Vertical bar on the edge side (non-rounded side)
        float barX = isLeft ? windowPos.X : windowPos.X + windowSize.X - progressWidth;
        float progressHeight = windowSize.Y * (1f - progress);

        // Draw accent-colored background for duration bar (full height, dimmed)
        var bgColor = accentColor;
        bgColor.W *= 0.3f * alpha;
        drawList.AddRectFilled(
            new Vector2(barX, windowPos.Y),
            new Vector2(barX + progressWidth, windowPos.Y + windowSize.Y),
            ImGui.ColorConvertFloat4ToU32(bgColor)
        );
        
        // Draw remaining duration (fills from bottom to top as time passes)
        if (progress < 1f)
        {
            var progressColor = accentColor;
            progressColor.W *= alpha;
            
            drawList.AddRectFilled(
                new Vector2(barX, windowPos.Y + progressHeight),
                new Vector2(barX + progressWidth, windowPos.Y + windowSize.Y),
                ImGui.ColorConvertFloat4ToU32(progressColor)
            );
        }
    }
    
    private static void DrawDownloadProgressBar(LightlessNotification notification, float alpha, Vector2 windowPos, Vector2 windowSize, ImDrawListPtr drawList)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var progress = Math.Clamp(notification.Progress, 0f, 1f);
        var progressBarColor = UIColors.Get("LightlessGreen");
        var progressHeight = 3f * scale;
        var progressY = windowPos.Y + windowSize.Y - progressHeight;
        var progressWidth = windowSize.X * progress;

        DrawProgressBackground(drawList, windowPos, progressY, progressHeight, windowSize.X, progressBarColor, alpha);
        
        if (progress > 0)
        {
            DrawProgressForeground(drawList, windowPos, progressY, progressHeight, progressWidth, progressBarColor, alpha);
        }
    }
    
    private static float CalculateDurationProgress(LightlessNotification notification)
    {
        // Calculate duration timer progress
        var elapsed = DateTime.UtcNow - notification.CreatedAt;
        return Math.Min(1.0f, (float)(elapsed.TotalSeconds / notification.Duration.TotalSeconds));
    }
    
    private static void DrawProgressBackground(ImDrawListPtr drawList, Vector2 windowPos, float progressY, float progressHeight, float windowWidth, Vector4 progressBarColor, float alpha)
    {
        var bgProgressColor = new Vector4(progressBarColor.X * 0.3f, progressBarColor.Y * 0.3f, progressBarColor.Z * 0.3f, 0.3f * alpha);
        drawList.AddRectFilled(
            new Vector2(windowPos.X, progressY),
            new Vector2(windowPos.X + windowWidth, progressY + progressHeight),
            ImGui.ColorConvertFloat4ToU32(bgProgressColor)
        );
    }
    
    private static void DrawProgressForeground(ImDrawListPtr drawList, Vector2 windowPos, float progressY, float progressHeight, float progressWidth, Vector4 progressBarColor, float alpha)
    {
        var progressColor = progressBarColor;
        progressColor.W *= alpha;
        
        drawList.AddRectFilled(
            new Vector2(windowPos.X, progressY),
            new Vector2(windowPos.X + progressWidth, progressY + progressHeight),
            ImGui.ColorConvertFloat4ToU32(progressColor)
        );
    }

    private void DrawNotificationText(LightlessNotification notification, float alpha, Vector4 accentColor)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var leftPad = ContentLeftPad(notification);
        var contentPos = new Vector2(leftPad, _contentPaddingY);
        var windowSize = ImGui.GetWindowSize();
        var contentWidth = ContentWidthFor(notification, windowSize.X);

        using var _ = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * scale);

        ImGui.SetCursorPos(contentPos);

        var titleHeight = DrawTitle(notification, contentWidth, alpha);

        DrawTitleSeparator(contentPos, contentWidth, titleHeight, accentColor);

        DrawMessage(notification, contentPos, contentWidth, titleHeight, alpha);

        if (HasActions(notification))
        {
            PositionActionsAtBottom(windowSize.Y, leftPad);
            DrawNotificationActions(notification, contentWidth, alpha);
        }
    }
    
    private static void DrawTitleSeparator(Vector2 contentPos, float contentWidth, float titleHeight, Vector4 accentColor)
    {
        var drawList = ImGui.GetWindowDrawList();
        var windowPos = ImGui.GetWindowPos();
        var scale = ImGuiHelpers.GlobalScale;
        var separatorY = windowPos.Y + contentPos.Y + titleHeight + (2f * scale);
        var separatorHeight = 2f * scale;
        
        drawList.AddRectFilled(
            new Vector2(windowPos.X + contentPos.X, separatorY),
            new Vector2(windowPos.X + contentPos.X + contentWidth, separatorY + separatorHeight),
            ImGui.ColorConvertFloat4ToU32(accentColor)
        );
    }
    
    private static bool HasActions(LightlessNotification notification) =>
        notification.Actions.Count > 0;

    private static void PositionActionsAtBottom(float windowHeight, float leftPad)
    {
        var actionHeight = ImGui.GetFrameHeight();
        var bottomY = windowHeight - _contentPaddingY - actionHeight;
        ImGui.SetCursorPosY(bottomY);
        ImGui.SetCursorPosX(leftPad);
    }
    
    private float DrawTitle(LightlessNotification notification, float contentWidth, float alpha)
    {
        var titleColor = new Vector4(1f, 1f, 1f, alpha);
        var titleText = FormatTitleText(notification);
        
        using (ImRaii.PushColor(ImGuiCol.Text, titleColor))
        {
            return DrawWrappedText(titleText, contentWidth);
        }
    }
    
    private string FormatTitleText(LightlessNotification notification)
    {
        if (!_configService.Current.ShowNotificationTimestamp)
            return notification.Title;
            
        var timestamp = notification.CreatedAt.ToLocalTime().ToString("HH:mm:ss");
        return $"[{timestamp}] {notification.Title}";
    }
    
    private static float DrawWrappedText(string text, float wrapWidth)
    {
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapWidth);
        var startY = ImGui.GetCursorPosY();
        ImGui.TextWrapped(text);
        var height = ImGui.GetCursorPosY() - startY;
        ImGui.PopTextWrapPos();
        return height;
    }
    
    private static void DrawMessage(LightlessNotification notification, Vector2 contentPos, float contentWidth, float titleHeight, float alpha)
    {
        if (string.IsNullOrEmpty(notification.Message)) return;
        
        var messagePos = contentPos + new Vector2(0f, titleHeight + _titleMessageSpacing);
        var messageColor = new Vector4(0.9f, 0.9f, 0.9f, alpha);
        
        ImGui.SetCursorPos(messagePos);
        
        using (ImRaii.PushColor(ImGuiCol.Text, messageColor))
        {
            DrawWrappedText(notification.Message, contentWidth);
        }
    }

    private void DrawNotificationActions(LightlessNotification notification, float availableWidth, float alpha)
    {
        var buttonWidth = CalculateActionButtonWidth(notification.Actions.Count, availableWidth);
        
        //_logger.LogTrace("Drawing {ActionCount} notification actions, buttonWidth: {ButtonWidth}, availableWidth: {AvailableWidth}", 
        //    notification.Actions.Count, buttonWidth, availableWidth);
        
        var startX = ImGui.GetCursorPosX();
        
        for (int i = 0; i < notification.Actions.Count; i++)
        {
            if (i > 0)
            {
                ImGui.SameLine();
                PositionActionButton(i, startX, buttonWidth);
            }
            DrawActionButton(notification.Actions[i], notification, alpha, buttonWidth);
        }
    }
    
    private static float CalculateActionButtonWidth(int actionCount, float availableWidth)
    {
        var totalSpacing = (actionCount - 1) * _actionButtonSpacing;
        return (availableWidth - totalSpacing) / actionCount;
    }
    
    private static void PositionActionButton(int index, float startX, float buttonWidth)
    {
        var xPosition = startX + index * (buttonWidth + _actionButtonSpacing);
        ImGui.SetCursorPosX(xPosition);
    }

    private void DrawActionButton(LightlessNotificationAction action, LightlessNotification notification, float alpha, float buttonWidth)
    {
        //_logger.LogTrace("Drawing action button: {ActionId} - {ActionLabel}, width: {ButtonWidth}", action.Id, action.Label, buttonWidth);
        
        var buttonColor = action.Color;
        buttonColor.W *= alpha;
        
        var hoveredColor = buttonColor * 1.1f;
        hoveredColor.W = buttonColor.W;
        
        var activeColor = buttonColor * 0.9f;
        activeColor.W = buttonColor.W;
        
        using (ImRaii.PushColor(ImGuiCol.Button, buttonColor))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, hoveredColor))
        using (ImRaii.PushColor(ImGuiCol.ButtonActive, activeColor))
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(1f, 1f, 1f, alpha)))
        {
            var buttonPressed = false;
            
            if (action.Icon != FontAwesomeIcon.None)
            {
                buttonPressed = DrawIconTextButton(action.Icon, action.Label, buttonWidth);
            }
            else
            {
                buttonPressed = ImGui.Button(action.Label, new Vector2(buttonWidth, 0));
            }
            
            if (!string.IsNullOrEmpty(action.Tooltip) && ImGui.IsItemHovered())
            {
                ImGui.SetTooltip(action.Tooltip);
            }

            if (buttonPressed)
            {
                try
                {
                    //_logger.LogTrace("Executing action: {ActionId}", action.Id);
                    action.OnClick(notification);
                    //_logger.LogTrace("Action executed successfully: {ActionId}", action.Id);
                }
                catch (Exception)
                {
                    //_logger.LogError(ex, "Error executing notification action: {ActionId}", action.Id);
                }
            }
        }
    }
    
    private static bool DrawIconTextButton(FontAwesomeIcon icon, string text, float width)
    {
        var drawList = ImGui.GetWindowDrawList();
        ImGui.GetCursorScreenPos();
        var frameHeight = ImGui.GetFrameHeight();
        
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            iconSize = ImGui.CalcTextSize(icon.ToIconString());
        }
        
        var textSize = ImGui.CalcTextSize(text);
        var spacing = 3f * ImGuiHelpers.GlobalScale;
        var totalTextWidth = iconSize.X + spacing + textSize.X;
        
        var buttonPressed = ImGui.InvisibleButton($"btn_{icon}_{text}", new Vector2(width, frameHeight));
        
        var buttonMin = ImGui.GetItemRectMin();
        var buttonMax = ImGui.GetItemRectMax();
        var buttonSize = buttonMax - buttonMin;
        
        var buttonColor = ImGui.GetColorU32(ImGuiCol.Button);
        if (ImGui.IsItemHovered())
            buttonColor = ImGui.GetColorU32(ImGuiCol.ButtonHovered);
        if (ImGui.IsItemActive())
            buttonColor = ImGui.GetColorU32(ImGuiCol.ButtonActive);
        
        var scale = ImGuiHelpers.GlobalScale;
        drawList.AddRectFilled(buttonMin, buttonMax, buttonColor, _notificationRounding * scale * 0.5f);
        
        var iconPos = buttonMin + new Vector2((buttonSize.X - totalTextWidth) / 2f, (buttonSize.Y - iconSize.Y) / 2f);
        var textPos = iconPos + new Vector2(iconSize.X + spacing, (iconSize.Y - textSize.Y) / 2f);
        
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        
        // Draw icon
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            drawList.AddText(iconPos, textColor, icon.ToIconString());
        }
        
        // Draw text
        drawList.AddText(textPos, textColor, text);
        
        return buttonPressed;
    }

    private float CalculateNotificationHeight(LightlessNotification notification)
    {
        var contentWidth = ContentWidthFor(notification, _configService.Current.NotificationWidth);
        var scale = ImGuiHelpers.GlobalScale;
        var height = _contentPaddingY;
        
        height += CalculateTitleHeight(notification, contentWidth);
        height += _titleMessageSpacing;
        height += CalculateMessageHeight(notification, contentWidth);
        
        if (notification.ShowProgress)
        {
            height += 12f;
        }
        
        if (notification.Actions.Count > 0)
        {
            height += 8f * scale;
            height += ImGui.GetFrameHeight();
            height += _contentPaddingY;
        }
        else
        {
            height += _bottomPadding;
        }

        if (HasAvatar(notification))
            height = MathF.Max(height, _contentPaddingY + _avatarSize + _bottomPadding);

        return Math.Clamp(height, _notificationMinHeight, _notificationMaxHeight);
    }
    
    private float CalculateTitleHeight(LightlessNotification notification, float contentWidth)
    {
        var titleText = _configService.Current.ShowNotificationTimestamp
            ? $"[{notification.CreatedAt.ToLocalTime():HH:mm:ss}] {notification.Title}"
            : notification.Title;
        
        return ImGui.CalcTextSize(titleText, true, contentWidth).Y;
    }
    
    private static float CalculateMessageHeight(LightlessNotification notification, float contentWidth)
    {
        if (string.IsNullOrEmpty(notification.Message)) return 0f;
        
        var messageHeight = ImGui.CalcTextSize(notification.Message, true, contentWidth).Y;
        return 4f + messageHeight;
    }

    private static Vector4 GetNotificationAccentColor(NotificationType type)
    {
        return type switch
        {
            NotificationType.Info => UIColors.Get("LightlessPurple"),
            NotificationType.Warning => UIColors.Get("LightlessYellow"),
            NotificationType.Error => UIColors.Get("DimRed"),
            NotificationType.PairRequest => UIColors.Get("LightlessBlue"),
            NotificationType.Download => UIColors.Get("LightlessGreen"),
            NotificationType.Performance => UIColors.Get("LightlessOrange"),

            _ => UIColors.Get("LightlessPurple")
        };
    }
    
    private ImDrawFlags GetEdgeAwareCornerFlags()
    {
        var corner = _configService.Current.NotificationCorner;
        return corner == NotificationCorner.Left
            ? ImDrawFlags.RoundCornersRight
            : ImDrawFlags.RoundCornersLeft;
    }
}