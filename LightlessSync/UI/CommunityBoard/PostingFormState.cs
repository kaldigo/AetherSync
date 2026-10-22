using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI.CommunityBoard;

internal enum PostingLocationKind
{
    None,
    House,
    Aetheryte,
    Custom,
}

internal enum PostingHouseKind
{
    Plot,
    Apartment,
}

internal sealed class PostingFormState
{
    private int _imageRequest;
    private int _bannerRequest;

    public string Title = string.Empty;
    public string Description = string.Empty;
    public DateTimeOffset Start = DateTimeOffset.UtcNow.AddHours(1);
    public DateTimeOffset End = DateTimeOffset.UtcNow.AddHours(5);
    public HashSet<int> SelectedTagIds = new();
    public World SelectedWorld;
    public bool IsNSFW;
    public bool Open = true;

    public bool AttachGroup;
    public bool AttachTempGroup;
    public string? SelectedOwnedGroupGid;
    public string TempGroupPassword = string.Empty;

    public byte[]? QueuedImage { get; private set; }
    public string? ExistingImageUrl;
    public bool ImageError { get; private set; }

    public byte[]? QueuedBanner { get; private set; }
    public string? ExistingBannerUrl;
    public bool BannerError { get; private set; }

    public PostingLocationKind LocationKind = PostingLocationKind.None;

    public PostingHouseKind HouseKind = PostingHouseKind.Plot;
    public ProfileHousingDistrict HouseDistrict = ProfileHousingDistrict.Mist;
    public int HouseWard = 1;
    public int HousePlot = 1;
    public int HouseRoom = 1;
    public bool ApartmentSubdivision;
    public bool HouseLocked;

    public uint AetheryteId;
    public uint LocationInstanceId = 1;
    public string LocationCustomString = string.Empty;

    public string SubmitError = string.Empty;
    public bool IsSubmitting;

    internal void PickImage(UiSharedService uiShared, Action<Action> publish, Func<PostingFormState> currentState, bool banner = false)
    {
        const string filter = "Images{.png,.jpg,.jpeg,.webp,.bmp}";
        uiShared.FileDialogManager.OpenFileDialog(banner ? "Select posting banner" : "Select posting image", filter, (success, file) =>
        {
            if (!success || !ReferenceEquals(this, currentState())) return;
            int request = BeginImageChange(banner);
            _ = Task.Run(async () =>
            {
                byte[]? bytes = await PostingTemplate.ReadImageAsync(file, banner ? 840 : 512, banner ? 260 : 512)
                    .ConfigureAwait(false);
                publish(() =>
                {
                    if (ReferenceEquals(this, currentState()))
                        TryApplyImage(request, bytes, banner);
                });
            });
        });
    }

    internal int BeginImageChange(bool banner = false)
        => banner ? ++_bannerRequest : ++_imageRequest;

    internal bool TryApplyImage(int request, byte[]? bytes, bool banner = false)
    {
        if (request != (banner ? _bannerRequest : _imageRequest)) return false;
        SetImage(bytes ?? (banner ? QueuedBanner : QueuedImage), bytes is null, banner);
        return true;
    }

    internal void ClearImage(bool banner = false)
    {
        BeginImageChange(banner);
        SetImage(null, false, banner);
    }

    internal (int Image, int Banner) BeginTemplateImport()
        => (BeginImageChange(), BeginImageChange(banner: true));

    internal bool IsCurrentTemplateImport((int Image, int Banner) request)
        => request == (_imageRequest, _bannerRequest);

    internal bool TryApplyTemplate(PostingTemplateLoadResult input, (int Image, int Banner) request)
    {
        if (!IsCurrentTemplateImport(request)) return false;
        ApplyFromTemplate(input.Template);
        if (!string.IsNullOrEmpty(input.Template.ImageFileName))
            SetImage(input.Image.Bytes, input.Image.Status == PostingImageStatus.Invalid, banner: false);
        if (!string.IsNullOrEmpty(input.Template.BannerFileName))
            SetImage(input.Banner.Bytes, input.Banner.Status == PostingImageStatus.Invalid, banner: true);
        return true;
    }

    private void SetImage(byte[]? bytes, bool error, bool banner)
    {
        if (banner)
        {
            QueuedBanner = bytes;
            BannerError = error;
        }
        else
        {
            QueuedImage = bytes;
            ImageError = error;
        }
    }

    public static PostingFormState FromExisting(PostingDto posting)
    {
        var state = new PostingFormState
        {
            Title = posting.Title,
            Description = posting.Description,
            Start = posting.StartTime.ToUniversalTime(),
            End = posting.EndTime.ToUniversalTime(),
            SelectedWorld = posting.ServerId,
            IsNSFW = posting.IsNSFW,
            Open = posting.Open,
            AttachGroup = posting.HasTempGroup || !string.IsNullOrEmpty(posting.GroupGID),
            AttachTempGroup = posting.HasTempGroup,
            SelectedOwnedGroupGid = posting.HasTempGroup ? null : posting.GroupGID,
            TempGroupPassword = posting.TempGroupPW ?? string.Empty,
            ExistingImageUrl = posting.ImageUrl,
            ExistingBannerUrl = posting.BannerImageUrl,
        };

        if (posting.Tags is { Length: > 0 })
        {
            foreach (var id in posting.Tags) state.SelectedTagIds.Add(id);
        }

        ApplyLocation(state, posting.Location);
        return state;
    }

