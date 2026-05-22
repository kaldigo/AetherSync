using Dalamud.Bindings.ImGui;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace LightlessSync.UI;

public partial class UiSharedService : DisposableMediatorSubscriberBase
{
    public const string TooltipSeparator = "--SEP--";
    public static readonly ImGuiWindowFlags PopupWindowFlags = ImGuiWindowFlags.NoResize |
                                               ImGuiWindowFlags.NoScrollbar |
                                           ImGuiWindowFlags.NoScrollWithMouse;

    public readonly FileDialogManager FileDialogManager;
    private const string _notesEnd = "##LIGHTLESS_SYNC_USER_NOTES_END##";
    private const string _notesStart = "##LIGHTLESS_SYNC_USER_NOTES_START##";
    private readonly ApiController _apiController;
    private readonly CacheMonitor _cacheMonitor;
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcManager _ipcManager;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly Dalamud.Localization _localization;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Dictionary<string, object?> _selectedComboItems = new(StringComparer.Ordinal);
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ITextureProvider _textureProvider;
    private readonly TokenProvider _tokenProvider;
    private readonly OAuthProviderUiState _discordOAuth = new();
    private readonly OAuthProviderUiDefinition _discordOAuthDefinition;
    private readonly OAuthProviderUiState _xivAuthOAuth = new();
    private readonly OAuthProviderUiDefinition _xivAuthOAuthDefinition;
    private bool _brioExists = false;
    private bool _cacheDirectoryHasOtherFilesThanCache = false;
    private bool _cacheDirectoryIsValidPath = true;
    private bool _customizePlusExists = false;
    private string _customServerName = "";
    private string _customServerUri = "";
    private OAuthUidRefreshState? _oauthUidRefresh;
    private bool _glamourerExists = false;
    private bool _heelsExists = false;
    private bool _honorificExists = false;
    private bool _isDirectoryWritable = false;
    private bool _isOneDrive = false;
    private bool _isPenumbraDirectory = false;
    private bool _isExternalDrive = false;
    private bool _moodlesExists = false;
    private readonly Dictionary<string, DateTime> _oauthTokenExpiry = [];
    private bool _penumbraExists = false;
    private bool _petNamesExists = false;
    private bool _lifestreamExists = false;
    private int _serverSelectionIndex = -1;
    public UiSharedService(ILogger<UiSharedService> logger, IpcManager ipcManager, ApiController apiController,
        CacheMonitor cacheMonitor, FileDialogManager fileDialogManager,
        LightlessConfigService configService, DalamudUtilService dalamudUtil, IDalamudPluginInterface pluginInterface,
        ITextureProvider textureProvider,
        Dalamud.Localization localization,
        ServerConfigurationManager serverManager, TokenProvider tokenProvider, LightlessMediator mediator,
        PerformanceCollectorService performanceCollector) : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        _apiController = apiController;
        _cacheMonitor = cacheMonitor;
        FileDialogManager = fileDialogManager;
        _configService = configService;
        _dalamudUtil = dalamudUtil;
        _performanceCollector = performanceCollector;
        _pluginInterface = pluginInterface;
        _textureProvider = textureProvider;
        _localization = localization;
        _serverConfigurationManager = serverManager;
        _tokenProvider = tokenProvider;
        _discordOAuthDefinition = new(
            State: _discordOAuth,
            CheckSupportButtonLabel: "Check if Server supports Discord OAuth2",
            CheckingCompatibilityText: "Checking OAuth2 compatibility",
            CompatibleText: "Server is compatible with Discord OAuth2",
            IncompatibleText: "Server is not compatible with Discord OAuth2",
            AuthenticateButtonLabel: "Authenticate with Server",
            BrowserText: "A browser window has been opened, follow it to authenticate. Click the button below if you accidentally closed the window and need to restart the authentication.",
            CompletedText: "Discord OAuth is completed, status: ",
            LinkedAccountLabel: "this linked OAuth2 account",
            CheckConnectionButtonLabel: "Check Discord Connection",
            StaleText: "The OAuth2 token is stale and expired. Please renew the OAuth2 connection.",
            RenewConnectionButtonLabel: "Renew OAuth2 connection",
            CheckEndpointAsync: _serverConfigurationManager.CheckDiscordOAuth,
            GetTokenAsync: _serverConfigurationManager.GetDiscordOAuthToken,
            GetLinkedText: server => $"OAuth2 is enabled, linked to: Discord User {_serverConfigurationManager.GetDiscordUserFromToken(server)}");
        _xivAuthOAuthDefinition = new(
            State: _xivAuthOAuth,
            CheckSupportButtonLabel: "Check if Server supports XIVAuth",
            CheckingCompatibilityText: "Checking XIVAuth compatibility",
            CompatibleText: "Server is compatible with XIVAuth",
            IncompatibleText: "Server is not compatible with XIVAuth",
            AuthenticateButtonLabel: "Authenticate with XIVAuth",
            BrowserText: "A browser window has been opened, follow it to authenticate with XIVAuth. Click the button below if you accidentally closed the window and need to restart the authentication.",
            CompletedText: "XIVAuth OAuth is completed, status: ",
            LinkedAccountLabel: "this linked XIVAuth account",
            CheckConnectionButtonLabel: "Check XIVAuth Connection",
            StaleText: "The OAuth2 token is stale and expired. Please renew the XIVAuth connection.",
            RenewConnectionButtonLabel: "Renew XIVAuth connection",
            CheckEndpointAsync: _serverConfigurationManager.CheckXIVAuthOAuth,
            GetTokenAsync: _serverConfigurationManager.GetXIVAuthOAuthToken,
            GetLinkedText: server => $"XIVAuth is enabled, linked to: {_serverConfigurationManager.GetUserFromOAuthToken(server)}");
        _localization.SetupWithLangCode("en");

