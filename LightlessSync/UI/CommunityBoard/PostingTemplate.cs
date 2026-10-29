using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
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

    internal static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "posting-template";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (clean.Length > 60) clean = clean[..60].TrimEnd();
        return string.IsNullOrWhiteSpace(clean) ? "posting-template" : clean;
    }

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
        PostingImageInput image = string.IsNullOrEmpty(template.ImageFileName) ? default
            : await ReadImageInputAsync(Path.Combine(folder, template.ImageFileName), 512, 512).ConfigureAwait(false);
        PostingImageInput banner = string.IsNullOrEmpty(template.BannerFileName) ? default
            : await ReadImageInputAsync(Path.Combine(folder, template.BannerFileName), 840, 260).ConfigureAwait(false);
        return new PostingTemplateLoadResult(template, image, banner);
    }

    internal static async Task<byte[]?> ReadImageAsync(string filePath, int maxWidth, int maxHeight)
        => (await ReadImageInputAsync(filePath, maxWidth, maxHeight).ConfigureAwait(false)).Bytes;

    private static async Task<PostingImageInput> ReadImageInputAsync(string filePath, int maxWidth, int maxHeight)
    {
        try
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > 2000 * 1024)
                return new(PostingImageStatus.Invalid, null);

            byte[] bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            await stream.ReadExactlyAsync(bytes).ConfigureAwait(false);
            return IsImageValid(bytes, maxWidth, maxHeight)
                ? new(PostingImageStatus.Ready, bytes) : new(PostingImageStatus.Invalid, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(PostingImageStatus.Invalid, null);
        }
    }

    private static bool IsImageValid(byte[] bytes, int maxWidth, int maxHeight)
    {
        if (bytes is null || bytes.Length == 0) return false;
        if (bytes.Length > 2000 * 1024) return false;

        try
        {
            var info = Image.Identify(bytes);
            if (info.Width > maxWidth || info.Height > maxHeight) return false;
            using var image = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, bytes);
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

internal enum PostingImageStatus
{
    Missing,
    Invalid,
    Ready,
}

internal readonly record struct PostingImageInput(PostingImageStatus Status, byte[]? Bytes);

internal sealed record PostingTemplateLoadResult(
    PostingTemplate Template,
    PostingImageInput Image,
    PostingImageInput Banner);