    private void ApplyFromTemplate(PostingTemplate template)
    {
        if (template is null) return;
        Title = template.Title ?? string.Empty;
        Description = template.Description ?? string.Empty;
        IsNSFW = template.IsNSFW;

        SelectedTagIds.Clear();
        if (template.Tags is { Length: > 0 })
        {
            foreach (var id in template.Tags.Take(5)) SelectedTagIds.Add(id);
        }

        if (template.World.HasValue)
            SelectedWorld = template.World.Value;

        ApplySchedule(template);
        ApplySyncshell(template);

        ApplyLocation(this, template.Location);
    }

    private void ApplySchedule(PostingTemplate template)
    {
        if (!template.StartTimeOfDay.HasValue || !template.EndTimeOfDay.HasValue) return;

        var today = DateTime.Today;
        var startLocal = DateTime.SpecifyKind(today.Add(template.StartTimeOfDay.Value), DateTimeKind.Local);
        var endLocal = DateTime.SpecifyKind(today.Add(template.EndTimeOfDay.Value), DateTimeKind.Local);
        if (endLocal <= startLocal) endLocal = endLocal.AddDays(1);

        Start = new DateTimeOffset(startLocal).ToUniversalTime();
        End = new DateTimeOffset(endLocal).ToUniversalTime();
    }

    private void ApplySyncshell(PostingTemplate template)
    {
        AttachGroup = template.AttachGroup;
        AttachTempGroup = template.AttachGroup && template.AttachTempGroup;
        SelectedOwnedGroupGid = template.AttachGroup && !template.AttachTempGroup ? template.OwnedGroupGid : null;
        TempGroupPassword = template.AttachGroup && template.AttachTempGroup
            ? template.TempGroupPassword ?? string.Empty
            : string.Empty;
    }

    private static void ApplyLocation(PostingFormState state, PostingLocationDto? loc)
    {
        if (loc is null)
        {
            state.LocationKind = PostingLocationKind.None;
            return;
        }

        switch (loc.Type)
        {
            case 0:
                state.LocationKind = PostingLocationKind.House;
                state.HouseLocked = loc.IsHouseLocked;
                state.HouseDistrict = ProfileHousingAddress.GetDistrict(loc.TerritoryId);
                state.HouseWard = Math.Clamp((int)Math.Max(1u, loc.WardId), 1, 30);
                if (loc.HouseId == 100)
                {
                    state.HouseKind = PostingHouseKind.Apartment;
                    state.HouseRoom = Math.Max(1, (int)loc.RoomId);
                    state.ApartmentSubdivision = loc.Division == 2 || loc.IsSubDivision;
                }
                else
                {
                    state.HouseKind = PostingHouseKind.Plot;
                    state.HousePlot = Math.Clamp((int)loc.PlotId, 1, 60);
                }
                break;
            case 1:
                state.LocationKind = PostingLocationKind.Aetheryte;
                state.AetheryteId = loc.AetheryteId;
                state.LocationInstanceId = loc.InstanceId == 0 ? 1u : loc.InstanceId;
                break;
            case 2:
                state.LocationKind = PostingLocationKind.Custom;
                state.LocationCustomString = loc.CustomString ?? string.Empty;
                break;
            default:
                state.LocationKind = PostingLocationKind.None;
                break;
        }
    }

    public PostingLocationDto? BuildLocation()
    {
        switch (LocationKind)
        {
            case PostingLocationKind.None:
                return null;
            case PostingLocationKind.House:
                return BuildHouseLocation();
            case PostingLocationKind.Aetheryte:
                if (AetheryteId == 0) return null;
                return new PostingLocationDto
                {
                    Type = 1,
                    AetheryteId = AetheryteId,
                    InstanceId = LocationInstanceId,
                };
            case PostingLocationKind.Custom:
                if (string.IsNullOrWhiteSpace(LocationCustomString)) return null;
                return new PostingLocationDto
                {
                    Type = 2,
                    CustomString = LocationCustomString.Trim(),
                };
            default:
                return null;
        }
    }

    private PostingLocationDto BuildHouseLocation()
    {
        var territory = ProfileHousingAddress.GetTerritoryId(HouseDistrict);
        var ward = (uint)Math.Clamp(HouseWard, 1, 30);

        if (HouseKind == PostingHouseKind.Apartment)
        {
            return new PostingLocationDto
            {
                Type = 0,
                TerritoryId = territory,
                WardId = ward,
                HouseId = 100,
                RoomId = (uint)Math.Max(1, HouseRoom),
                Division = ApartmentSubdivision ? 2u : 1u,
                IsSubDivision = ApartmentSubdivision,
                IsHouseLocked = HouseLocked,
            };
        }

        var plot = (uint)Math.Clamp(HousePlot, 1, 60);
        var sub = plot > 30;
        return new PostingLocationDto
        {
            Type = 0,
            TerritoryId = territory,
            WardId = ward,
            PlotId = plot,
            Division = sub ? 2u : 1u,
            IsSubDivision = sub,
            IsHouseLocked = HouseLocked,
        };
    }

    public static string? EncodeImage(byte[]? bytes)
    {
        if (bytes is { Length: > 0 })
            return Convert.ToBase64String(bytes);
        return null;
    }
}
