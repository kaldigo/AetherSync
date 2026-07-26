using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using LightlessSync.LightlessConfiguration;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI;

public sealed class TitleScreenUi : Window
{
    private readonly AnimatedHeader _animatedHeader = new()
    {
        EnableBottomGradient = false,
    };

    private readonly LightlessConfigService _configService;
    private readonly IClientState _clientState;
    private bool _needsCenter = true;

    private const float WindowWidth = 400f;
    private const float WindowHeight = 165f;

    public TitleScreenUi(LightlessConfigService configService, IClientState clientState)
        : base("Lightless Sync###LightlessTitleScreen")
    {
        _configService = configService;
        _clientState = clientState;

        IsOpen = false;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(WindowWidth, WindowHeight),
            MaximumSize = new Vector2(WindowWidth, WindowHeight),
        };
        Flags = ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoTitleBar
              | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
    }

    public override void PreOpenCheck()
    {
        base.PreOpenCheck();
        if (_clientState.IsLoggedIn)
        {
            IsOpen = false;
        }
    }

    public override void PreDraw()
    {
        base.PreDraw();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        if (_needsCenter)
        {
            _needsCenter = false;
            var viewport = ImGui.GetMainViewport();
            var center = viewport.GetCenter();
            var windowSize = new Vector2(WindowWidth * ImGuiHelpers.GlobalScale, WindowHeight * ImGuiHelpers.GlobalScale);
            ImGui.SetNextWindowPos(center - windowSize / 2f, ImGuiCond.Always);
        }
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar(2);
        base.PostDraw();
    }

    public override void OnOpen()
    {
        _needsCenter = true;
        base.OnOpen();
    }

    public override void Draw()
    {
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;

        var contentWidth = ImGui.GetContentRegionAvail().X;
        var contentHeight = ImGui.GetContentRegionAvail().Y;
        _animatedHeader.Height = contentHeight;

        var scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurple");

        _animatedHeader.Draw(contentWidth, (headerStart, headerEnd) =>
        {
            var headerWidth = headerEnd.X - headerStart.X;

            // Title — centered, upper third
            var title = "Lightless Sync";
            ImGui.SetWindowFontScale(1.4f);
            var titleSize = ImGui.CalcTextSize(title);
            var titleX = headerStart.X + (headerWidth - titleSize.X) / 2f;
            var titleY = headerStart.Y + 14f * scale;
            ImGui.SetCursorScreenPos(new Vector2(titleX, titleY));
            ImGui.TextColored(new Vector4(0.95f, 0.95f, 0.95f, 1.0f), title);
            ImGui.SetWindowFontScale(1.0f);

            // Card — overlapping the header
            var padding = 16f * scale;
            var cardStartX = headerStart.X + padding;
            var cardStartY = titleY + titleSize.Y + 12f * scale;
            var cardWidth = headerWidth - (padding * 2f);

            var line1 = "Lightless will let others see you as you see yourself.";
            var line2 = "But to continue, we'll need you to log into a character.";
            var textWrapWidth = cardWidth - (24f * scale);
            var line1Size = ImGui.CalcTextSize(line1, false, textWrapWidth);
            var line2Size = ImGui.CalcTextSize(line2, false, textWrapWidth);
            var innerPadding = 12f * scale;
            var lineGap = 6f * scale;
            var cardHeight = (innerPadding * 2f) + line1Size.Y + lineGap + line2Size.Y;

            var drawList = ImGui.GetWindowDrawList();
            var cardMin = new Vector2(cardStartX, cardStartY);
            var cardMax = new Vector2(cardStartX + cardWidth, cardStartY + cardHeight);
            var rounding = 6f * scale;

            drawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.08f)), rounding);
            drawList.AddRect(cardMin, cardMax, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.25f)), rounding);

            var textX = cardStartX + (12f * scale);
            var textY = cardStartY + innerPadding;

            ImGui.SetCursorScreenPos(new Vector2(textX, textY));
            ImGui.PushTextWrapPos(textX + textWrapWidth);
            ImGui.TextColored(new Vector4(1f, 1f, 1f, 0.85f), line1);
            ImGui.SetCursorScreenPos(new Vector2(textX, textY + line1Size.Y + lineGap));
            ImGui.TextColored(new Vector4(1f, 1f, 1f, 0.7f), line2);
            ImGui.PopTextWrapPos();

            // Dismiss button — centered below card
            var buttonLabel = "Dismiss";
            var buttonWidth = 80f * scale;
            var buttonX = headerStart.X + (headerWidth - buttonWidth) / 2f;
            var buttonY = cardMax.Y + 16f * scale;
            ImGui.SetCursorScreenPos(new Vector2(buttonX, buttonY));
            using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(accent.X, accent.Y, accent.Z, 0.15f)))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(accent.X, accent.Y, accent.Z, 0.3f)))
            using (ImRaii.PushColor(ImGuiCol.ButtonActive, new Vector4(accent.X, accent.Y, accent.Z, 0.45f)))
            using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, rounding))
            {
                if (ImGui.Button(buttonLabel, new Vector2(buttonWidth, 0)))
                {
                    IsOpen = false;
                }
            }
        });
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        base.OnClose();
    }
}
