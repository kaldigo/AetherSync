using LightlessSync.Services.Profiles;
using System.Numerics;

namespace LightlessSync.UI;

internal sealed class ProfileSettingsDraft
{
    public string Description = string.Empty;
    public readonly List<int> Tags = [];
    public bool BackgroundEnabled;
    public Vector4 BackgroundColor;
    public bool AccentEnabled;
    public Vector4 AccentColor;
    public bool IsNsfw;
    public readonly ProfileHousingDraft Housing = new();
    public readonly ProfileWorldDraft World = new();
    public readonly ProfileTimeDraft Time = new();

    public bool IsInitialized { get; private set; }
    public ProfileEditorSettings Saved { get; private set; }

    public ProfileEditorSettings Capture()
        => new(Description, Tags, new(BackgroundEnabled, BackgroundColor, AccentEnabled, AccentColor),
            new(Housing.Value, World.Value, Time.Value), IsNsfw);

    public bool HasChanges => IsInitialized && !Capture().HasSameValues(Saved);

    public void Sync(ProfileEditorSettings settings)
    {
        if (IsInitialized && Saved.HasSameValues(settings))
            return;
        ProfileEditorSettings current = Capture();
        if (!IsInitialized || string.Equals(current.Description, Saved.Description, StringComparison.Ordinal))
            Description = settings.Description;
        if (!IsInitialized || ProfileEditorSettings.TagsEqual(current.Tags, Saved.Tags))
            SetTags(settings.Tags);
        if (!IsInitialized || current.Colors.HasSameValues(Saved.Colors))
            ApplyColors(settings.Colors);
        if (!IsInitialized || current.Location.Housing == Saved.Location.Housing)
            Housing.Load(settings.Location.Housing);
        if (!IsInitialized || current.Location.World == Saved.Location.World)
            World.Load(settings.Location.World);
        if (!IsInitialized || current.Location.Time == Saved.Location.Time)
            Time.Load(settings.Location.Time);
        if (!IsInitialized || current.IsNsfw == Saved.IsNsfw)
            IsNsfw = settings.IsNsfw;
        Commit(settings);
    }

    public void Commit(ProfileEditorSettings settings)
    {
        Saved = settings.Snapshot();
        IsInitialized = true;
    }

    public void Revert()
    {
        Description = Saved.Description;
        SetTags(Saved.Tags);
        ApplyColors(Saved.Colors);
        Housing.Load(Saved.Location.Housing);
        World.Load(Saved.Location.World);
        Time.Load(Saved.Location.Time);
        IsNsfw = Saved.IsNsfw;
    }

    private void SetTags(IReadOnlyList<int> tags)
    {
        Tags.Clear();
        Tags.AddRange(tags);
    }

    private void ApplyColors(ProfileEditorColors colors)
    {
        BackgroundEnabled = colors.BackgroundEnabled;
        BackgroundColor = colors.BackgroundColor;
        AccentEnabled = colors.AccentEnabled;
        AccentColor = colors.AccentColor;
    }
}

internal sealed class ProfileHousingDraft
{
    public bool Enabled;
    public ProfileHousingDistrict District = ProfileHousingDistrict.Mist;
    public int Ward = 1;
    public int Plot = 1;
    public bool IsLocked;

    public ProfileHousingAddress? Value => Enabled
        ? new(District, Ward, Plot, ProfileHousingAddress.GetSize(District, Plot), IsLocked)
        : null;

    public void Load(ProfileHousingAddress? address)
    {
        Enabled = address.HasValue;
        District = address?.District ?? ProfileHousingDistrict.Mist;
        Ward = Math.Clamp(address?.Ward ?? 1, 1, 30);
        Plot = Math.Clamp(address?.Plot ?? 1, 1, 60);
        IsLocked = address?.IsLocked ?? false;
    }
}

internal sealed class ProfileWorldDraft
{
    public bool Enabled;
    public uint DataCenterId;
    public ushort WorldId;

    public ProfileWorldInfo? Value => Enabled && DataCenterId != 0 && WorldId != 0
        ? new(DataCenterId, WorldId)
        : null;

    public void Load(ProfileWorldInfo? world)
    {
        Enabled = world?.IsValid == true;
        DataCenterId = Enabled ? world!.Value.DataCenterId : 0;
        WorldId = Enabled ? world!.Value.WorldId : (ushort)0;
    }
}

internal sealed class ProfileTimeDraft
{
    internal const int DefaultStartMinutes = 19 * 60;
    internal const int DefaultEndMinutes = 23 * 60 + 30;

    public bool Enabled;
    public int OffsetMinutes;
    public bool Use24Hour = true;
    public bool PlayWindowEnabled;
    public int StartMinutes = DefaultStartMinutes;
    public int EndMinutes = DefaultEndMinutes;
    public bool DaysEnabled;
    public byte DaysMask = ProfileTimeInfo.AllDaysMask;

    public ProfileTimeInfo? Value => Enabled
        ? new(OffsetMinutes, Use24Hour, PlayWindowEnabled, StartMinutes, EndMinutes,
            DaysEnabled, ProfileTimeInfo.NormalizeDaysMask(DaysMask))
        : null;

    public void EnsureDefaults()
    {
        if (OffsetMinutes < ProfileTimeInfo.MinUtcOffsetMinutes || OffsetMinutes > ProfileTimeInfo.MaxUtcOffsetMinutes)
            OffsetMinutes = 0;
        if (PlayWindowEnabled)
            EnsurePlayWindowDefaults();
        DaysMask = ProfileTimeInfo.NormalizeDaysMask(DaysMask);
    }

    public void EnsurePlayWindowDefaults()
    {
        if (!ProfileTimeInfo.IsValidTime(StartMinutes))
            StartMinutes = DefaultStartMinutes;
        if (!ProfileTimeInfo.IsValidTime(EndMinutes))
            EndMinutes = DefaultEndMinutes;
    }

    public void Load(ProfileTimeInfo? time)
    {
        if (time?.IsValid != true)
            time = null;
        Enabled = time.HasValue;
        OffsetMinutes = time?.UtcOffsetMinutes ?? 0;
        Use24Hour = time?.Use24Hour ?? true;
        PlayWindowEnabled = time?.HasPlayWindow ?? false;
        StartMinutes = Math.Clamp(time?.PlayWindowStartMinutes ?? DefaultStartMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        EndMinutes = Math.Clamp(time?.PlayWindowEndMinutes ?? DefaultEndMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        DaysEnabled = time?.HasDayAvailability ?? false;
        DaysMask = DaysEnabled
            ? ProfileTimeInfo.NormalizeDaysMask(time!.Value.AvailableDaysMask)
            : ProfileTimeInfo.AllDaysMask;
    }
}
