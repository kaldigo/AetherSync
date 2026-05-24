using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightlessSync.UI.CommunityBoard;

internal sealed class PostingTemplate
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsNSFW { get; set; }
    public int[] Tags { get; set; } = Array.Empty<int>();
    public World? World { get; set; }
    public PostingLocationDto? Location { get; set; }
    public string? ImageFileName { get; set; }
    public string? BannerFileName { get; set; }

    public TimeSpan? StartTimeOfDay { get; set; }
    public TimeSpan? EndTimeOfDay { get; set; }

    public bool AttachGroup { get; set; }
    public bool AttachTempGroup { get; set; }
    public string? OwnedGroupGid { get; set; }
    public string? TempGroupPassword { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static PostingTemplate FromFormState(PostingFormState state)
    {
        return new PostingTemplate
        {
            Title = state.Title,
            Description = state.Description,
            IsNSFW = state.IsNSFW,
            Tags = state.SelectedTagIds.ToArray(),
            World = state.SelectedWorld,
            Location = state.BuildLocation(),
            StartTimeOfDay = state.Start.ToLocalTime().TimeOfDay,
            EndTimeOfDay = state.End.ToLocalTime().TimeOfDay,
            AttachGroup = state.AttachGroup,
            AttachTempGroup = state.AttachGroup && state.AttachTempGroup,
            OwnedGroupGid = state.AttachGroup && !state.AttachTempGroup ? state.SelectedOwnedGroupGid : null,
            TempGroupPassword = state.AttachGroup && state.AttachTempGroup && !string.IsNullOrEmpty(state.TempGroupPassword)
                ? state.TempGroupPassword : null,
        };
    }

    public static PostingTemplate FromPosting(PostingDto posting)
    {
        return new PostingTemplate
        {
            Title = posting.Title,
            Description = posting.Description,
            IsNSFW = posting.IsNSFW,
            Tags = posting.Tags ?? Array.Empty<int>(),
            World = posting.ServerId,
            Location = posting.Location,
            StartTimeOfDay = posting.StartTime.ToLocalTime().TimeOfDay,
            EndTimeOfDay = posting.EndTime.ToLocalTime().TimeOfDay,
            AttachGroup = posting.HasTempGroup || !string.IsNullOrEmpty(posting.GroupGID),
            AttachTempGroup = posting.HasTempGroup,
            OwnedGroupGid = posting.HasTempGroup ? null : posting.GroupGID,
            TempGroupPassword = posting.HasTempGroup ? posting.TempGroupPW : null,
        };
    }

    public static async Task SaveAsync(string filePath, PostingTemplate template,
        byte[]? imageBytes, byte[]? bannerBytes)
    {
        var folder = Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(folder)) folder = ".";
        Directory.CreateDirectory(folder);

        var baseName = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "posting-template";

        template.ImageFileName = null;
        template.BannerFileName = null;

        if (imageBytes is { Length: > 0 })
        {
            var ext = DetectExtension(imageBytes);
            var name = $"{baseName}-image.{ext}";
            await File.WriteAllBytesAsync(Path.Combine(folder, name), imageBytes).ConfigureAwait(false);
            template.ImageFileName = name;
        }

        if (bannerBytes is { Length: > 0 })
        {
            var ext = DetectExtension(bannerBytes);
            var name = $"{baseName}-banner.{ext}";
            await File.WriteAllBytesAsync(Path.Combine(folder, name), bannerBytes).ConfigureAwait(false);
            template.BannerFileName = name;
        }

        var json = JsonSerializer.Serialize(template, JsonOptions);
        await File.WriteAllTextAsync(filePath, json).ConfigureAwait(false);
    }

    public static async Task<PostingTemplateLoadResult?> LoadAsync(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        PostingTemplate? template;
        try
        {
            var json = await File.ReadAllTextAsync(filePath).ConfigureAwait(false);
            template = JsonSerializer.Deserialize<PostingTemplate>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
        if (template is null) return null;

        var folder = Path.GetDirectoryName(filePath) ?? string.Empty;
        byte[]? img = null, banner = null;

        if (!string.IsNullOrEmpty(template.ImageFileName))
        {
            var imgPath = Path.Combine(folder, template.ImageFileName);
            if (File.Exists(imgPath))
            {
                try { img = await File.ReadAllBytesAsync(imgPath).ConfigureAwait(false); }
                catch { img = null; }
            }
        }

        if (!string.IsNullOrEmpty(template.BannerFileName))
        {
            var bannerPath = Path.Combine(folder, template.BannerFileName);
            if (File.Exists(bannerPath))
            {
                try { banner = await File.ReadAllBytesAsync(bannerPath).ConfigureAwait(false); }
                catch { banner = null; }
            }
        }

        return new PostingTemplateLoadResult(template, img, banner);
    }

    public static async Task<bool> ValidateImageBytesAsync(byte[] bytes, int maxWidth, int maxHeight)
    {
        if (bytes is null || bytes.Length == 0) return false;
        if (bytes.Length > 2000 * 1024) return false;

        var stream = new MemoryStream(bytes);
        await using (stream.ConfigureAwait(false))
        {
            var format = await Image.DetectFormatAsync(stream).ConfigureAwait(false);
            if (format is null) return false;
        }

        try
        {
            using var image = Image.Load<Rgba32>(bytes);
            if (image.Width > maxWidth || image.Height > maxHeight) return false;
        }
        catch
        {
            return false;
        }
        return true;
    }

    private static string DetectExtension(byte[] bytes)
    {
        try
        {
            var format = Image.DetectFormat(bytes);
            var ext = format?.FileExtensions?.FirstOrDefault();
            return string.IsNullOrEmpty(ext) ? "png" : ext;
        }
        catch
        {
            return "png";
        }
    }
}

internal sealed record PostingTemplateLoadResult(
    PostingTemplate Template,
    byte[]? ImageBytes,
    byte[]? BannerBytes);
