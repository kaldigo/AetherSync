using LightlessSync.API.Dto.Files;

namespace LightlessSync.WebAPI.Files.Models;

public class DownloadFileTransfer : FileTransfer
{
    public DownloadFileTransfer(DownloadFileDto dto) : this(dto, null)
    {
    }

    internal DownloadFileTransfer(DownloadFileDto dto, DownloadRoutingContext? routing) : base(CloneDto(dto))
    {
        Routing = routing;
    }

    internal DownloadRoutingContext? Routing { get; private set; }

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

    public void UpdateFromDto(DownloadFileDto dto) => UpdateFromDto(dto, null);

    internal void UpdateFromDto(DownloadFileDto dto, DownloadRoutingContext? routing)
    {
        TransferDto = CloneDto(dto);
        Routing = routing;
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

    internal static DownloadFileDto CloneDto(DownloadFileDto dto)
    {
        return dto with
        {
            HasFileDirectUrls = dto.HasFileDirectUrls is null ? [] : [.. dto.HasFileDirectUrls],
            PullThroughDirectUrls = dto.PullThroughDirectUrls is null ? [] : [.. dto.PullThroughDirectUrls],
            QueueRouteHashes = dto.QueueRouteHashes is null ? [] : [.. dto.QueueRouteHashes],
            DerivedFiles = CloneDerivedFiles(dto.DerivedFiles),
        };
    }

    private static List<DownloadFileDerivedDto>? CloneDerivedFiles(List<DownloadFileDerivedDto>? derivedFiles)
    {
        if (derivedFiles is null)
        {
            return null;
        }

        List<DownloadFileDerivedDto> cloned = new(derivedFiles.Count);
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
