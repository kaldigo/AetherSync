using LightlessSync.API.Dto.Files;

namespace LightlessSync.WebAPI.Files.Models;

public class DownloadFileTransfer : FileTransfer
{
    public DownloadFileTransfer(DownloadFileDto dto) : base(dto)
    {
    }

    public override bool CanBeTransferred => Dto.FileExists && !Dto.IsForbidden && Dto.Size > 0;
    public Uri DownloadUri => new(Dto.Url);
    public override long Total
    {
        set
        {
            // nothing to set
        }
        get => Dto.Size;
    }
    public string? DirectDownloadUrl => ((DownloadFileDto)TransferDto).CDNDownloadUrl;
    public IReadOnlyList<string> HasFileDirectUrls => Dto.HasFileDirectUrls;
    public IReadOnlyList<string> PullThroughDirectUrls => Dto.PullThroughDirectUrls;
    public IReadOnlyList<string> QueueRouteHashes => Dto.QueueRouteHashes;
    public IReadOnlyList<DownloadFileDerivedDto> DerivedFiles => Dto.DerivedFiles ?? [];

    public long TotalRaw => Dto.RawSize;
    private DownloadFileDto Dto => (DownloadFileDto)TransferDto;

    public void SetDirectUrl(string directUrl)
    {
        Dto.CDNDownloadUrl = directUrl ?? string.Empty;
    }

    public void UpdateFromDto(DownloadFileDto dto)
    {
        if (dto == null) throw new ArgumentNullException(nameof(dto));

        Dto.FileExists = dto.FileExists;
        Dto.Hash = dto.Hash;
        Dto.CDNDownloadUrl = dto.CDNDownloadUrl;
        Dto.HasFileDirectUrls = dto.HasFileDirectUrls ?? new List<string>();
        Dto.PullThroughDirectUrls = dto.PullThroughDirectUrls ?? new List<string>();
        Dto.QueueRouteHashes = dto.QueueRouteHashes ?? new List<string>();
        Dto.DerivedFiles = CloneDerivedFiles(dto.DerivedFiles);
        Dto.Size = dto.Size;
        Dto.IsForbidden = dto.IsForbidden;
        Dto.ForbiddenBy = dto.ForbiddenBy;
        Dto.RawSize = dto.RawSize;
    }

    public DownloadFileDerivedDto? FindDerivedFile(string kind, string profile)
    {
        var normalizedProfile = NormalizeProfile(profile);
        foreach (var derived in DerivedFiles)
        {
            if (!string.Equals(derived.Kind, kind, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(NormalizeProfile(derived.Profile), normalizedProfile, StringComparison.OrdinalIgnoreCase))
            {
                return derived;
            }
        }

        return null;
    }

    private static string NormalizeProfile(string? profile)
        => string.IsNullOrWhiteSpace(profile) ? string.Empty : profile.Trim();

    internal static List<DownloadFileDerivedDto> CloneDerivedFiles(IEnumerable<DownloadFileDerivedDto>? derivedFiles)
    {
        if (derivedFiles is null)
        {
            return new List<DownloadFileDerivedDto>();
        }

        var cloned = new List<DownloadFileDerivedDto>();
        foreach (var derived in derivedFiles)
        {
            cloned.Add(derived with
            {
                DirectUrls = derived.DirectUrls is null ? new List<string>() : [.. derived.DirectUrls]
            });
        }

        return cloned;
    }
}