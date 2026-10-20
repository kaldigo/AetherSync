using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI
{
    public sealed partial class QuickProfileUi : WindowMediatorSubscriberBase
    {
        private readonly LightlessConfigService _configService;
        private readonly DalamudUtilService _dalamudUtilService;
        private readonly LightlessProfileManager _lightlessProfileManager;
        private readonly UiSharedService _uiSharedService;
        private readonly ImageAssetService _imageAssets;
        private readonly QuickProfileSession _session = new();
        private readonly QuickProfileDescriptionScroll _descriptionScroll = new();
        private readonly List<SeStringUtils.SeStringSegment> _tagSegments = [];
        private Vector2 _compactPosition;
        private Vector2 _compactSize;

        internal void DismissTransientForUiHide()
        {
            if (!_session.IsPinned)
                CloseQuickProfile();
        }

        public QuickProfileUi(
            ILogger<QuickProfileUi> logger,
            LightlessMediator mediator,
            LightlessConfigService configService,
            DalamudUtilService dalamudUtilService,
            LightlessProfileManager lightlessProfileManager,
            UiSharedService uiSharedService,
            ImageAssetService imageAssets,
            PerformanceCollectorService performanceCollectorService)
            : base(
                logger,
                mediator,
                "###LightlessSyncQuickProfileUI",
                performanceCollectorService,
                subscribeToUiToggle: false)
        {
            _configService = configService;
            _dalamudUtilService = dalamudUtilService;
            _lightlessProfileManager = lightlessProfileManager;
            _uiSharedService = uiSharedService;
            _imageAssets = imageAssets;

            Flags = ImGuiWindowFlags.NoDecoration
                | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoBackground;
            Size = new Vector2(QuickProfileWidth, QuickProfileHeight);
            SizeCondition = ImGuiCond.Always;

            Mediator.Subscribe<ShowQuickProfileOnHoverMessage>(this, message => RunOnFramework(() =>
            {
                if (_session.TryShowHovered(QuickProfileTarget.FromPair(message.Pair)))
                    IsOpen = true;
            }));
            Mediator.Subscribe<HideQuickProfileOnHoverMessage>(this, message => RunOnFramework(() =>
                _session.HideHovered(message.Uid, Environment.TickCount64)));
            Mediator.Subscribe<QuickProfileOpenMessage>(this, message => RunOnFramework(() =>
            {
                _session.ShowPinned(new QuickProfileTarget(message.User, message.Pair, message.LightfinderCid)
                {
                    PlayerName = message.LightfinderCid is { } hashedCid
                        ? _dalamudUtilService.FindPlayerByNameHash(hashedCid).Name
                        : message.Pair?.PlayerName,
                });
                IsOpen = true;
                BringToFront();
            }));
            Mediator.Subscribe<UserDecorationUpdatedMessage>(this, message => RunOnFramework(() =>
                _session.UpdateUser(message.UserData)));
            Mediator.Subscribe<CompactUiBoundsChangedMessage>(this, message => RunOnFramework(() =>
            {
                _compactSize = message.Size;
                _compactPosition = message.Position;
                UpdatePlacement();
            }));
            Mediator.Subscribe<QuickProfilePlacementChangedMessage>(this, _ => RunOnFramework(UpdatePlacement));

            IsOpen = false;
        }

        protected override void DrawInternal()
        {
            if (_session.Target is not { } target)
            {
                IsOpen = false;
                return;
            }

            QuickProfileAction action;
            float responsiveScale = ProfileMediaLayout.ResponsiveScale(
                new Vector2(QuickProfileWidth, QuickProfileHeight),
                ImGui.GetWindowSize(),
                ImGuiHelpers.GlobalScale,
                MinimumQuickProfileScale,
                MaximumQuickProfileScale);
            float contentScale = MathF.Min(1f, responsiveScale);
            ImGuiStylePtr style = ImGui.GetStyle();
            using var itemSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, style.ItemSpacing * contentScale);
            using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, style.FramePadding * contentScale);
            using var frameRounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, style.FrameRounding * contentScale);
            ImGui.SetWindowFontScale(contentScale);
            try
            {
                action = DrawQuickProfileCard(target, _session.IsPinned, responsiveScale, contentScale);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to draw quick profile");
                CloseQuickProfile();
                return;
            }
            finally
            {
                ImGui.SetWindowFontScale(1f);
            }

            if (action == QuickProfileAction.OpenFullProfile)
                Mediator.Publish(target.CreateOpenRequest(ProfileOpenIntent.FullProfile));
            if (action != QuickProfileAction.None)
            {
                CloseQuickProfile();
                return;
            }

            bool cardHovered = ImGui.IsWindowHovered(
                ImGuiHoveredFlags.RootAndChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
            if (_session.ShouldClose(cardHovered, Environment.TickCount64))
                CloseQuickProfile();
        }

        private void UpdatePlacement()
        {
            if (!QuickProfilePlacement.HasBounds(_compactSize))
                return;

            Vector2 quickProfileSize = ProfileMediaLayout.ScaleToFit(
                new Vector2(QuickProfileWidth, QuickProfileHeight),
                _compactSize,
                ImGuiHelpers.GlobalScale,
                MinimumQuickProfileScale,
                MaximumQuickProfileScale);
            Size = quickProfileSize;
            Position = QuickProfilePlacement.Calculate(
                _compactPosition,
                _compactSize,
                quickProfileSize,
                ImGuiHelpers.GlobalScale,
                _configService.Current.QuickProfileOnRight);
        }

        private void RunOnFramework(Action action)
            => _ = _dalamudUtilService.RunOnFrameworkThread(action);

        internal void CloseQuickProfile()
        {
            _session.Clear();
            _descriptionScroll.Reset();
            IsOpen = false;
        }

        internal void ClosePinnedProfile()
        {
            if (_session.IsPinned)
                CloseQuickProfile();
        }

        private enum QuickProfileAction
        {
            None,
            Close,
            OpenFullProfile
        }
    }

    internal static class QuickProfilePlacement
    {
        public static bool HasBounds(Vector2 compactPhysicalSize)
            => compactPhysicalSize.X > 0f && compactPhysicalSize.Y > 0f;

        public static Vector2 Calculate(
            Vector2 compactPosition,
            Vector2 compactPhysicalSize,
            Vector2 quickProfileLogicalSize,
            float globalScale,
            bool onRight)
        {
            float x = onRight
                ? compactPosition.X + compactPhysicalSize.X
                : compactPosition.X - quickProfileLogicalSize.X * globalScale;
            return new Vector2(x, compactPosition.Y);
        }
    }
}
