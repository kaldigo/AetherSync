using Dalamud.Plugin.Services;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightlessSync.Objects.Api;

/// <summary> imports and exports saved object layouts as json files </summary>
internal interface IObjectLayoutFileService
{
    /// <summary> writes one saved layout to a json file </summary>
    /// <param name="layout">The saved layout snapshot to export.</param>
    /// <param name="path">The destination file path.</param>
    /// <returns>The export result.</returns>
    ObjectLayoutFileExportResult ExportLayout(ObjectLayoutSnapshot? layout, string? path);

    /// <summary> imports one supported json layout file into local layout storage </summary>
    /// <param name="path">The source file path.</param>
    /// <param name="importKind">Optional explicit import format to require.</param>
    /// <returns>The import result.</returns>
    ObjectLayoutFileImportResult ImportLayout(string? path, ObjectLayoutFileImportKind? importKind = null);
}

internal readonly record struct ObjectLayoutFileExportResult(bool Success, string Message);

internal readonly record struct ObjectLayoutFileImportResult(bool Success, ObjectLayoutSnapshot? Layout, string Message);

internal enum ObjectLayoutFileImportKind
{
    ObjectLayout,
    MakePlaceLayout,
}

internal sealed record ObjectLayoutImportPayload(
    string Name,
    IReadOnlyList<ObjectSnapshot> Snapshots,
    IReadOnlyList<string> Folders,
    IReadOnlyDictionary<string, string> FolderColors,
    string SuccessMessage);