        _isDirectoryWritable = IsDirectoryWritable(_configService.Current.CacheFolder);
        _isExternalDrive = IsPathOnExternalDrive(_configService.Current.CacheFolder);

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
            _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate", () =>
            {
                _penumbraExists = _ipcManager.Penumbra.APIAvailable;
                _glamourerExists = _ipcManager.Glamourer.APIAvailable;
                _customizePlusExists = _ipcManager.CustomizePlus.APIAvailable;
                _heelsExists = _ipcManager.Heels.APIAvailable;
                _honorificExists = _ipcManager.Honorific.APIAvailable;
                _moodlesExists = _ipcManager.Moodles.APIAvailable;
                _petNamesExists = _ipcManager.PetNames.APIAvailable;
                _brioExists = _ipcManager.Brio.APIAvailable;
                _lifestreamExists = _ipcManager.Lifestream.APIAvailable;
            }));

        UidFont = _pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk => tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansCjkMedium, new()
            {
                SizePx = 35
            }));
        });

        MediumFont = _pluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk => tk.AddDalamudAssetFont(Dalamud.DalamudAsset.NotoSansCjkMedium, new()
            {
                SizePx = 22,
            }));
        });

        GameFont = _pluginInterface.UiBuilder.FontAtlas.NewGameFontHandle(new(GameFontFamilyAndSize.Axis12));
        IconFont = _pluginInterface.UiBuilder.IconFontFixedWidthHandle;
    }

    public static string DoubleNewLine => Environment.NewLine + Environment.NewLine;
    public ApiController ApiController => _apiController;

    public bool EditTrackerPosition { get; set; }

    public IFontHandle GameFont { get; init; }
    public bool HasValidPenumbraModPath => !(_ipcManager.Penumbra.ModDirectory ?? string.Empty).IsNullOrEmpty() && Directory.Exists(_ipcManager.Penumbra.ModDirectory);

    public IFontHandle IconFont { get; init; }
    public bool IsInGpose => _dalamudUtil.IsInGpose;

    public Dictionary<uint, string> JobData => _dalamudUtil.JobData.Value;
    public string PlayerName => _dalamudUtil.GetPlayerName();

    public IFontHandle UidFont { get; init; }
    public IFontHandle MediumFont { get; init; }

    public Dictionary<ushort, string> WorldData => _dalamudUtil.WorldData.Value;
    public Dictionary<uint, string> DataCenterData => _dalamudUtil.DataCenterData.Value;
    public Dictionary<ushort, uint> WorldDataCenters => _dalamudUtil.WorldDataCenters.Value;
    public uint WorldId => _dalamudUtil.GetHomeWorldId();


    private static void RenderTooltipText(
        string text,
        float wrapEms,
        bool useColoredSeparator,
        Vector4? separatorColor = null)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (wrapEms > 0)
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * wrapEms);

        var sections = SplitTooltipSections(text);
        for (var i = 0; i < sections.Length; i++)
        {
            var section = sections[i];
            if (string.IsNullOrEmpty(section))
            {
                continue;
            }

            ImGui.TextUnformatted(section);

            if (i < sections.Length - 1)
            {
                if (useColoredSeparator)
                    ColoredSeparator(separatorColor ?? UIColors.Get("LightlessPurple"), 2f);
                else
                    ImGui.Separator();
            }
        }

        if (wrapEms > 0)
            ImGui.PopTextWrapPos();
    }

    private static string[] SplitTooltipSections(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        if (!string.IsNullOrEmpty(TooltipSeparator) &&
            text.Contains(TooltipSeparator, StringComparison.Ordinal))
        {
            return text.Split([TooltipSeparator], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return [text.Trim()];
    }

    private static void DrawLightlessTooltipCore(
        Action body,
        Vector4? accentOverride = null,
        Vector2? windowPaddingOverride = null,
        Vector2? itemSpacingOverride = null)
    {
        float scale = ImGuiHelpers.GlobalScale;
        var accent = accentOverride ?? UIColors.Get("LightlessPurple");
        var windowPadding = windowPaddingOverride ?? new Vector2(12f, 10f);
        var itemSpacing = itemSpacingOverride ?? new Vector2(8f, 6f);

        using var _rounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 10f * scale);
        using var _padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, windowPadding * scale);
        using var _spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, itemSpacing * scale);
        using var _border = ImRaii.PushStyle(ImGuiStyleVar.WindowBorderSize, 1f * scale);
        using var _borderCol = ImRaii.PushColor(ImGuiCol.Border, new Vector4(accent.X, accent.Y, accent.Z, 0.55f));

        using var tooltip = ImRaii.Tooltip();

        var dl = ImGui.GetWindowDrawList();
        var pos = ImGui.GetWindowPos();
        var sz = ImGui.GetWindowSize();
        dl.AddRectFilled(pos, new Vector2(pos.X + sz.X, pos.Y + 2f * scale), ImGui.GetColorU32(accent));

        body();
    }

    public static void DrawLightlessTooltip(Action Body)
        => DrawLightlessTooltipCore(Body);

    public static void DrawLightlessTooltip(
        Action body,
        Vector4 accent,
        Vector2? windowPaddingOverride = null,
        Vector2? itemSpacingOverride = null)
        => DrawLightlessTooltipCore(body, accent, windowPaddingOverride, itemSpacingOverride);

    public static void AttachToolTip(string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;

        DrawLightlessTooltipCore(() =>
        {
            RenderTooltipText(
                text: text,
                wrapEms: 35f,
                useColoredSeparator: true,
                separatorColor: UIColors.Get("LightlessPurple"));
        });
    }

    public void AttachLightlessTextTooltip(
        string stableId,
        bool hoveredThisFrame,
        string text,
        float delaySeconds = 0.15f,
        float wrapEms = 42f,
        bool useColoredSeparator = true)
    {
        uint id = ImGui.GetID(stableId);

        if (!TooltipReady(id, hoveredThisFrame, delaySeconds))
            return;

        DrawLightlessTooltip(() =>
        {
            RenderTooltipText(
                text: text,
                wrapEms: wrapEms,
                useColoredSeparator: useColoredSeparator,
                separatorColor: UIColors.Get("LightlessPurple"));
        });
    }

    public static string ByteToString(long bytes, bool addSuffix = true)
    {
        string[] suffix = { "B", "KB", "MB", "GB", "TB", "PB", "EB", "ZB", "YB"};
        int i = 0;
        double dblSByte = bytes;

        while (dblSByte >= 1024 && i < suffix.Length - 1)
        {
            dblSByte /= 1024.0;
            i++;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public readonly struct TabOption<T>
    {
        public string Label { get; }
        public T Value { get; }
        public bool Enabled { get; }

        public TabOption(string label, T value, bool enabled = true)
        {
            Label = label;
            Value = value;
            Enabled = enabled;
        }
    }

    private uint _ltTooltipHoverId;
    private float _ltTooltipHoverTime;

    private bool TooltipReady(uint id, bool hoveredThisFrame, float delaySeconds)
    {
        if (!hoveredThisFrame)
        {
            if (_ltTooltipHoverId == id)
            {
                _ltTooltipHoverId = 0;
                _ltTooltipHoverTime = 0f;
            }
            return false;
        }

        if (_ltTooltipHoverId != id)
        {
            _ltTooltipHoverId = id;
            _ltTooltipHoverTime = 0f;
        }

        _ltTooltipHoverTime += ImGui.GetIO().DeltaTime;
        return _ltTooltipHoverTime >= delaySeconds;
    }

    public bool LightlessTooltipReady(string stableId, bool hoveredThisFrame, float delaySeconds = 0.15f)
    {
        uint id = ImGui.GetID(stableId);
        return TooltipReady(id, hoveredThisFrame, delaySeconds);
    }

    public void AttachLightlessToolTip(
        string text,
        string stableId,
        float delaySeconds = 0.0f,
        ImGuiHoveredFlags hoverFlags = ImGuiHoveredFlags.None,
        float alpha = 0.85f,
        float wrapEms = 34f)
    {
        bool hovered = ImGui.IsItemHovered(hoverFlags);
        uint id = ImGui.GetID(stableId);

        if (!TooltipReady(id, hovered, delaySeconds))
            return;

        DrawLightlessTooltip(() =>
        {
            if (wrapEms > 0)
                ImGui.PushTextWrapPos(ImGui.GetFontSize() * wrapEms);

            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, alpha))
                ImGui.TextUnformatted(text);

            if (wrapEms > 0)
                ImGui.PopTextWrapPos();
        });
    }

    public static bool Tab<T>(string id, IReadOnlyList<TabOption<T>> options, ref T selectedValue) where T : struct
    {
        if (options.Count == 0)
            return false;

        var pushIdValue = string.IsNullOrEmpty(id)
            ? $"UiSharedTab_{RuntimeHelpers.GetHashCode(options):X}"
            : id;
        using var tabId = ImRaii.PushId(pushIdValue);

        var selectedIndex = -1;
        for (var i = 0; i < options.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(options[i].Value, selectedValue))
                continue;

            selectedIndex = i;
            break;
        }

        if (selectedIndex == -1 || !options[selectedIndex].Enabled)
            selectedIndex = GetFirstEnabledTabIndex(options);

        if (selectedIndex == -1)
            return false;

        var changed = DrawTabsInternal(options, ref selectedIndex);
        selectedValue = options[Math.Clamp(selectedIndex, 0, options.Count - 1)].Value;
        return changed;
    }

    private static int GetFirstEnabledTabIndex<T>(IReadOnlyList<TabOption<T>> options)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].Enabled)
                return i;
        }

        return -1;
    }

    private static bool DrawTabsInternal<T>(IReadOnlyList<TabOption<T>> options, ref int selectedIndex)
    {
        selectedIndex = Math.Clamp(selectedIndex, 0, Math.Max(0, options.Count - 1));

        var style = ImGui.GetStyle();
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var spacingX = style.ItemSpacing.X;
        var buttonWidth = options.Count > 0 ? Math.Max(1f, (availableWidth - spacingX * (options.Count - 1)) / options.Count) : availableWidth;
        var buttonHeight = Math.Max(ImGui.GetFrameHeight() + style.FramePadding.Y, 28f * ImGuiHelpers.GlobalScale);
        var changed = false;

        for (var i = 0; i < options.Count; i++)
        {
            if (i > 0)
                ImGui.SameLine();

            var tab = options[i];
            var isSelected = i == selectedIndex;

            using (ImRaii.Disabled(!tab.Enabled))
            {
                using var tabIndexId = ImRaii.PushId(i);
                using var selectedButton = isSelected ? ImRaii.PushColor(ImGuiCol.Button, style.Colors[(int)ImGuiCol.TabActive]) : null;
                using var selectedHover = isSelected ? ImRaii.PushColor(ImGuiCol.ButtonHovered, style.Colors[(int)ImGuiCol.TabHovered]) : null;
                using var selectedActive = isSelected ? ImRaii.PushColor(ImGuiCol.ButtonActive, style.Colors[(int)ImGuiCol.TabActive]) : null;

                if (ImGui.Button(tab.Label, new Vector2(buttonWidth, buttonHeight)))
                {
                    selectedIndex = i;
                    changed = true;
                }
            }
        }

        return changed;
    }

    public static void CenterNextWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
    }

    public static uint Color(byte r, byte g, byte b, byte a)
    { uint ret = a; ret <<= 8; ret += b; ret <<= 8; ret += g; ret <<= 8; ret += r; return ret; }

    public static uint Color(Vector4 color)
    {
        uint ret = (byte)(color.W * 255);
        ret <<= 8;
        ret += (byte)(color.Z * 255);
        ret <<= 8;
        ret += (byte)(color.Y * 255);
        ret <<= 8;
        ret += (byte)(color.X * 255);
        return ret;
    }

    public static void ColorText(string text, Vector4 color)
    {
        using var raiicolor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }

    public static void ColorTextWrapped(string text, Vector4 color, float wrapPos = 0)
    {
        using var raiicolor = ImRaii.PushColor(ImGuiCol.Text, color);
        TextWrapped(text, wrapPos);
    }

    public static bool CtrlPressed() => (GetKeyState(0xA2) & 0x8000) != 0 || (GetKeyState(0xA3) & 0x8000) != 0;

    public static void DrawGrouped(Action imguiDrawAction, float rounding = 5f, float? expectedWidth = null)
    {
        var cursorPos = ImGui.GetCursorPos();
        using (ImRaii.Group())
        {
            if (expectedWidth != null)
            {
                ImGui.Dummy(new(expectedWidth.Value, 0));
                ImGui.SetCursorPos(cursorPos);
            }

            imguiDrawAction.Invoke();
        }

        ImGui.GetWindowDrawList().AddRect(
            ImGui.GetItemRectMin() - ImGui.GetStyle().ItemInnerSpacing,
            ImGui.GetItemRectMax() + ImGui.GetStyle().ItemInnerSpacing,
            Color(ImGuiColors.DalamudGrey2), rounding);
    }

    public static void DrawGroupedCenteredColorText(string text, Vector4 color, float? maxWidth = null)
    {
        var availWidth = ImGui.GetContentRegionAvail().X;
        var textWidth = ImGui.CalcTextSize(text, wrapWidth: availWidth).X;
        if (maxWidth != null && textWidth > maxWidth * ImGuiHelpers.GlobalScale) textWidth = maxWidth.Value * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth / 2f) - (textWidth / 2f));
        DrawGrouped(() =>
        {
            ColorTextWrapped(text, color, ImGui.GetCursorPosX() + textWidth);
        }, expectedWidth: maxWidth == null ? null : maxWidth * ImGuiHelpers.GlobalScale);
    }

    public static void DrawOutlinedFont(string text, Vector4 fontColor, Vector4 outlineColor, int thickness)
    {
        var original = ImGui.GetCursorPos();

        using (ImRaii.PushColor(ImGuiCol.Text, outlineColor))
        {
            ImGui.SetCursorPos(original with { Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y + thickness });
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y - thickness });
            ImGui.TextUnformatted(text);
        }

        using (ImRaii.PushColor(ImGuiCol.Text, fontColor))
        {
            ImGui.SetCursorPos(original);
            ImGui.TextUnformatted(text);
            ImGui.SetCursorPos(original);
            ImGui.TextUnformatted(text);
        }
    }

    public static void DrawOutlinedFont(ImDrawListPtr drawList, string text, Vector2 textPos, uint fontColor, uint outlineColor, int thickness)
    {
        drawList.AddText(textPos with { Y = textPos.Y - thickness },
            outlineColor, text);
        drawList.AddText(textPos with { X = textPos.X - thickness },
            outlineColor, text);
        drawList.AddText(textPos with { Y = textPos.Y + thickness },
            outlineColor, text);
        drawList.AddText(textPos with { X = textPos.X + thickness },
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y - thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y + thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y + thickness),
            outlineColor, text);
        drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y - thickness),
            outlineColor, text);

        drawList.AddText(textPos, fontColor, text);
        drawList.AddText(textPos, fontColor, text);
    }

    public static void DrawTree(string leafName, Action drawOnOpened, ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None)
    {
        using var tree = ImRaii.TreeNode(leafName, flags);
        if (tree)
        {
            drawOnOpened();
        }
    }

    public static Vector4 GetBoolColor(bool input) => input ? UIColors.Get("LightlessBlue") : UIColors.Get("DimRed");

    public static string GetNotes(List<Pair> pairs)
    {
        StringBuilder sb = new();
        sb.AppendLine(_notesStart);
        foreach (var entry in pairs)
        {
            var note = entry.GetNote();
            if (note.IsNullOrEmpty()) continue;

            sb.Append(entry.UserData.UID).Append(":\"").Append(entry.GetNote()).AppendLine("\"");
        }
        sb.AppendLine(_notesEnd);

        return sb.ToString();
    }

    public static float GetWindowContentRegionWidth()
    {
        return ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
    }

    public static bool IsDirectoryWritable(string dirPath, bool throwIfFails = false)
    {
        try
        {
            using FileStream fs = File.Create(
                       Path.Combine(
                           dirPath,
                           Path.GetRandomFileName()
                       ),
                       1,
                       FileOptions.DeleteOnClose);
            return true;
        }
        catch
        {
            if (throwIfFails)
                throw;

            return false;
        }
    }

    private bool IsPathOnExternalDrive(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            if (_dalamudUtil.IsWine)
            {
                var resolved = LinuxProcessHelper.ResolvePaths(path).linuxPath;
                if (!string.IsNullOrEmpty(resolved))
                {
                    if (resolved.StartsWith("/media/", StringComparison.OrdinalIgnoreCase) ||
                        resolved.StartsWith("/run/media/", StringComparison.OrdinalIgnoreCase) ||
                        resolved.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;

            var driveInfo = new DriveInfo(root);

            if (driveInfo.DriveType == DriveType.Removable || driveInfo.DriveType == DriveType.Network)
            {
                return true;
            }

            if (OperatingSystem.IsWindows() && !_dalamudUtil.IsWine && driveInfo.DriveType == DriveType.Fixed)
            {
                return IsFixedDriveUsbWindows(root);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to check if path {path} is on an external drive", path);
        }
        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        ref StoragePropertyQuery lpInBuffer, int nInBufferSize,
        IntPtr lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public byte AdditionalParameters;
    }

    private const uint _ioctlStorageQueryProperty = 0x002D1400;
    private const uint _fileShareReadWrite = 0x00000003;
    private const uint _openExisting = 3;

    private const int _busTypeUsb = 7;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private bool IsFixedDriveUsbWindows(string driveLetter)
    {
        try
        {
            string devicePath = @"\\.\" + driveLetter.TrimEnd('\\');
            using var handle = CreateFileW(devicePath, 0, _fileShareReadWrite,
                IntPtr.Zero, _openExisting, 0, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                Logger.LogWarning("Failed to open device handle for drive {drive}, error: {err}",
                    driveLetter, Marshal.GetLastWin32Error());
                return false;
            }

            var query = new StoragePropertyQuery
            {
                PropertyId = 0,
                QueryType = 0,
            };

            int bufferSize = 1024;
            IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                if (DeviceIoControl(handle, _ioctlStorageQueryProperty,
                    ref query, Marshal.SizeOf<StoragePropertyQuery>(),
                    buffer, bufferSize, out _, IntPtr.Zero))
                {
                    int busType = Marshal.ReadInt32(buffer, 28);
                    return busType is _busTypeUsb;
                }
                else
                {
                    Logger.LogWarning("DeviceIoControl failed for drive {drive}, error: {err}",
                        driveLetter, Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to check bus type for drive {drive}", driveLetter);
        }
        return false;
    }

    public static void ScaledNextItemWidth(float width)
    {
        ImGui.SetNextItemWidth(width * ImGuiHelpers.GlobalScale);
    }

    public static void ScaledSameLine(float offset)
    {
        ImGui.SameLine(offset * ImGuiHelpers.GlobalScale);
    }

    public static void SetScaledWindowSize(float width, bool centerWindow = true)
    {
        var newLineHeight = ImGui.GetCursorPosY();
        ImGui.NewLine();
        newLineHeight = ImGui.GetCursorPosY() - newLineHeight;
        var y = ImGui.GetCursorPos().Y + ImGui.GetWindowContentRegionMin().Y - newLineHeight * 2 - ImGui.GetStyle().ItemSpacing.Y;

        SetScaledWindowSize(width, y, centerWindow, scaledHeight: true);
    }

    public static void SetScaledWindowSize(float width, float height, bool centerWindow = true, bool scaledHeight = false)
    {
        ImGui.SameLine();
        var x = width * ImGuiHelpers.GlobalScale;
        var y = scaledHeight ? height : height * ImGuiHelpers.GlobalScale;

        if (centerWindow)
        {
            CenterWindow(x, y);
        }

        ImGui.SetWindowSize(new Vector2(x, y));
    }

    public static bool ShiftPressed() => (GetKeyState(0xA1) & 0x8000) != 0 || (GetKeyState(0xA0) & 0x8000) != 0;

    public static void TextWrapped(string text, float wrapPos = 0, Vector4? color = null)
    {
        ImGui.PushTextWrapPos(wrapPos);
        if (color.HasValue)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, color.Value);
        }

        ImGui.TextUnformatted(text);

        if (color.HasValue)
        {
            ImGui.PopStyleColor();
        }

        ImGui.PopTextWrapPos();
    }

    public static Vector4 UploadColor((long, long) data) => data.Item1 == 0 ? ImGuiColors.DalamudGrey :
        data.Item1 == data.Item2 ? UIColors.Get("LightlessBlue") : UIColors.Get("LightlessYellow");

    public bool ApplyNotesFromClipboard(string notes, bool overwrite)
    {
        var splitNotes = notes.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ToList();
        var splitNotesStart = splitNotes.FirstOrDefault();
        var splitNotesEnd = splitNotes.LastOrDefault();
        if (!string.Equals(splitNotesStart, _notesStart, StringComparison.Ordinal) || !string.Equals(splitNotesEnd, _notesEnd, StringComparison.Ordinal))
        {
            return false;
        }

        splitNotes.RemoveAll(n => string.Equals(n, _notesStart, StringComparison.Ordinal) || string.Equals(n, _notesEnd, StringComparison.Ordinal));

        foreach (var note in splitNotes)
        {
            try
            {
                var splittedEntry = note.Split(":", 2, StringSplitOptions.RemoveEmptyEntries);
                var uid = splittedEntry[0];
                var comment = splittedEntry[1].Trim('"');
                if (_serverConfigurationManager.GetNoteForUid(uid) != null && !overwrite) continue;
                _serverConfigurationManager.SetNoteForUid(uid, comment);
            }
            catch
            {
                Logger.LogWarning("Could not parse {note}", note);
            }
        }

        _serverConfigurationManager.SaveNotes();

        return true;
    }

    public void BigText(string text, Vector4? color = null)
    {
        FontText(text, UidFont, color);
    }

    public void UnderlinedBigText(
        string text,
        Vector4? textColor = null,
        Vector4? underlineColor = null,
        float underlineThickness = 2f)
    {
        var resolvedTextColor = textColor ?? ImGuiColors.DalamudWhite;
        var resolvedLineColor = underlineColor ?? resolvedTextColor;

        if (SettingsPageChromeScope.IsEnabled)
        {
            SettingsPageChromeScope.RegisterAccent(resolvedTextColor);
            PageLineDivider.Draw(
                text,
                resolvedTextColor,
                resolvedLineColor with { W = MathF.Max(0.32f, resolvedLineColor.W * 0.78f) },
                PageLineDividerAlignment.Start,
                new PageLineDividerStyle
                {
                    TopPadding = 2f,
                    BottomPadding = 4f,
                    TextGap = 10f,
                    LeadingLineWidth = 54f,
                    LineThickness = underlineThickness,
                });
            return;
        }

        using var bigTextFont = UidFont.Push();

        var drawList = ImGui.GetWindowDrawList();
        var textSize = ImGui.CalcTextSize(text);
        var pos = ImGui.GetCursorScreenPos();
        var text_color = resolvedTextColor;
        var line_color = resolvedLineColor;

        ImGui.PushStyleColor(ImGuiCol.Text, text_color);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();

        var lineY = pos.Y + textSize.Y + 2f;
        drawList.AddLine(
            new Vector2(pos.X, lineY),
            new Vector2(pos.X + textSize.X, lineY),
            ImGui.GetColorU32(line_color),
            underlineThickness * ImGuiHelpers.GlobalScale
        );
    }

    public static void AddContextMenuItem(IMenuOpenedArgs args, SeString name, char prefixChar, ushort colorMenuItem, Func<Task> onClick)
    {
        args.AddMenuItem(new MenuItem
        {
            Name = name,
            PrefixChar = prefixChar,
            UseDefaultPrefix = false,
            PrefixColor = colorMenuItem,
            OnClicked = _ =>
            {
                onClick();
            },
        });
    }

    public static void ColoredSeparator(Vector4? color = null, float thickness = 1f, float indent = 0f)
    {
        var drawList = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var max = new Vector2(min.X + ImGui.GetContentRegionAvail().X, min.Y);

        min.X += indent;
        max.X -= indent;

        drawList.AddLine(
            min,
            new Vector2(max.X, min.Y),
            ImGui.GetColorU32(color ?? ImGuiColors.DalamudGrey),
            thickness * ImGuiHelpers.GlobalScale
        );

        ImGui.Dummy(new Vector2(0, thickness * ImGuiHelpers.GlobalScale));
    }

    public void RoundedSeparator(Vector4? color = null, float thickness = 2f, float indent = 0f, float rounding = 4f)
    {
        float scale = ImGuiHelpers.GlobalScale;

        var drawList = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var contentWidth = ImGui.GetContentRegionAvail().X;

        min.X += indent * scale;
        var max = new Vector2(min.X + (contentWidth - indent * 2f) * scale, min.Y + thickness * scale);

        var col = ImGui.GetColorU32(color ?? ImGuiColors.DalamudGrey);


        drawList.AddRectFilled(min, max, col, rounding);

        ImGui.Dummy(new Vector2(0, thickness * scale));
    }

    public static bool CheckboxWithBorder(string label, ref bool value, Vector4? borderColor = null, float borderThickness = 1.0f, float rounding = 3.0f)
    {
        var pos = ImGui.GetCursorScreenPos();

        bool changed = ImGui.Checkbox(label, ref value);

        var boxSize = ImGui.GetFrameHeight();
        var min = pos;
        var max = new Vector2(pos.X + boxSize, pos.Y + boxSize);

        var col = ImGui.GetColorU32(borderColor ?? ImGuiColors.DalamudGrey);
        ImGui.GetWindowDrawList().AddRect(min, max, col, rounding, ImDrawFlags.None, borderThickness);

        return changed;
    }

    public static bool ToggleSwitch(string label, ref bool value, Vector4? accentColor = null)
    {
        var accent = accentColor ?? UIColors.Get("LightlessPurple");
        return SegmentedToggle.Draw(label, ref value, accent);
    }

    public static bool SliderInt(string label, ref int value, int min, int max, string format = "%d", ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        if (!SettingsSliderScope.IsEnabled)
        {
            return ImGui.SliderInt(label, ref value, min, max, format, flags);
        }

        using var styledSlider = BeginStyledSlider();
        return ImGui.SliderInt(label, ref value, min, max, format, flags);
    }

    public static bool SliderFloat(string label, ref float value, float min, float max, string format = "%.3f", ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        if (!SettingsSliderScope.IsEnabled)
        {
            return ImGui.SliderFloat(label, ref value, min, max, format, flags);
        }

        using var styledSlider = BeginStyledSlider();
        return ImGui.SliderFloat(label, ref value, min, max, format, flags);
    }

    public static ComboScope BeginCombo(string label, string previewValue, ImGuiComboFlags flags = ImGuiComboFlags.None)
    {
        var style = BeginStyledCombo();
        var isOpen = ImGui.BeginCombo(label, previewValue, flags);
        return new ComboScope(style, isOpen);
    }

    public static bool Combo(string label, ref int currentItem, string[] items, int itemsCount, int popupMaxHeightInItems = -1)
    {
        if (itemsCount <= 0 || items.Length == 0)
        {
            return false;
        }

        var clampedCount = Math.Min(itemsCount, items.Length);
        currentItem = Math.Clamp(currentItem, 0, clampedCount - 1);

        if (popupMaxHeightInItems > 0)
        {
            var rowHeight = ImGui.GetTextLineHeightWithSpacing();
            var popupHeight = (rowHeight * popupMaxHeightInItems) + (ImGui.GetStyle().WindowPadding.Y * 2f);
            ImGui.SetNextWindowSizeConstraints(new Vector2(0f, 0f), new Vector2(float.MaxValue, popupHeight));
        }

        var changed = false;
        using var combo = BeginCombo(label, items[currentItem]);
        if (!combo)
        {
            return false;
        }

        for (var i = 0; i < clampedCount; i++)
        {
            var isSelected = i == currentItem;
            if (ImGui.Selectable(items[i], isSelected))
            {
                currentItem = i;
                changed = true;
            }

            if (isSelected)
            {
                ImGui.SetItemDefaultFocus();
            }
        }

        return changed;
    }

    private static IDisposable BeginStyledSlider()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = SettingsPageChromeScope.ResolveAccent(UIColors.Get("LightlessPurpleActive"));
        var accentActive = UIColors.Get("LightlessPurpleActive");
        var frameBase = Vector4.Lerp(new Vector4(0.09f, 0.09f, 0.12f, 0.98f), UIColors.Get("HeaderGradientTop"), 0.35f);
        var frameHovered = Vector4.Lerp(frameBase, accent, 0.10f);
        frameHovered.W = frameBase.W;
        var frameActive = Vector4.Lerp(frameBase, accentActive, 0.16f);
        frameActive.W = frameBase.W;
        var border = accent with { W = 0.34f };

        return new SliderStyleScope(
            ImRaii.PushColor(ImGuiCol.FrameBg, frameBase),
            ImRaii.PushColor(ImGuiCol.FrameBgHovered, frameHovered),
            ImRaii.PushColor(ImGuiCol.FrameBgActive, frameActive),
            ImRaii.PushColor(ImGuiCol.SliderGrab, UIColors.Get("LightlessPurpleDefault") with { W = 0.96f }),
            ImRaii.PushColor(ImGuiCol.SliderGrabActive, accentActive with { W = 1.0f }),
            ImRaii.PushColor(ImGuiCol.Border, border),
            ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f * scale),
            ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(8f * scale, 5f * scale)),
            ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, MathF.Max(ImGui.GetStyle().FrameRounding, 6f * scale)),
            ImRaii.PushStyle(ImGuiStyleVar.GrabRounding, 999f),
            ImRaii.PushStyle(ImGuiStyleVar.GrabMinSize, 18f * scale));
    }

    private static IDisposable BeginStyledCombo()
    {
        if (!SettingsComboScope.IsEnabled)
        {
            return NoopScope.Instance;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var accent = SettingsPageChromeScope.ResolveAccent(UIColors.Get("LightlessPurpleActive"));
        var accentStrong = UIColors.Get("LightlessPurpleActive");
        var accentSoft = accent with { W = 0.18f };
        var frameBase = Vector4.Lerp(new Vector4(0.08f, 0.08f, 0.10f, 0.99f), UIColors.Get("HeaderGradientTop"), 0.30f);
        var frameHovered = Vector4.Lerp(frameBase, accent, 0.12f);
        frameHovered.W = frameBase.W;
        var frameActive = Vector4.Lerp(frameBase, accentStrong, 0.18f);
        frameActive.W = frameBase.W;
        var arrowBase = Vector4.Lerp(frameBase, accent, 0.62f);
        arrowBase.W = 0.96f;
        var arrowHovered = Vector4.Lerp(arrowBase, accentStrong, 0.28f);
        var arrowActive = Vector4.Lerp(arrowBase, accentStrong, 0.42f);
        var popupBg = Vector4.Lerp(new Vector4(0.05f, 0.05f, 0.07f, 0.995f), UIColors.Get("HeaderGradientTop"), 0.22f);
        var header = Vector4.Lerp(frameBase, accent, 0.16f);
        header.W = 0.92f;
        var headerHovered = Vector4.Lerp(frameBase, accentStrong, 0.24f);
        headerHovered.W = 0.96f;
        var headerActive = Vector4.Lerp(frameBase, accentStrong, 0.31f);
        headerActive.W = 0.98f;
        var border = accent with { W = 0.42f };
        var separator = accent with { W = 0.22f };

        return new ComboStyleScope(
            ImRaii.PushColor(ImGuiCol.FrameBg, frameBase),
            ImRaii.PushColor(ImGuiCol.FrameBgHovered, frameHovered),
            ImRaii.PushColor(ImGuiCol.FrameBgActive, frameActive),
            ImRaii.PushColor(ImGuiCol.Button, arrowBase),
            ImRaii.PushColor(ImGuiCol.ButtonHovered, arrowHovered),
            ImRaii.PushColor(ImGuiCol.ButtonActive, arrowActive),
            ImRaii.PushColor(ImGuiCol.PopupBg, popupBg),
            ImRaii.PushColor(ImGuiCol.Border, border),
            ImRaii.PushColor(ImGuiCol.Header, header),
            ImRaii.PushColor(ImGuiCol.HeaderHovered, headerHovered),
            ImRaii.PushColor(ImGuiCol.HeaderActive, headerActive),
            ImRaii.PushColor(ImGuiCol.Separator, separator),
            ImRaii.PushColor(ImGuiCol.TextSelectedBg, accentSoft),
            ImRaii.PushColor(ImGuiCol.ScrollbarBg, popupBg with { W = 0.72f }),
            ImRaii.PushColor(ImGuiCol.ScrollbarGrab, accent with { W = 0.48f }),
            ImRaii.PushColor(ImGuiCol.ScrollbarGrabHovered, accentStrong with { W = 0.62f }),
            ImRaii.PushColor(ImGuiCol.ScrollbarGrabActive, accentStrong with { W = 0.78f }),
            ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f * scale),
            ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(9f * scale, 5f * scale)),
            ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, MathF.Max(ImGui.GetStyle().FrameRounding, 6f * scale)),
            ImRaii.PushStyle(ImGuiStyleVar.PopupRounding, 6f * scale),
            ImRaii.PushStyle(ImGuiStyleVar.PopupBorderSize, 1f * scale),
            ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(6f * scale, 6f * scale)),
            ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(6f * scale, 4f * scale)));
    }

    private readonly struct SliderStyleScope : IDisposable
    {
        private readonly IDisposable _frameBg;
        private readonly IDisposable _frameBgHovered;
        private readonly IDisposable _frameBgActive;
        private readonly IDisposable _sliderGrab;
        private readonly IDisposable _sliderGrabActive;
        private readonly IDisposable _borderColor;
        private readonly IDisposable _frameBorder;
        private readonly IDisposable _framePadding;
        private readonly IDisposable _frameRounding;
        private readonly IDisposable _grabRounding;
        private readonly IDisposable _grabMinSize;

        public SliderStyleScope(
            IDisposable frameBg,
            IDisposable frameBgHovered,
            IDisposable frameBgActive,
            IDisposable sliderGrab,
            IDisposable sliderGrabActive,
            IDisposable borderColor,
            IDisposable frameBorder,
            IDisposable framePadding,
            IDisposable frameRounding,
            IDisposable grabRounding,
            IDisposable grabMinSize)
        {
            _frameBg = frameBg;
            _frameBgHovered = frameBgHovered;
            _frameBgActive = frameBgActive;
            _sliderGrab = sliderGrab;
            _sliderGrabActive = sliderGrabActive;
            _borderColor = borderColor;
            _frameBorder = frameBorder;
            _framePadding = framePadding;
            _frameRounding = frameRounding;
            _grabRounding = grabRounding;
            _grabMinSize = grabMinSize;
        }

        public void Dispose()
        {
            _grabMinSize.Dispose();
            _grabRounding.Dispose();
            _frameRounding.Dispose();
            _framePadding.Dispose();
            _frameBorder.Dispose();
            _borderColor.Dispose();
            _sliderGrabActive.Dispose();
            _sliderGrab.Dispose();
            _frameBgActive.Dispose();
            _frameBgHovered.Dispose();
            _frameBg.Dispose();
        }
    }

    public readonly struct ComboScope : IDisposable
    {
        private readonly IDisposable _style;

        public bool IsOpen { get; }

        public ComboScope(IDisposable style, bool isOpen)
        {
            _style = style;
            IsOpen = isOpen;
        }

        public static implicit operator bool(ComboScope scope)
            => scope.IsOpen;

        public void Dispose()
        {
            if (IsOpen)
            {
                ImGui.EndCombo();
            }

            _style.Dispose();
        }
    }

    private readonly struct ComboStyleScope : IDisposable
    {
        private readonly IDisposable _frameBg;
        private readonly IDisposable _frameBgHovered;
        private readonly IDisposable _frameBgActive;
        private readonly IDisposable _button;
        private readonly IDisposable _buttonHovered;
        private readonly IDisposable _buttonActive;
        private readonly IDisposable _popupBg;
        private readonly IDisposable _border;
        private readonly IDisposable _header;
        private readonly IDisposable _headerHovered;
        private readonly IDisposable _headerActive;
        private readonly IDisposable _separator;
        private readonly IDisposable _textSelectedBg;
        private readonly IDisposable _scrollbarBg;
        private readonly IDisposable _scrollbarGrab;
        private readonly IDisposable _scrollbarGrabHovered;
        private readonly IDisposable _scrollbarGrabActive;
        private readonly IDisposable _frameBorder;
        private readonly IDisposable _framePadding;
        private readonly IDisposable _frameRounding;
        private readonly IDisposable _popupRounding;
        private readonly IDisposable _popupBorderSize;
        private readonly IDisposable _windowPadding;
        private readonly IDisposable _itemSpacing;

        public ComboStyleScope(
            IDisposable frameBg,
            IDisposable frameBgHovered,
            IDisposable frameBgActive,
            IDisposable button,
            IDisposable buttonHovered,
            IDisposable buttonActive,
            IDisposable popupBg,
            IDisposable border,
            IDisposable header,
            IDisposable headerHovered,
            IDisposable headerActive,
            IDisposable separator,
            IDisposable textSelectedBg,
            IDisposable scrollbarBg,
            IDisposable scrollbarGrab,
            IDisposable scrollbarGrabHovered,
            IDisposable scrollbarGrabActive,
            IDisposable frameBorder,
            IDisposable framePadding,
            IDisposable frameRounding,
            IDisposable popupRounding,
            IDisposable popupBorderSize,
            IDisposable windowPadding,
            IDisposable itemSpacing)
        {
            _frameBg = frameBg;
            _frameBgHovered = frameBgHovered;
            _frameBgActive = frameBgActive;
            _button = button;
            _buttonHovered = buttonHovered;
            _buttonActive = buttonActive;
            _popupBg = popupBg;
            _border = border;
            _header = header;
            _headerHovered = headerHovered;
            _headerActive = headerActive;
            _separator = separator;
            _textSelectedBg = textSelectedBg;
            _scrollbarBg = scrollbarBg;
            _scrollbarGrab = scrollbarGrab;
            _scrollbarGrabHovered = scrollbarGrabHovered;
            _scrollbarGrabActive = scrollbarGrabActive;
            _frameBorder = frameBorder;
            _framePadding = framePadding;
            _frameRounding = frameRounding;
            _popupRounding = popupRounding;
            _popupBorderSize = popupBorderSize;
            _windowPadding = windowPadding;
            _itemSpacing = itemSpacing;
        }

        public void Dispose()
        {
            _itemSpacing.Dispose();
            _windowPadding.Dispose();
            _popupBorderSize.Dispose();
            _popupRounding.Dispose();
            _frameRounding.Dispose();
            _framePadding.Dispose();
            _frameBorder.Dispose();
            _scrollbarGrabActive.Dispose();
            _scrollbarGrabHovered.Dispose();
            _scrollbarGrab.Dispose();
            _scrollbarBg.Dispose();
            _textSelectedBg.Dispose();
            _separator.Dispose();
            _headerActive.Dispose();
            _headerHovered.Dispose();
            _header.Dispose();
            _border.Dispose();
            _popupBg.Dispose();
            _buttonActive.Dispose();
            _buttonHovered.Dispose();
            _button.Dispose();
            _frameBgActive.Dispose();
            _frameBgHovered.Dispose();
            _frameBg.Dispose();
        }
    }

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();

        public void Dispose()
        { }
    }

    public void MediumText(string text, Vector4? color = null)
    {
        FontText(text, MediumFont, color);
    }
    public void DrawNoteLine(string icon, Vector4 color, string text)
    {
        MediumText(icon, color);
        var iconHeight = ImGui.GetItemRectSize().Y;

        ImGui.SameLine();

        float textHeight = ImGui.GetTextLineHeight();
        float offset = (iconHeight - textHeight) * 0.5f;
        if (offset > 0)
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + offset);

        ImGui.BeginGroup();
        ImGui.TextWrapped(text);
        ImGui.EndGroup();
    }

    public void DrawNoteLine(string icon, Vector4 color, ReadOnlySpan<SeStringUtils.RichTextEntry> fragments)
    {
        if (fragments.Length == 0)
        {
            DrawNoteLine(icon, color, string.Empty);
            return;
        }

        MediumText(icon, color);
        var iconHeight = ImGui.GetItemRectSize().Y;

        ImGui.SameLine();

        float textHeight = ImGui.GetTextLineHeight();
        float offset = (iconHeight - textHeight) * 0.5f;
        if (offset > 0)
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + offset);

        var wrapWidth = ImGui.GetContentRegionAvail().X;
        ImGui.BeginGroup();
        var richText = SeStringUtils.BuildRichText(fragments);
        SeStringUtils.RenderSeStringWrapped(richText, wrapWidth);
        ImGui.EndGroup();
    }

    public void DrawNoteLine(string icon, Vector4 color, params SeStringUtils.RichTextEntry[] fragments)
    {
        DrawNoteLine(icon, color, fragments.AsSpan());
    }

    public bool MediumTreeNode(string label, Vector4? textColor = null, float lineWidth = 2f, ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.SpanAvailWidth)
    {
        using var font = MediumFont.Push();
        var lineColor = textColor ?? ImGuiColors.DalamudWhite;

        var textSize = ImGui.CalcTextSize(label);
        var cursorScreen = ImGui.GetCursorScreenPos();
        var cursorLocal = ImGui.GetCursorPos();

        ImGui.GetWindowDrawList().AddLine(
            new Vector2(cursorScreen.X, cursorScreen.Y),
            new Vector2(cursorScreen.X, cursorScreen.Y + textSize.Y),
            ImGui.GetColorU32(lineColor),
            lineWidth * ImGuiHelpers.GlobalScale
        );

        ImGui.SetCursorPosX(cursorLocal.X + 6f);
        using var color = ImRaii.PushColor(ImGuiCol.Text, lineColor);

        return ImGui.TreeNodeEx(label, flags);
    }

    public void BooleanToColoredIcon(bool value, bool inline = true)
    {
        using var colorgreen = ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessBlue"), value);
        using var colorred = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed, !value);

        if (inline) ImGui.SameLine();

        if (value)
        {
            IconText(FontAwesomeIcon.Check);
        }
        else
        {
            IconText(FontAwesomeIcon.Times);
        }
    }

    public void DrawCacheDirectorySetting(float? contentWidth = null, float? contentStartX = null)
    {
        if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
        ColorTextWrapped("Note: The storage folder should be somewhere close to root (i.e. C:\\LightlessStorage) in a new empty folder. DO NOT point this to your game folder. DO NOT point this to your Penumbra folder.", UIColors.Get("LightlessYellow"));
        var cacheDirectory = _configService.Current.CacheFolder;
        
        if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
        if (contentWidth.HasValue) ImGui.SetNextItemWidth(contentWidth.Value - (200f * ImGuiHelpers.GlobalScale));
        ImGui.InputText("Storage Folder##cache", ref cacheDirectory, 255, ImGuiInputTextFlags.ReadOnly);

        ImGui.SameLine();
        using (ImRaii.Disabled(_cacheMonitor.LightlessWatcher != null))
        {
            if (IconButton(FontAwesomeIcon.Folder))
            {
                FileDialogManager.OpenFolderDialog("Pick Lightless Sync Storage Folder", (success, path) =>
                {
                    if (!success) return;

                    _isOneDrive = path.Contains("onedrive", StringComparison.OrdinalIgnoreCase);
                    _isPenumbraDirectory = string.Equals(path.ToLowerInvariant(), _ipcManager.Penumbra.ModDirectory?.ToLowerInvariant(), StringComparison.Ordinal);
                    var files = Directory.GetFiles(path, "*", SearchOption.AllDirectories);
                    _cacheDirectoryHasOtherFilesThanCache = false;
                    foreach (var file in files)
                    {
                        var fileName = Path.GetFileNameWithoutExtension(file);
                        if (fileName.Length != 40 && !string.Equals(fileName, "desktop", StringComparison.OrdinalIgnoreCase))
                        {
                            _cacheDirectoryHasOtherFilesThanCache = true;
                            Logger.LogWarning("Found illegal file in {path}: {file}", path, file);
                            break;
                        }
                    }
                    var dirs = Directory.GetDirectories(path);

                    if (dirs.Length != 0)
                    {
                        _cacheDirectoryHasOtherFilesThanCache = true;
                        Logger.LogWarning("Found folders in {path} not belonging to Lightless: {dirs}", path, string.Join(", ", dirs));
                    }

                    _isDirectoryWritable = IsDirectoryWritable(path);
                    _cacheDirectoryIsValidPath = PathRegex().IsMatch(path);
                    _isExternalDrive = IsPathOnExternalDrive(path);

                    if (!string.IsNullOrEmpty(path)
                        && Directory.Exists(path)
                        && _isDirectoryWritable
                        && !_isPenumbraDirectory
                        && !_isOneDrive
                        && !_cacheDirectoryHasOtherFilesThanCache
                        && _cacheDirectoryIsValidPath)
                    {
                        _configService.Current.CacheFolder = path;
                        _configService.Save();
                        _cacheMonitor.StartLightlessWatcher(path);
                        _cacheMonitor.InvokeScan();
                    }
                }, _dalamudUtil.IsWine ? @"Z:\" : @"C:\");
            }
        }
        if (_cacheMonitor.LightlessWatcher != null)
        {
            AttachToolTip("Stop the Monitoring before changing the Storage folder. As long as monitoring is active, you cannot change the Storage folder location.");
        }

        if (_isPenumbraDirectory)
        {
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            ColorTextWrapped("Do not point the storage path directly to the Penumbra directory. If necessary, make a subfolder in it.", ImGuiColors.DalamudRed);
        }
        else if (_isOneDrive)
        {
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            ColorTextWrapped("Do not point the storage path to a folder in OneDrive. Do not use OneDrive folders for any Mod related functionality.", ImGuiColors.DalamudRed);
        }
        else if (!_isDirectoryWritable)
        {
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            ColorTextWrapped("The folder you selected does not exist or cannot be written to. Please provide a valid path.", ImGuiColors.DalamudRed);
        }
        else if (_cacheDirectoryHasOtherFilesThanCache)
        {
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            ColorTextWrapped("Your selected directory has files or directories inside that are not Lightless related. Use an empty directory or a previous Lightless storage directory only.", ImGuiColors.DalamudRed);
        }
        else if (!_cacheDirectoryIsValidPath)
        {
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            ColorTextWrapped("Your selected directory contains illegal characters unreadable by FFXIV. " +
                             "Restrict yourself to latin letters (A-Z), underscores (_), dashes (-) and arabic numbers (0-9).", ImGuiColors.DalamudRed);
        }

        if (_isExternalDrive)
        {
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            ColorTextWrapped("Warning: The selected storage path is on an external or network drive. This can cause performance issues, stuttering, and slow loading times.", UIColors.Get("LightlessOrange"));
        }

        float maxCacheSize = (float)_configService.Current.MaxLocalCacheInGiB;
        var scale = ImGuiHelpers.GlobalScale;
        if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
        
        var totalAvailableWidth = (contentWidth ?? ImGui.GetContentRegionAvail().X);
        var labelWidth = 200f * scale;
        var inputWidth = 70f * scale;
        var sliderWidth = totalAvailableWidth - labelWidth - inputWidth - ImGui.GetStyle().ItemSpacing.X * 2;

        bool changed = false;

        ImGui.SetNextItemWidth(sliderWidth);
        if (ImGui.SliderFloat("##limitSlider", ref maxCacheSize, 1f, 200f, "%.2f GiB"))
        {
            changed = true;
        }
        AttachToolTip("Slide to adjust the storage limit. Hold CTRL + Click to input manually, or use the input box to the right.");

        ImGui.SameLine();
        ImGui.SetNextItemWidth(inputWidth);
        if (ImGui.InputFloat("##limitInput", ref maxCacheSize, 0f, 0f, "%.2f", ImGuiInputTextFlags.EnterReturnsTrue))
        {
            changed = true;
        }
        AttachToolTip("Enter a precise value in GiB.");

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Maximum Storage Size (GiB)");

        if (changed)
        {
            maxCacheSize = Math.Clamp(maxCacheSize, 1f, 200f);
            _configService.Current.MaxLocalCacheInGiB = maxCacheSize;
            _configService.Save();
        }

        DrawStorageUsageBar(contentWidth, contentStartX);
        
        if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
        DrawHelpText("The storage is automatically governed by Lightless. It will clear itself automatically once it reaches the set capacity by removing the oldest unused files. You typically do not need to clear it yourself.");
    }

    private void DrawStorageUsageBar(float? contentWidth = null, float? contentStartX = null)
    {
        var usedBytes = _cacheMonitor.FileCacheSize;
        if (usedBytes < 0) return;

        var maxSizeGiB = _configService.Current.MaxLocalCacheInGiB;
        var maxBytes = (double)maxSizeGiB * 1024.0 * 1024.0 * 1024.0;
        var progress = (float)(usedBytes / maxBytes);

        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, UIColors.Get("LightlessGreen")))
        {
            var scale = ImGuiHelpers.GlobalScale;
            if (contentStartX.HasValue) ImGui.SetCursorPosX(contentStartX.Value);
            var width = (contentWidth ?? ImGui.GetContentRegionAvail().X) - (200f * scale);
            var size = new Vector2(width, 0);
            ImGui.ProgressBar(progress, size, $"{progress:P1} used ({ByteToString(usedBytes)} / {maxSizeGiB:F2} GiB)");
        }
        AttachToolTip($"Used storage: {ByteToString(usedBytes)} / {maxSizeGiB:F2} GiB ({progress:P1})" + TooltipSeparator + "The storage governs itself by clearing data beyond the set storage size. It is not necessary to manually clear the storage.");
    }



    public T? DrawCombo<T>(string comboName, IEnumerable<T> comboItems, Func<T?, string> toName,
        Action<T?>? onSelected = null, T? initialSelectedItem = default)
    {
        var items = comboItems as IReadOnlyCollection<T> ?? [.. comboItems];
        if (items.Count == 0) return default;

        var selectedItem = initialSelectedItem;
        _selectedComboItems[comboName] = selectedItem;

        using var combo = BeginCombo(comboName, selectedItem == null ? "Unset Value" : toName(selectedItem));
        if (combo)
        {
            foreach (var item in items)
            {
                bool isSelected = EqualityComparer<T>.Default.Equals(item, selectedItem);
                if (ImGui.Selectable(toName(item), isSelected))
                {
                    selectedItem = item;
                    _selectedComboItems[comboName] = selectedItem;
                    onSelected?.Invoke(item!);
                }
            }
        }

        return selectedItem;
    }

    public void DrawFileScanState()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("File Scanner Status");
        ImGui.SameLine();
        if (_cacheMonitor.IsScanRunning)
        {
            ImGui.AlignTextToFramePadding();

            ImGui.TextUnformatted("Scan is running");
            ImGui.TextUnformatted("Current Progress:");
            ImGui.SameLine();
            ImGui.TextUnformatted(_cacheMonitor.TotalFiles == 1
                ? "Collecting files"
                : $"Processing {_cacheMonitor.CurrentFileProgress}/{_cacheMonitor.TotalFilesStorage} from storage ({_cacheMonitor.TotalFiles} scanned in)");
            AttachToolTip("Note: it is possible to have more files in storage than scanned in, " +
                "this is due to the scanner normally ignoring those files but the game loading them in and using them on your character, so they get " +
                "added to the local storage.");
        }
        else if (_cacheMonitor.HaltScanLocks.Any(f => f.Value > 0))
        {
            ImGui.AlignTextToFramePadding();

            ImGui.TextUnformatted("Halted (" + string.Join(", ", _cacheMonitor.HaltScanLocks.Where(f => f.Value > 0).Select(locker => locker.Key + ": " + locker.Value + " halt requests")) + ")");
            ImGui.SameLine();
            if (ImGui.Button("Reset halt requests##clearlocks"))
            {
                _cacheMonitor.ResetLocks();
            }
        }
        else
        {
            ImGui.TextUnformatted("Idle");
            if (_configService.Current.InitialScanComplete)
            {
                ImGui.SameLine();
                if (IconTextButton(FontAwesomeIcon.Play, "Force rescan"))
                {
                    _cacheMonitor.InvokeScan();
                }
            }
        }
    }

    public void DrawHelpText(string helpText, Vector4? accentColor = null)
    {
        if (InfoCalloutScope.IsEnabled)
        {

            var helpStartY = ImGui.GetCursorScreenPos().Y;
            var hasPendingCard = SettingsCardScope.TryConsumePendingCard(helpStartY, out var pendingCard);
            var sections = SplitTooltipSections(helpText);
            if (sections.Length > 0)
            {
                var cardStyle = new SettingsCardStyle();
                if (hasPendingCard)
                {
                    var contentInsetX = cardStyle.ContentInsetX * ImGuiHelpers.GlobalScale;
                    ImGui.SetCursorScreenPos(new Vector2(
                        pendingCard.Min.X + contentInsetX,
                        helpStartY));
                }

                var infoAccent = hasPendingCard
                    ? pendingCard.AccentColor
                    : accentColor ?? UIColors.Get("LightlessPurpleActive");
                InfoCalloutStyle? nestedCalloutStyle = hasPendingCard
                    ? new InfoCalloutStyle
                    {
                        TopSpacing = 8f,
                        BottomSpacing = 0f,
                        PaddingX = 14f,
                        PaddingY = 12f,
                    }
                    : null;
                var calloutRect = InfoCallout.Draw(
                    "INFO",
                    sections,
                    infoAccent,
                    hasPendingCard
                        ? pendingCard.Width - ((cardStyle.ContentInsetX * ImGuiHelpers.GlobalScale) * 2f)
                        : null,
                    nestedCalloutStyle);
                if (hasPendingCard)
                {
                    var scale = ImGuiHelpers.GlobalScale;
                    var bottomPadding = cardStyle.BottomPadding * scale;
                    ImGui.Dummy(new Vector2(0f, bottomPadding));
                    var cardMax = new Vector2(
                        pendingCard.Min.X + pendingCard.Width,
                        calloutRect.Max.Y + bottomPadding);
                    SettingsCardScope.DrawBackgroundCard(
                        pendingCard.Title,
                        pendingCard.AccentColor,
                        pendingCard.Min,
                        cardMax,
                        cardStyle);
                }
            }

            return;
        }

        ImGui.SameLine();
        IconText(FontAwesomeIcon.QuestionCircle, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        AttachToolTip(helpText);
    }

    public void DrawOAuth(ServerStorage selectedServer, float? contentStartX = null)
        => DrawOAuthProvider(selectedServer, _discordOAuthDefinition, contentStartX);

    public void DrawXIVAuthOAuth(ServerStorage selectedServer, float? contentStartX = null)
        => DrawOAuthProvider(selectedServer, _xivAuthOAuthDefinition, contentStartX);

    private void DrawOAuthProvider(ServerStorage selectedServer, OAuthProviderUiDefinition provider, float? contentStartX)
    {
        provider.State.EnsureServer(selectedServer.ServerUri);
        var oauthToken = selectedServer.OAuthToken;
        using var indent = ImRaii.PushIndent(contentStartX.HasValue ? 0f : 10f);
        if (oauthToken == null)
        {
            DrawOAuthLinkFlow(selectedServer, provider, ref oauthToken, contentStartX);
        }

        if (oauthToken == null)
            return;

        if (TryGetOAuthTokenExpiry(selectedServer, oauthToken, out var tokenExpiry) && tokenExpiry > DateTime.UtcNow)
        {
            DrawLinkedOAuthProvider(selectedServer, provider, tokenExpiry, contentStartX);
        }
        else
        {
            DrawExpiredOAuthProvider(selectedServer, provider, contentStartX);
        }

        DrawUnlinkOAuthButton(selectedServer, contentStartX);
    }

    private void DrawOAuthLinkFlow(ServerStorage selectedServer, OAuthProviderUiDefinition provider, ref string? oauthToken, float? contentStartX)
    {
        DrawOAuthCompatibilityCheck(selectedServer, provider, contentStartX);
        if (provider.State.EndpointTask is not { IsCompletedSuccessfully: true } endpointTask
            || endpointTask.Result == null)
            return;

        if (provider.State.TokenTask == null)
        {
            SetOptionalContentStart(contentStartX);
            if (IconTextButton(FontAwesomeIcon.ArrowRight, provider.AuthenticateButtonLabel))
            {
                provider.State.TokenTask = provider.GetTokenAsync(
                    endpointTask.Result,
                    selectedServer.ServerUri,
                    provider.State.TokenCts.Token);
            }

            return;
        }

        if (!provider.State.TokenTask.IsCompleted)
        {
            SetOptionalContentStart(contentStartX);
            TextWrapped(provider.BrowserText);
            SetOptionalContentStart(contentStartX);
            if (IconTextButton(FontAwesomeIcon.Ban, "Cancel Authentication"))
            {
                provider.State.CancelTokenRequest();
            }

            return;
        }

        SetOptionalContentStart(contentStartX);
        TextWrapped(provider.CompletedText);
        ImGui.SameLine();
        if (provider.State.TokenTask.IsCompletedSuccessfully
            && TrySaveOAuthToken(selectedServer, provider.State.TokenTask.Result))
        {
            oauthToken = selectedServer.OAuthToken;
            provider.State.TokenTask = null;
            ColorTextWrapped("Success", UIColors.Get("LightlessBlue"));
            return;
        }

        provider.State.TokenTask = null;
        ColorTextWrapped("Failed, please check /xllog for more information", ImGuiColors.DalamudRed);
    }

    private void DrawOAuthCompatibilityCheck(ServerStorage selectedServer, OAuthProviderUiDefinition provider, float? contentStartX)
    {
        if (provider.State.EndpointTask == null)
        {
            SetOptionalContentStart(contentStartX);
            if (IconTextButton(FontAwesomeIcon.QuestionCircle, provider.CheckSupportButtonLabel))
            {
                provider.State.EndpointTask = provider.CheckEndpointAsync(selectedServer.ServerUri);
            }

            return;
        }

        SetOptionalContentStart(contentStartX);
        if (!provider.State.EndpointTask.IsCompleted)
        {
            ColorTextWrapped($"{provider.CheckingCompatibilityText} with {selectedServer.ServerUri}", UIColors.Get("LightlessYellow"));
            return;
        }

        if (!provider.State.EndpointTask.IsCompletedSuccessfully)
        {
            ColorTextWrapped(provider.IncompatibleText, ImGuiColors.DalamudRed);
            return;
        }

        ColorTextWrapped(
            provider.State.EndpointTask.Result != null ? provider.CompatibleText : provider.IncompatibleText,
            provider.State.EndpointTask.Result != null ? UIColors.Get("LightlessBlue") : ImGuiColors.DalamudRed);
    }

    private void DrawLinkedOAuthProvider(ServerStorage selectedServer, OAuthProviderUiDefinition provider, DateTime tokenExpiry, float? contentStartX)
    {
        SetOptionalContentStart(contentStartX);
        ColorTextWrapped(provider.GetLinkedText(selectedServer), UIColors.Get("LightlessBlue"));
        SetOptionalContentStart(contentStartX);
        TextWrapped($"The OAuth2 token will expire on {tokenExpiry:yyyy-MM-dd} and automatically renew itself during login on or after {(tokenExpiry - TimeSpan.FromDays(7)):yyyy-MM-dd}.");
        SetOptionalContentStart(contentStartX);
        using (ImRaii.Disabled(!CtrlPressed()))
        {
            if (IconTextButton(FontAwesomeIcon.Exclamation, "Renew OAuth2 token manually") && CtrlPressed())
            {
                _ = RefreshOAuthLoginTokenAndReconnectAsync(selectedServer);
            }
        }

        SetOptionalContentStart(contentStartX);
        DrawHelpText("Hold CTRL to manually refresh your OAuth2 token. Normally you do not need to do this.");
        ImGuiHelpers.ScaledDummy(10f);

        SetOptionalContentStart(contentStartX);
        if (CanRefreshOAuthUids(selectedServer)
            && IconTextButton(FontAwesomeIcon.Question, provider.CheckConnectionButtonLabel))
        {
            RefreshOAuthUids(selectedServer);
        }

        DrawOAuthUidRefreshStatus(selectedServer, provider.LinkedAccountLabel, contentStartX);
    }

    private void DrawExpiredOAuthProvider(ServerStorage selectedServer, OAuthProviderUiDefinition provider, float? contentStartX)
    {
        SetOptionalContentStart(contentStartX);
        ColorTextWrapped(provider.StaleText, ImGuiColors.DalamudRed);
        SetOptionalContentStart(contentStartX);
        if (IconTextButton(FontAwesomeIcon.Exclamation, provider.RenewConnectionButtonLabel))
        {
            selectedServer.OAuthToken = null;
            _serverConfigurationManager.Save();
            _ = RenewOAuthConnectionAsync(selectedServer, provider);
        }
    }

    public bool DrawOtherPluginState()
    {
        ImGui.TextUnformatted("Mandatory Plugins:");

        ImGui.SameLine(150);
        ColorText("Penumbra", GetBoolColor(_penumbraExists));
        AttachToolTip(BuildPluginTooltip("Penumbra", _penumbraExists, _ipcManager.Penumbra.State));

        ImGui.SameLine();
        ColorText("Glamourer", GetBoolColor(_glamourerExists));
        AttachToolTip(BuildPluginTooltip("Glamourer", _glamourerExists, _ipcManager.Glamourer.State));

        ImGui.TextUnformatted("Optional Plugins:");
        ImGui.SameLine(150);
        ColorText("SimpleHeels", GetBoolColor(_heelsExists));
        AttachToolTip(BuildPluginTooltip("SimpleHeels", _heelsExists, _ipcManager.Heels.State));

        ImGui.SameLine();
        ColorText("Customize+", GetBoolColor(_customizePlusExists));
        AttachToolTip(BuildPluginTooltip("Customize+", _customizePlusExists, _ipcManager.CustomizePlus.State));

        ImGui.SameLine();
        ColorText("Honorific", GetBoolColor(_honorificExists));
        AttachToolTip(BuildPluginTooltip("Honorific", _honorificExists, _ipcManager.Honorific.State));

        ImGui.SameLine();
        ColorText("Moodles", GetBoolColor(_moodlesExists));
        AttachToolTip(BuildPluginTooltip("Moodles", _moodlesExists, _ipcManager.Moodles.State));

        ImGui.SameLine();
        ColorText("PetNicknames", GetBoolColor(_petNamesExists));
        AttachToolTip(BuildPluginTooltip("PetNicknames", _petNamesExists, _ipcManager.PetNames.State));

        ImGui.SameLine();
        ColorText("Brio", GetBoolColor(_brioExists));
        AttachToolTip(BuildPluginTooltip("Brio", _brioExists, _ipcManager.Brio.State));

        ImGui.SameLine();
        ColorText("Lifestream", GetBoolColor(_lifestreamExists));
        AttachToolTip(BuildPluginTooltip("Lifestream", _lifestreamExists, _ipcManager.Lifestream.State));

        if (!_penumbraExists || !_glamourerExists)
        {
            ImGui.TextColored(ImGuiColors.DalamudRed, "You need to install both Penumbra and Glamourer and keep them up to date to use Lightless Sync.");
            return false;
        }

        return true;
    }

    private static string BuildPluginTooltip(string pluginName, bool isAvailable, IpcConnectionState state)
    {
        var availability = isAvailable ? "available and up to date." : "unavailable or not up to date.";
        return $"{pluginName} is {availability}{Environment.NewLine}IPC State: {DescribeIpcState(state)}";
    }

    private static string DescribeIpcState(IpcConnectionState state)
        => state switch
        {
            IpcConnectionState.Unknown => "Not evaluated yet",
            IpcConnectionState.MissingPlugin => "Plugin not installed",
            IpcConnectionState.VersionMismatch => "Installed version below required minimum",
            IpcConnectionState.PluginDisabled => "Plugin installed but disabled",
            IpcConnectionState.NotReady => "Plugin is not ready yet",
            IpcConnectionState.Available => "Available",
            IpcConnectionState.Error => "Error occurred while checking IPC",
            _ => state.ToString()
        };

    public int DrawServiceSelection(bool selectOnChange = false, bool showConnect = true)
    {
        var comboEntries = _serverConfigurationManager.GetServerDisplayEntries();

        if (_serverSelectionIndex == -1)
        {
            _serverSelectionIndex = Array.IndexOf(_serverConfigurationManager.GetServerApiUrls(), _serverConfigurationManager.CurrentApiUrl);
        }
        if (_serverSelectionIndex == -1 || _serverSelectionIndex >= comboEntries.Length)
        {
            _serverSelectionIndex = 0;
        }

        using (var combo = BeginCombo("Select Service", comboEntries[_serverSelectionIndex]))
        {
            if (combo)
            {
                for (int i = 0; i < comboEntries.Length; i++)
                {
                    bool isSelected = _serverSelectionIndex == i;
                    if (ImGui.Selectable(comboEntries[i], isSelected))
                    {
                        _serverSelectionIndex = i;
                        if (selectOnChange)
                        {
                            _serverConfigurationManager.SelectServer(i);
                        }
                    }

                    if (isSelected)
                    {
                        ImGui.SetItemDefaultFocus();
                    }
                }
            }
        }

        if (showConnect)
        {
            ImGui.SameLine();
            var text = "Connect";
            if (_serverSelectionIndex == _serverConfigurationManager.CurrentServerIndex) text = "Reconnect";
            if (IconTextButton(FontAwesomeIcon.Link, text))
            {
                _serverConfigurationManager.SelectServer(_serverSelectionIndex);
                _ = _apiController.CreateConnectionsAsync();
            }
        }

        using var addCustomServiceTree = ImRaii.TreeNode("Add Custom Service");
        if (addCustomServiceTree)
        {
            ImGui.SetNextItemWidth(250);
            ImGui.InputText("Custom Service URI", ref _customServerUri, 255);
            ImGui.SetNextItemWidth(250);
            ImGui.InputText("Custom Service Name", ref _customServerName, 255);
            var canAddService = _serverConfigurationManager.TryPrepareCustomServer(
                _customServerUri,
                _customServerName,
                out _,
                out var customServiceMessage);
            using (ImRaii.Disabled(!canAddService))
            {
                if (IconTextButton(FontAwesomeIcon.Plus, "Add Custom Service")
                    && _serverConfigurationManager.TryAddCustomServer(_customServerUri, _customServerName, out _, out _))
                {
                    _customServerName = string.Empty;
                    _customServerUri = string.Empty;
                    _configService.Save();
                }
            }

            if (!string.IsNullOrWhiteSpace(_customServerUri) && !string.IsNullOrEmpty(customServiceMessage))
            {
                ColorTextWrapped(customServiceMessage, canAddService ? UIColors.Get("LightlessYellow") : ImGuiColors.DalamudRed);
            }
        }

        return _serverSelectionIndex;
    }

    public void DrawUIDComboForAuthentication(int indexOffset, Authentication item, ServerStorage selectedServer, ILogger? logger = null)
    {
        var refreshState = GetOAuthUidRefreshState(selectedServer);
        var hasUidData = refreshState?.Task.IsCompletedSuccessfully == true;
        using (ImRaii.Disabled(!hasUidData))
        {
            var aliasPairs = hasUidData
                ? refreshState!.Task.Result.Select(t => new UidAliasPair(t.Key, t.Value)).ToList()
                : [new UidAliasPair(item.UID ?? null, null)];
            var uidComboName = "UID###" + item.CharacterName + item.WorldId + selectedServer.ServerUri + indexOffset + aliasPairs.Count;
            DrawCombo(uidComboName, aliasPairs,
                (v) =>
                {
                    if (v is null)
                        return "No UID set";

                    if (!string.IsNullOrEmpty(v.Alias))
                    {
                        return $"{v.UID} ({v.Alias})";
                    }

                    if (string.IsNullOrEmpty(v.UID))
                        return "No UID set";

                    return $"{v.UID}";
                },
                (v) =>
                {
                    if (!string.Equals(v?.UID ?? null, item.UID, StringComparison.Ordinal))
                    {
                        item.UID = v?.UID ?? null;
                        _serverConfigurationManager.Save();
                    }
                },
                aliasPairs.Find(f => string.Equals(f.UID, item.UID, StringComparison.Ordinal)) ?? default);
        }

        if (!hasUidData)
        {
            AttachToolTip("Use the button above to update your UIDs from the service before you can assign UIDs to characters.");
        }
    }

    public void DrawUnlinkOAuthButton(ServerStorage selectedServer, float? contentStartX = null)
    {
        SetOptionalContentStart(contentStartX);
        using (ImRaii.Disabled(!CtrlPressed()))
        {
            if (IconTextButton(FontAwesomeIcon.Trash, "Unlink OAuth2 Connection") && UiSharedService.CtrlPressed())
            {
                selectedServer.OAuthToken = null;
                _serverConfigurationManager.Save();
                ResetOAuthTasksState();
            }
        }

        SetOptionalContentStart(contentStartX);
        DrawHelpText("Hold CTRL to unlink the current OAuth2 connection.");
    }

    public void DrawUpdateOAuthUIDsButton(ServerStorage selectedServer, float? contentStartX = null)
    {
        if (!selectedServer.UseOAuth2)
            return;

        if (contentStartX.HasValue)
        {
            ImGui.SetCursorPosX(contentStartX.Value);
        }

        using (ImRaii.Disabled(string.IsNullOrEmpty(selectedServer.OAuthToken)))
        {
            if (CanRefreshOAuthUids(selectedServer)
                && IconTextButton(FontAwesomeIcon.ArrowsSpin, "Update UIDs from Service")
                && !string.IsNullOrEmpty(selectedServer.OAuthToken))
            {
                RefreshOAuthUids(selectedServer);
            }
        }

        DrawOAuthUidRefreshStatus(selectedServer, "this linked OAuth2 account", contentStartX);

        if (string.IsNullOrEmpty(selectedServer.OAuthToken)
            || !TryGetOAuthTokenExpiry(selectedServer, selectedServer.OAuthToken, out var tokenExpiry)
            || tokenExpiry < DateTime.UtcNow)
        {
            if (contentStartX.HasValue)
            {
                ImGui.SetCursorPosX(contentStartX.Value);
            }

            ColorTextWrapped("You have no OAuth token or the OAuth token is expired. Please use the Service Configuration to link your OAuth2 account or refresh the token.", ImGuiColors.DalamudRed);
        }
    }

    private bool TryGetOAuthTokenExpiry(ServerStorage selectedServer, string oauthToken, out DateTime tokenExpiry)
    {
        if (_oauthTokenExpiry.TryGetValue(oauthToken, out tokenExpiry))
            return true;

        if (ServerConfigurationMaintenance.TryReadOAuthToken(oauthToken, out var jwt))
        {
            tokenExpiry = _oauthTokenExpiry[oauthToken] = jwt.ValidTo;
            return true;
        }

        Logger.LogWarning("Could not parse OAuth token, deleting");
        selectedServer.OAuthToken = null;
        _serverConfigurationManager.Save();
        tokenExpiry = DateTime.MinValue;
        return false;
    }

    private bool TrySaveOAuthToken(ServerStorage selectedServer, string? oauthToken)
    {
        if (!ServerConfigurationMaintenance.TryReadOAuthToken(oauthToken, out var jwt))
        {
            Logger.LogWarning("OAuth flow returned an unreadable token");
            return false;
        }

        selectedServer.OAuthToken = oauthToken;
        _oauthTokenExpiry[oauthToken!] = jwt.ValidTo;
        _serverConfigurationManager.Save();
        RefreshOAuthUids(selectedServer);
        return true;
    }

    private void RefreshOAuthUids(ServerStorage selectedServer)
    {
        if (string.IsNullOrEmpty(selectedServer.OAuthToken))
            return;

        _oauthUidRefresh = new(
            selectedServer.ServerUri,
            selectedServer.OAuthToken,
            _serverConfigurationManager.GetOAuthUidsAsync(selectedServer.ServerUri, selectedServer.OAuthToken));
    }

    private void DrawOAuthUidRefreshStatus(ServerStorage selectedServer, string linkedAccountLabel, float? contentStartX)
    {
        var refreshState = GetOAuthUidRefreshState(selectedServer);
        if (refreshState == null)
            return;

        var refreshTask = refreshState.Task;
        SetOptionalContentStart(contentStartX);
        if (!refreshTask.IsCompleted)
        {
            ColorTextWrapped("Checking UIDs on Server", UIColors.Get("LightlessYellow"));
            return;
        }

        if (!refreshTask.IsCompletedSuccessfully)
        {
            ColorTextWrapped("Could not load UIDs from the service", ImGuiColors.DalamudRed);
            return;
        }

        var foundUids = refreshTask.Result.Count;
        var primaryUid = refreshTask.Result.FirstOrDefault();
        var vanity = string.IsNullOrEmpty(primaryUid.Value) ? "-" : primaryUid.Value;
        if (foundUids > 0)
        {
            TryAssignSingleOAuthUidToCurrentCharacter(selectedServer, refreshTask.Result);
            ColorTextWrapped($"Found {foundUids} associated UIDs on the server, Primary UID: {primaryUid.Key} (Vanity UID: {vanity})",
                UIColors.Get("LightlessBlue"));
            return;
        }

        ColorTextWrapped($"Found no UIDs associated to {linkedAccountLabel}", ImGuiColors.DalamudRed);
    }

    private bool CanRefreshOAuthUids(ServerStorage selectedServer)
    {
        var refreshState = GetOAuthUidRefreshState(selectedServer);
        return refreshState == null || refreshState.Task.IsCompleted;
    }

    private OAuthUidRefreshState? GetOAuthUidRefreshState(ServerStorage selectedServer)
    {
        if (_oauthUidRefresh == null
            || string.IsNullOrEmpty(selectedServer.OAuthToken)
            || !string.Equals(_oauthUidRefresh.ServerUri, selectedServer.ServerUri, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_oauthUidRefresh.OAuthToken, selectedServer.OAuthToken, StringComparison.Ordinal))
            return null;

        return _oauthUidRefresh;
    }

    private void TryAssignSingleOAuthUidToCurrentCharacter(ServerStorage selectedServer, Dictionary<string, string> uids)
    {
        if (uids.Count != 1)
            return;

        var uid = uids.Keys.First();
        if (string.IsNullOrEmpty(uid))
            return;

        var characterName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        if (string.IsNullOrWhiteSpace(characterName) || worldId == 0)
            return;

        Authentication? currentCharacter = null;
        foreach (var auth in selectedServer.Authentications)
        {
            if (!string.Equals(auth.CharacterName, characterName, StringComparison.Ordinal) || auth.WorldId != worldId)
                continue;

            if (currentCharacter != null)
                return;

            currentCharacter = auth;
        }

        if (currentCharacter == null)
        {
            selectedServer.Authentications.Add(new Authentication
            {
                CharacterName = characterName,
                WorldId = worldId,
                UID = uid,
                SecretKeyIdx = -1,
                LastSeenCID = _dalamudUtil.GetCID(),
            });
            _serverConfigurationManager.Save();
            return;
        }

        if (!string.IsNullOrEmpty(currentCharacter.UID))
            return;

        currentCharacter.UID = uid;
        currentCharacter.LastSeenCID = _dalamudUtil.GetCID();
        _serverConfigurationManager.Save();
    }

    private async Task RenewOAuthConnectionAsync(ServerStorage selectedServer, OAuthProviderUiDefinition provider)
    {
        var url = await provider.CheckEndpointAsync(selectedServer.ServerUri).ConfigureAwait(false);
        if (url == null)
            return;

        var oauthToken = await provider.GetTokenAsync(url, selectedServer.ServerUri, CancellationToken.None).ConfigureAwait(false);
        if (!TrySaveOAuthToken(selectedServer, oauthToken))
            return;

        await _apiController.CreateConnectionsAsync().ConfigureAwait(false);
    }

    private async Task RefreshOAuthLoginTokenAndReconnectAsync(ServerStorage selectedServer)
    {
        if (!await _tokenProvider.TryUpdateOAuth2LoginTokenAsync(selectedServer, forced: true).ConfigureAwait(false))
            return;

        await _apiController.CreateConnectionsAsync().ConfigureAwait(false);
    }

    private static void SetOptionalContentStart(float? contentStartX)
    {
        if (contentStartX.HasValue)
        {
            ImGui.SetCursorPosX(contentStartX.Value);
        }
    }

    private readonly Dictionary<FontAwesomeIcon, Vector2> _iconButtonSizeCache = [];
    private readonly Dictionary<FontAwesomeIcon, Vector2> _iconSizeCache = [];
    private float _iconCacheScale;

    public Vector2 GetIconButtonSize(FontAwesomeIcon icon)
    {
        var scale = ImGuiHelpers.GlobalScale;
        if (MathF.Abs(scale - _iconCacheScale) > 0.0001f)
        {
            _iconButtonSizeCache.Clear();
            _iconSizeCache.Clear();
            _iconCacheScale = scale;
        }

        if (_iconButtonSizeCache.TryGetValue(icon, out var cached))
            return cached;

        using var font = IconFont.Push();
        var size = ImGuiHelpers.GetButtonSize(icon.ToIconString());
        _iconButtonSizeCache[icon] = size;
        return size;
    }

    public Vector2 GetIconSize(FontAwesomeIcon icon)
    {
        var scale = ImGuiHelpers.GlobalScale;
        if (MathF.Abs(scale - _iconCacheScale) > 0.0001f)
        {
            _iconButtonSizeCache.Clear();
            _iconSizeCache.Clear();
            _iconCacheScale = scale;
        }

        if (_iconSizeCache.TryGetValue(icon, out var cached))
            return cached;

        using var font = IconFont.Push();
        var size = ImGui.CalcTextSize(icon.ToIconString());
        _iconSizeCache[icon] = size;
        return size;
    }

    public float GetIconTextButtonSize(FontAwesomeIcon icon, string text)
    {
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(icon.ToIconString());

        Vector2 vector2 = ImGui.CalcTextSize(text);
        float num = 3f * ImGuiHelpers.GlobalScale;
        return vector.X + vector2.X + ImGui.GetStyle().FramePadding.X * 2f + num;
    }

    public bool IconButton(FontAwesomeIcon icon, float? height = null)
    {
        string text = icon.ToIconString();

        ImGui.PushID(text);
        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(text);
        ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
        Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
        float x = vector.X + ImGui.GetStyle().FramePadding.X * 2f;
        float frameHeight = height ?? ImGui.GetFrameHeight();
        bool result = ImGui.Button(string.Empty, new Vector2(x, frameHeight));
        Vector2 pos = new Vector2(cursorScreenPos.X + ImGui.GetStyle().FramePadding.X,
            cursorScreenPos.Y + (height ?? ImGui.GetFrameHeight()) / 2f - (vector.Y / 2f));
        using (IconFont.Push())
            windowDrawList.AddText(pos, ImGui.GetColorU32(ImGuiCol.Text), text);
        ImGui.PopID();

        return result;
    }

    public void IconText(FontAwesomeIcon icon, uint color)
    {
        FontText(icon.ToIconString(), IconFont, color);
    }

    public void IconText(FontAwesomeIcon icon, Vector4? color = null)
    {
        IconText(icon, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    public bool IconTextButton(FontAwesomeIcon icon, string text, float? width = null, bool isInPopup = false, bool? center = null)
    {
        return IconTextButtonInternal(icon, text,
            isInPopup ? ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.PopupBg)) : null,
            width <= 0 ? null : width, center);
    }

    public IDalamudTextureWrap LoadImage(byte[] imageData)
    {
        return _textureProvider.CreateFromImageAsync(imageData).Result;
    }

    private static readonly (bool ItemHq, bool HiRes)[] IconLookupOrders =
    [
        (false, true),
        (true,  true),
        (false, false),
        (true,  false)
    ];

    public bool TryGetIcon(uint iconId, out IDalamudTextureWrap? wrap)
    {
        foreach (var (itemHq, hiRes) in IconLookupOrders)
        {
            if (TryGetIconWithLookup(iconId, itemHq, hiRes, out wrap))
                return true;
        }

        foreach (var (itemHq, hiRes) in IconLookupOrders)
        {
            if (!_textureProvider.TryGetIconPath(new GameIconLookup(iconId, itemHq, hiRes), out var path) || string.IsNullOrEmpty(path))
                continue;

            try
            {
                var reference = _textureProvider.GetFromGame(path);
                if (reference.TryGetWrap(out var texture, out _))
                {
                    wrap = texture;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Logger.LogTrace(ex, "Failed to load icon {IconId} from path {Path}", iconId, path);
            }
        }

        foreach (var hiRes in new[] { true, false })
        {
            var manualPath = BuildIconPath(iconId, hiRes);
            if (TryLoadTextureFromPath(manualPath, iconId, out wrap))
                return true;
        }

        wrap = null;
        return false;
    }

    private bool TryLoadTextureFromPath(string path, uint iconId, out IDalamudTextureWrap? wrap)
    {
        try
        {
            var reference = _textureProvider.GetFromGame(path);
            if (reference.TryGetWrap(out var texture, out _))
            {
                wrap = texture;
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "Failed to load icon {IconId} from manual path {Path}", iconId, path);
        }

        wrap = null;
        return false;
    }

    private static string BuildIconPath(uint iconId, bool hiRes)
    {
        var folder = iconId - iconId % 1000;
        var basePath = $"ui/icon/{folder:000000}/{iconId:000000}";
        return hiRes ? $"{basePath}_hr1.tex" : $"{basePath}.tex";
    }

    private bool TryGetIconWithLookup(uint iconId, bool itemHq, bool hiRes, out IDalamudTextureWrap? wrap)
    {
        try
        {
            var icon = _textureProvider.GetFromGameIcon(new GameIconLookup(iconId, itemHq, hiRes));
            if (icon.TryGetWrap(out var texture, out _))
            {
                wrap = texture;
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "Failed to load icon {IconId} (HQ:{ItemHq}, HR:{HiRes})", iconId, itemHq, hiRes);
        }

        wrap = null;
        return false;
    }

    internal static void DistanceSeparator()
    {
        ImGuiHelpers.ScaledDummy(5);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(5);
    }

    [LibraryImport("user32")]
    internal static partial short GetKeyState(int nVirtKey);

    internal void ResetOAuthTasksState()
    {
        _discordOAuth.Reset();
        _xivAuthOAuth.Reset();
        _oauthUidRefresh = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;

        base.Dispose(disposing);

        UidFont.Dispose();
        GameFont.Dispose();
        MediumFont.Dispose();
        _discordOAuth.Dispose();
        _xivAuthOAuth.Dispose();
    }

    private static void CenterWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
    }

    [GeneratedRegex(@"^(?:[a-zA-Z]:\\[\w\s\-\\]+?|\/(?:[\w\s\-\/])+?)$", RegexOptions.ECMAScript, 5000)]
    private static partial Regex PathRegex();

    private static void FontText(string text, IFontHandle font, Vector4? color = null)
    {
        FontText(text, font, color == null ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(color.Value));
    }

    private static void FontText(string text, IFontHandle font, uint color)
    {
        using var pushedFont = font.Push();
        using var pushedColor = ImRaii.PushColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
    }

    private bool IconTextButtonInternal(FontAwesomeIcon icon, string text, Vector4? defaultColor = null, float? width = null, bool? center = null)
    {
        string displayText = text;
        string idText = text;
        int idSeparatorIndex = text.IndexOf("##", StringComparison.Ordinal);
        if (idSeparatorIndex >= 0)
        {
            displayText = text[..idSeparatorIndex];
            idText = text[(idSeparatorIndex + 2)..];
            if (string.IsNullOrEmpty(idText))
                idText = displayText;
        }

        if (SettingsActionButtonScope.IsEnabled && !defaultColor.HasValue)
        {
            var accentColor = SettingsPageChromeScope.ResolveAccent(UIColors.Get("LightlessPurpleActive"));
            return ActionButton.Draw($"##action-button-{idText}", icon, displayText, accentColor, width, center == true);
        }

        int num = 0;
        if (defaultColor.HasValue)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, defaultColor.Value);
            num++;
        }

        ImGui.PushID(idText);

        Vector2 vector;
        using (IconFont.Push())
            vector = ImGui.CalcTextSize(icon.ToIconString());

        Vector2 vector2 = ImGui.CalcTextSize(displayText);
        ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
        Vector2 cursorScreenPos = ImGui.GetCursorScreenPos();
        float num2 = 3f * ImGuiHelpers.GlobalScale;

        float totalTextWidth = vector.X + num2 + vector2.X;
        float x = width ?? totalTextWidth + ImGui.GetStyle().FramePadding.X * 2f;
        float frameHeight = ImGui.GetFrameHeight();

        bool result = ImGui.Button(string.Empty, new Vector2(x, frameHeight));

        bool shouldCenter = center == true;

        Vector2 pos = shouldCenter
        ? new Vector2(
            cursorScreenPos.X + (x - totalTextWidth) / 2f,
            cursorScreenPos.Y + (frameHeight - vector.Y) / 2f)
        : new Vector2(
            cursorScreenPos.X + ImGui.GetStyle().FramePadding.X,
            cursorScreenPos.Y + ImGui.GetStyle().FramePadding.Y);

        using (IconFont.Push())
            windowDrawList.AddText(pos, ImGui.GetColorU32(ImGuiCol.Text), icon.ToIconString());

        Vector2 pos2 = new Vector2(pos.X + vector.X + num2, cursorScreenPos.Y + ImGui.GetStyle().FramePadding.Y);
        windowDrawList.AddText(pos2, ImGui.GetColorU32(ImGuiCol.Text), displayText);
        ImGui.PopID();
        if (num > 0)
        {
            ImGui.PopStyleColor(num);
        }

        return result;
    }

    public sealed record IconScaleData(Vector2 IconSize, Vector2 NormalizedIconScale, float OffsetX, float IconScaling);

    private sealed class OAuthProviderUiState : IDisposable
    {
        public string? ServerUri { get; private set; }
        public Task<Uri?>? EndpointTask { get; set; }
        public Task<string?>? TokenTask { get; set; }
        public CancellationTokenSource TokenCts { get; private set; } = new();

        public void EnsureServer(string serverUri)
        {
            if (string.Equals(ServerUri, serverUri, StringComparison.OrdinalIgnoreCase))
                return;

            Reset();
            ServerUri = serverUri;
        }

        public void CancelTokenRequest()
        {
            TokenCts = TokenCts.CancelRecreate();
            TokenTask = null;
        }

        public void Reset()
        {
            ServerUri = null;
            EndpointTask = null;
            TokenCts = TokenCts.CancelRecreate();
            TokenTask = null;
        }

        public void Dispose()
            => TokenCts.Dispose();
    }

    private readonly record struct OAuthProviderUiDefinition(
        OAuthProviderUiState State,
        string CheckSupportButtonLabel,
        string CheckingCompatibilityText,
        string CompatibleText,
        string IncompatibleText,
        string AuthenticateButtonLabel,
        string BrowserText,
        string CompletedText,
        string LinkedAccountLabel,
        string CheckConnectionButtonLabel,
        string StaleText,
        string RenewConnectionButtonLabel,
        Func<string, Task<Uri?>> CheckEndpointAsync,
        Func<Uri, string, CancellationToken, Task<string?>> GetTokenAsync,
        Func<ServerStorage, string> GetLinkedText);

    private sealed record OAuthUidRefreshState(string ServerUri, string OAuthToken, Task<Dictionary<string, string>> Task);

    private sealed record UidAliasPair(string? UID, string? Alias);

}
