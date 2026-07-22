using Dalamud.Bindings.ImGui;
using LightlessSync.API.Data;
using LightlessSync.Services;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using System.Numerics;

namespace LightlessSync.UI.Optimization.Rows;

internal sealed class SyncshellCardCache
{
    private const int Capacity = 24;
    private static readonly Vector4 DefaultBackground = new(0.075f, 0.07f, 0.09f, 1f);

    private readonly UiSharedService _uiSharedService;
    private readonly LightlessProfileManager _profileManager;

    private readonly Dictionary<string, SyncshellCardData> _entries = new(StringComparer.Ordinal);
    private SyncshellCardData? _loading;
    private long _useSequence;

    public SyncshellCardCache(UiSharedService uiSharedService, LightlessProfileManager profileManager)
    {
        _uiSharedService = uiSharedService;
        _profileManager = profileManager;
    }

    public SyncshellCardData Get(GroupData group)
    {
        LightlessGroupProfileData profile = _profileManager.GetLightlessGroupProfile(group);
        long useSequence = ++_useSequence;
        if (ReferenceEquals(profile, _profileManager.LoadingProfileGroupData))
            return _loading ??= Create(profile, useSequence, isLoading: true);

        if (_entries.TryGetValue(group.GID, out SyncshellCardData? cached))
        {
            cached.LastUse = useSequence;
            if (ReferenceEquals(cached.Source, profile))
                return cached;

            _entries.Remove(group.GID);
        }

        if (_entries.Count >= Capacity)
        {
            KeyValuePair<string, SyncshellCardData> oldest = _entries.MinBy(static pair => pair.Value.LastUse);
            _entries.Remove(oldest.Key);
        }

        SyncshellCardData created = Create(profile, useSequence, isLoading: false);
        _entries.Add(group.GID, created);
        return created;
    }

    private SyncshellCardData Create(LightlessGroupProfileData profile, long useSequence, bool isLoading)
    {
        IReadOnlyList<ProfileTagDefinition> tags = isLoading ? [] : ProfileTagService.ResolveTags(profile.Tags);
        return new SyncshellCardData(
            profile,
            tags,
            ProfileTagService.BuildSummary(tags),
            isLoading ? default : BuildMetadata(profile),
            UIColors.HexToRgbaOrNull(profile.Colors?.BackgroundColorHex) ?? DefaultBackground,
            UIColors.HexToRgbaOrNull(profile.Colors?.AccentColorHex),
            isLoading,
            useSequence);
    }

    private SyncshellCardMetadata BuildMetadata(LightlessGroupProfileData profile)
    {
        SyncshellCardHousing? housing = profile.HousingAddress is { IsValid: true } address
            ? new SyncshellCardHousing(address.IconId, ProfileLocationText.FormatCompactHousing(address))
            : null;

        string world = profile.WorldInfo is { } worldInfo
            ? _uiSharedService.FormatProfileWorld(worldInfo)
            : string.Empty;

        return new SyncshellCardMetadata(housing, world);
    }
}

internal sealed class SyncshellCardData(
    LightlessGroupProfileData source,
    IReadOnlyList<ProfileTagDefinition> tags,
    string tagSummary,
    SyncshellCardMetadata metadata,
    Vector4 background,
    Vector4? accent,
    bool isLoading,
    long lastUse)
{
    private SyncshellCardTheme _paletteTheme;
    private SyncshellCardPalette _palette;
    private bool _hasPalette;

    public LightlessGroupProfileData Source { get; } = source;
    public IReadOnlyList<ProfileTagDefinition> Tags { get; } = tags;
    public string TagSummary { get; } = tagSummary;
    public SyncshellCardMetadata Metadata { get; } = metadata;
    public Vector4 Background { get; } = background;
    public Vector4? Accent { get; } = accent;
    public bool IsLoading { get; } = isLoading;
    public long LastUse { get; set; } = lastUse;

    public SyncshellCardPalette GetPalette(SyncshellCardTheme theme)
    {
        if (!_hasPalette || theme != _paletteTheme)
        {
            _paletteTheme = theme;
            _palette = theme.Create(Background, Accent);
            _hasPalette = true;
        }

        return _palette;
    }
}

internal readonly record struct SyncshellCardHousing(uint IconId, string Text);
internal readonly record struct SyncshellCardMetadata(SyncshellCardHousing? Housing, string World);

internal readonly record struct SyncshellCardPalette(
    Vector4 Text,
    Vector4 MutedText,
    Vector4 Disabled,
    Vector4 Accent,
    Vector4 Warning,
    Vector4 Outline);

internal readonly record struct SyncshellCardTheme(
    Vector4 Text,
    Vector4 Disabled,
    Vector4 Border,
    Vector4 Warning,
    Vector4 DefaultAccent)
{
    public static SyncshellCardTheme Current()
    {
        ImGuiStylePtr style = ImGui.GetStyle();
        return new SyncshellCardTheme(
            style.Colors[(int)ImGuiCol.Text],
            style.Colors[(int)ImGuiCol.TextDisabled],
            style.Colors[(int)ImGuiCol.Border],
            UIColors.Get("LightlessYellow"),
            UIColors.Get("LightlessPurple"));
    }

    public SyncshellCardPalette Create(Vector4 background, Vector4? accent)
    {
        Vector4 surface = background with { W = 1f };
        Vector4 resolvedAccent = accent ?? DefaultAccent;
        return new SyncshellCardPalette(
            Luminance.EnsureContrast(Text with { W = 1f }, surface, 4.5f),
            Luminance.EnsureContrast(Disabled with { W = 0.88f }, surface, 3.5f),
            Luminance.EnsureContrast(Disabled with { W = 0.68f }, surface, 3f),
            Luminance.EnsureContrast(resolvedAccent with { W = 1f }, surface, 3f),
            Luminance.EnsureContrast(Warning with { W = 1f }, surface, 3f),
            Luminance.EnsureContrast(Border with { W = 1f }, surface, 3f));
    }
}