internal sealed class ObjectLayoutFileService(
    ILogger<ObjectLayoutFileService> logger,
    IObjectLayoutManager layoutManager,
    IObjectContextService contextService,
    IDataManager gameData,
    ObjectMakePlaceImportMapper makePlaceImportMapper) : IObjectLayoutFileService
{
    private delegate bool ImportPayloadParser(string json, string path, out ObjectLayoutImportPayload payload, out string errorMessage);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new JsonStringEnumConverter(),
        },
    };

    public ObjectLayoutFileExportResult ExportLayout(ObjectLayoutSnapshot? layout, string? path)
    {
        if (layout is null)
        {
            return ExportFailure("No layout is selected to export.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ExportFailure("No export file path was selected.");
        }

        try
        {
            EnsureFileDirectory(path);
            File.WriteAllText(path, JsonSerializer.Serialize(BuildObjectLayoutDocument(layout), JsonOptions));
            return ExportSuccess();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to export object layout {LayoutId} to {Path}", layout.Id, path);
            return ExportFailure("Failed to export the layout file.");
        }
    }

    public ObjectLayoutFileImportResult ImportLayout(string? path, ObjectLayoutFileImportKind? importKind = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ImportFailure("No layout file was selected.");
        }

        try
        {
            if (!File.Exists(path))
            {
                return ImportFailure("The selected layout file no longer exists.");
            }

            if (!TryBuildImportPayload(path, importKind, out var payload, out var errorMessage))
            {
                return ImportFailure(errorMessage);
            }

            return CreateImportedLayout(payload);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to parse object layout file {Path}", path);
            return ImportFailure("The selected layout file is not valid json for a supported layout format.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to import object layout file {Path}", path);
            return ImportFailure("Failed to import the selected layout file.");
        }
    }

    private bool TryBuildImportPayload(
        string path,
        ObjectLayoutFileImportKind? importKind,
        out ObjectLayoutImportPayload payload,
        out string errorMessage)
    {
        payload = null!;

        var json = File.ReadAllText(path);
        using var rootDocument = JsonDocument.Parse(json);
        var root = rootDocument.RootElement;
        if (!TryResolveImportParser(root, importKind, out var parser, out errorMessage))
        {
            return false;
        }

        return parser(json, path, out payload, out errorMessage);
    }

    private bool TryParseObjectLayoutImportPayload(string json, string path, out ObjectLayoutImportPayload payload, out string errorMessage)
    {
        payload = null!;

        if (!TryDeserializeDocument(json, "The selected layout file is empty or invalid.", out ObjectLayoutFileDocument? document, out errorMessage))
        {
            return false;
        }

        if (document!.FormatVersion != ObjectLayoutFileDocument.CurrentFormatVersion)
        {
            errorMessage = $"Unsupported layout file version: {document.FormatVersion}.";
            return false;
        }

        if (!ObjectApiMapper.TryToDetachedSnapshots(document.Objects, out var snapshots))
        {
            errorMessage = "The selected layout file contains invalid object data.";
            return false;
        }

        payload = new ObjectLayoutImportPayload(
            ObjectLayoutFileUtility.ResolveImportedLayoutName(document.Name, path),
            snapshots,
            document.Folders,
            document.FolderColors,
            string.Empty);
        errorMessage = string.Empty;
        return true;
    }

    private bool TryParseMakePlaceImportPayload(string json, string path, out ObjectLayoutImportPayload payload, out string errorMessage)
    {
        payload = null!;

        if (!TryDeserializeDocument(json, "The selected MakePlace layout file is empty or invalid.", out ObjectMakePlaceLayoutDocument? document, out errorMessage))
        {
            return false;
        }

        var currentContext = contextService.GetCurrentCreationContext();
        if (!ObjectHousingTerritoryUtility.TryResolveIndoorHouseSize(gameData, currentContext.TerritoryId, out var currentHouseSize))
        {
            errorMessage = "MakePlace furniture import currently requires standing in an indoor housing territory.";
            return false;
        }

        return makePlaceImportMapper.TryBuildImportPayload(document!, path, currentContext, currentHouseSize, out payload, out errorMessage);
    }

    private ObjectLayoutFileImportResult CreateImportedLayout(ObjectLayoutImportPayload payload)
    {
        var createdLayout = layoutManager.CreateLayout(payload.Name);
        if (!TryApplyImportedLayoutContent(createdLayout.Id, payload))
        {
            DeleteImportedLayout(createdLayout.Id);
            return ImportFailure("Failed to import the selected layout file.");
        }

        if (!layoutManager.TryGetLayout(createdLayout.Id, out var layout))
        {
            DeleteImportedLayout(createdLayout.Id);
            return ImportFailure("The imported layout could not be resolved after import.");
        }

        return ImportSuccess(layout, payload.SuccessMessage);
    }

    private bool TryResolveImportParser(
        JsonElement root,
        ObjectLayoutFileImportKind? importKind,
        out ImportPayloadParser parser,
        out string errorMessage)
    {
        var looksLikeObjectLayout = ObjectLayoutFileUtility.LooksLikeObjectLayout(root);
        var looksLikeMakePlaceLayout = ObjectLayoutFileUtility.LooksLikeMakePlaceLayout(root);

        if (importKind == ObjectLayoutFileImportKind.ObjectLayout)
        {
            if (!looksLikeObjectLayout)
            {
                parser = null!;
                errorMessage = "The selected file is not a supported object layout json file.";
                return false;
            }

            parser = TryParseObjectLayoutImportPayload;
            errorMessage = string.Empty;
            return true;
        }

        if (importKind == ObjectLayoutFileImportKind.MakePlaceLayout)
        {
            if (!looksLikeMakePlaceLayout)
            {
                parser = null!;
                errorMessage = "The selected file is not a supported MakePlace layout json file.";
                return false;
            }

            parser = TryParseMakePlaceImportPayload;
            errorMessage = string.Empty;
            return true;
        }

        if (looksLikeObjectLayout)
        {
            parser = TryParseObjectLayoutImportPayload;
            errorMessage = string.Empty;
            return true;
        }

        if (looksLikeMakePlaceLayout)
        {
            parser = TryParseMakePlaceImportPayload;
            errorMessage = string.Empty;
            return true;
        }

        parser = null!;
        errorMessage = "The selected json file is not a supported object layout or MakePlace layout format.";
        return false;
    }

    private static bool TryDeserializeDocument<TDocument>(
        string json,
        string invalidMessage,
        out TDocument? document,
        out string errorMessage)
        where TDocument : class
    {
        document = JsonSerializer.Deserialize<TDocument>(json, JsonOptions);
        if (document is not null)
        {
            errorMessage = string.Empty;
            return true;
        }

        errorMessage = invalidMessage;
        return false;
    }

    private bool TryApplyImportedLayoutContent(Guid layoutId, ObjectLayoutImportPayload payload)
        => layoutManager.TryReplaceLayoutObjects(layoutId, payload.Snapshots)
           && layoutManager.TryReplaceLayoutFolders(layoutId, payload.Folders)
           && layoutManager.TryReplaceLayoutFolderColors(layoutId, payload.FolderColors);

    private static void EnsureFileDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static ObjectLayoutFileDocument BuildObjectLayoutDocument(ObjectLayoutSnapshot layout)
        => new()
        {
            FormatVersion = ObjectLayoutFileDocument.CurrentFormatVersion,
            Name = layout.Name,
            ExportedAtUtc = DateTime.UtcNow,
            CreatedAtUtc = layout.CreatedAtUtc,
            UpdatedAtUtc = layout.UpdatedAtUtc,
            Objects = layout.Objects.Select(ObjectApiMapper.ToDto).ToList(),
            Folders = [.. ObjectFolderUtility.OrderFolders(layout.Folders)],
            FolderColors = new Dictionary<string, string>(
                ObjectFolderUtility.OrderFolderColorMap(layout.FolderColors, layout.Folders),
                StringComparer.OrdinalIgnoreCase),
        };

    private void DeleteImportedLayout(Guid layoutId)
        => layoutManager.TryDeleteLayout(layoutId);

    private static ObjectLayoutFileExportResult ExportSuccess()
        => new(true, string.Empty);

    private static ObjectLayoutFileExportResult ExportFailure(string message)
        => new(false, message);

    private static ObjectLayoutFileImportResult ImportSuccess(ObjectLayoutSnapshot layout, string message)
        => new(true, layout, message);

    private static ObjectLayoutFileImportResult ImportFailure(string message)
        => new(false, null, message);
}
