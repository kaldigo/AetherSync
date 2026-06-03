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
        Dto.Size = dto.Size;
        Dto.IsForbidden = dto.IsForbidden;
        Dto.ForbiddenBy = dto.ForbiddenBy;
        Dto.RawSize = dto.RawSize;
    }
}