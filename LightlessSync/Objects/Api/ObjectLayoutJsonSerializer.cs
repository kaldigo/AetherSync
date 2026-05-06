using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Text.Json;

namespace LightlessSync.Objects.Api;

internal static class ObjectLayoutJsonSerializer
{
    public static readonly JsonSerializerOptions JsonOptions = ObjectJsonSerializerOptionsUtility.CreateStrictIndented();

    public static string SerializeLayout(ObjectLayoutSnapshot layout)
        => JsonSerializer.Serialize(BuildLayoutDocument(layout), JsonOptions);

    public static string SerializeAutosave(ObjectLayoutAutosaveDocument document)
        => JsonSerializer.Serialize(document, JsonOptions);

    public static bool TryDeserializeLayout(
        string json,
        out ObjectLayoutSnapshot layout,
        out string errorMessage)
    {
        using JsonDocument rootDocument = JsonDocument.Parse(json);
        return TryDeserializeLayout(rootDocument.RootElement, out layout, out errorMessage);
    }

    public static bool TryDeserializeLayout(
        JsonElement root,
        out ObjectLayoutSnapshot layout,
        out string errorMessage)
    {
        layout = null!;

        if (!ObjectLayoutFileUtility.LooksLikeObjectLayout(root))
        {
            errorMessage = "The selected file is not a supported object layout json file.";
            return false;
        }

        if (!TryReadFormatVersion(root, out int formatVersion))
        {
            errorMessage = "The selected layout file is missing a valid format version.";
            return false;
        }

        if (formatVersion != ObjectLayoutFileDocument.CurrentFormatVersion)
        {
            return FailUnsupportedVersion(formatVersion, out layout, out errorMessage);
        }

        if (!TryValidateLayoutDocumentRoot(root, out errorMessage))
        {
            return false;
        }

        if (!TryDeserialize(root, out ObjectLayoutFileDocument? deserializedDocument, out errorMessage))
        {
            return false;
        }

        ObjectLayoutFileDocument document = deserializedDocument!;
        if (!string.Equals(document.DocumentKind, ObjectLayoutFileDocument.DocumentKindValue, StringComparison.Ordinal))
        {
            errorMessage = "The selected json file is not an object layout document.";
            return false;
        }

        if (document.FormatVersion != ObjectLayoutFileDocument.CurrentFormatVersion)
        {
            return FailUnsupportedVersion(document.FormatVersion, out layout, out errorMessage);
        }

        if (document.Id == Guid.Empty)
        {
            errorMessage = "The selected layout file is missing a layout id.";
            return false;
        }

        if (!TryToSnapshots(document.Objects, document.Id, out List<ObjectSnapshot> snapshots))
        {
            errorMessage = "The selected layout file contains invalid object data.";
            return false;
        }

        layout = BuildLayoutSnapshot(
            document.Id,
            document.Name,
            document.CreatedAtUtc,
            document.UpdatedAtUtc,
            snapshots,
            document.Folders,
            document.FolderColors);
        errorMessage = string.Empty;
        return true;
    }

    public static ObjectLayoutAutosaveDocument BuildAutosaveDocument(
        IReadOnlyList<ObjectSnapshot> objects,
        IReadOnlyList<string> folders,
        IReadOnlyDictionary<string, string> folderColors,
        Guid? defaultLayoutId,
        string name,
        long persistentRevision,
        DateTime savedAtUtc)
    {
        IReadOnlyList<string> orderedFolders = ObjectFolderUtility.OrderFolders(
            folders.Concat(objects.Select(static snapshot => snapshot.FolderPath)));

        return new ObjectLayoutAutosaveDocument
        {
            DocumentKind = ObjectLayoutAutosaveDocument.DocumentKindValue,
            FormatVersion = ObjectLayoutAutosaveDocument.CurrentFormatVersion,
            SavedAtUtc = savedAtUtc,
            PersistentRevision = persistentRevision,
            DefaultLayoutId = defaultLayoutId,
            Name = ObjectStringUtility.TrimOrFallback(name, "Current object workspace"),
            Objects = objects.Select(BuildLayoutFileObject).ToList(),
            Folders = [.. orderedFolders],
            FolderColors = new Dictionary<string, string>(
                ObjectFolderUtility.OrderFolderColorMap(folderColors, orderedFolders),
                StringComparer.OrdinalIgnoreCase),
        };
    }

    private static ObjectLayoutFileDocument BuildLayoutDocument(ObjectLayoutSnapshot layout)
    {
        IReadOnlyList<string> folders = ObjectFolderUtility.OrderFolders(
            layout.Folders.Concat(layout.Objects.Select(static snapshot => snapshot.FolderPath)));

        return new ObjectLayoutFileDocument
        {
            DocumentKind = ObjectLayoutFileDocument.DocumentKindValue,
            FormatVersion = ObjectLayoutFileDocument.CurrentFormatVersion,
            Id = layout.Id,
            Name = layout.Name,
            ExportedAtUtc = DateTime.UtcNow,
            CreatedAtUtc = layout.CreatedAtUtc,
            UpdatedAtUtc = layout.UpdatedAtUtc,
            Objects = layout.Objects.Select(BuildLayoutFileObject).ToList(),
            Folders = [.. folders],
            FolderColors = new Dictionary<string, string>(
                ObjectFolderUtility.OrderFolderColorMap(layout.FolderColors, folders),
                StringComparer.OrdinalIgnoreCase),
        };
    }

    private static ObjectLayoutFileObject BuildLayoutFileObject(ObjectSnapshot snapshot)
        => new()
        {
            FolderPath = ObjectFolderUtility.SanitizeFolderPath(snapshot.FolderPath),
            Locked = snapshot.Locked,
            Object = ObjectApiMapper.ToDto(snapshot),
        };

    private static ObjectLayoutSnapshot BuildLayoutSnapshot(
        Guid layoutId,
        string name,
        DateTime createdAtUtc,
        DateTime updatedAtUtc,
        IReadOnlyList<ObjectSnapshot> snapshots,
        IReadOnlyList<string> folders,
        IReadOnlyDictionary<string, string> folderColors)
    {
        IReadOnlyList<string> orderedFolders = ObjectFolderUtility.OrderFolders(
            folders.Concat(snapshots.Select(static snapshot => snapshot.FolderPath)));

        return new ObjectLayoutSnapshot
        {
            Id = layoutId,
            Name = name,
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc = updatedAtUtc,
            Objects = snapshots.OrderBy(static snapshot => snapshot.CreatedAtUtc).ToList(),
            Folders = orderedFolders,
            FolderColors = new Dictionary<string, string>(
                ObjectFolderUtility.OrderFolderColorMap(folderColors, orderedFolders),
                StringComparer.OrdinalIgnoreCase),
        };
    }

    private static bool TryToSnapshots(
        IReadOnlyList<ObjectLayoutFileObject>? objects,
        Guid layoutId,
        out List<ObjectSnapshot> snapshots)
    {
        if (objects is null)
        {
            snapshots = [];
            return false;
        }

        snapshots = new List<ObjectSnapshot>(objects.Count);
        foreach (ObjectLayoutFileObject? entry in objects)
        {
            if (entry is null
                || entry.Object is null
                || !IsPersistedLayoutObject(entry.Object)
                || !ObjectApiMapper.TryToDetachedSnapshot(entry.Object, out ObjectSnapshot snapshot))
            {
                snapshots = [];
                return false;
            }

            snapshots.Add(snapshot with
            {
                LayoutId = layoutId,
                FolderPath = ObjectFolderUtility.SanitizeFolderPath(entry.FolderPath),
                Locked = entry.Locked,
            });
        }

        return true;
    }

    private static bool IsPersistedLayoutObject(WorldObject dto)
        => dto.Id != Guid.Empty && dto.CreatedAtUtc != default;

    private static bool TryReadFormatVersion(JsonElement root, out int formatVersion)
    {
        if (root.TryGetProperty(nameof(ObjectLayoutFileDocument.FormatVersion), out JsonElement value)
            && value.TryGetInt32(out formatVersion))
        {
            return true;
        }

        formatVersion = 0;
        return false;
    }

    private static bool TryValidateLayoutDocumentRoot(JsonElement root, out string errorMessage)
    {
        if (!TryReadString(root, nameof(ObjectLayoutFileDocument.DocumentKind), out _))
        {
            errorMessage = "The selected layout file is missing a valid document kind.";
            return false;
        }

        if (!TryReadGuid(root, nameof(ObjectLayoutFileDocument.Id), out Guid id) || id == Guid.Empty)
        {
            errorMessage = "The selected layout file is missing a layout id.";
            return false;
        }

        if (!TryReadString(root, nameof(ObjectLayoutFileDocument.Name), out _))
        {
            errorMessage = "The selected layout file is missing a valid layout name.";
            return false;
        }

        if (!TryReadDateTime(root, nameof(ObjectLayoutFileDocument.ExportedAtUtc), out _)
            || !TryReadDateTime(root, nameof(ObjectLayoutFileDocument.CreatedAtUtc), out _)
            || !TryReadDateTime(root, nameof(ObjectLayoutFileDocument.UpdatedAtUtc), out _))
        {
            errorMessage = "The selected layout file is missing valid layout timestamps.";
            return false;
        }

        if (!TryReadArray(root, nameof(ObjectLayoutFileDocument.Objects), out _))
        {
            errorMessage = "The selected layout file is missing a valid object list.";
            return false;
        }

        if (!TryReadArray(root, nameof(ObjectLayoutFileDocument.Folders), out _))
        {
            errorMessage = "The selected layout file is missing a valid folder list.";
            return false;
        }

        if (!TryReadObject(root, nameof(ObjectLayoutFileDocument.FolderColors), out _))
        {
            errorMessage = "The selected layout file is missing a valid folder color map.";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private static bool TryReadString(JsonElement root, string propertyName, out string value, bool allowEmpty = false)
    {
        if (root.TryGetProperty(propertyName, out JsonElement element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is string text
            && (allowEmpty || !string.IsNullOrWhiteSpace(text)))
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReadGuid(JsonElement root, string propertyName, out Guid value)
    {
        if (root.TryGetProperty(propertyName, out JsonElement element)
            && element.ValueKind == JsonValueKind.String
            && element.TryGetGuid(out value))
        {
            return true;
        }

        value = Guid.Empty;
        return false;
    }

    private static bool TryReadDateTime(JsonElement root, string propertyName, out DateTime value)
    {
        if (root.TryGetProperty(propertyName, out JsonElement element)
            && element.ValueKind == JsonValueKind.String
            && element.TryGetDateTime(out value)
            && value != default)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryReadArray(JsonElement root, string propertyName, out JsonElement value)
    {
        if (root.TryGetProperty(propertyName, out value)
            && value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryReadObject(JsonElement root, string propertyName, out JsonElement value)
    {
        if (root.TryGetProperty(propertyName, out value)
            && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryDeserialize<TDocument>(JsonElement root, out TDocument? document, out string errorMessage)
    {
        try
        {
            document = root.Deserialize<TDocument>(JsonOptions);
        }
        catch (JsonException)
        {
            document = default;
            errorMessage = "The selected layout file contains invalid object data.";
            return false;
        }

        if (document is null)
        {
            errorMessage = "The selected layout file is empty or invalid.";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private static bool FailUnsupportedVersion(int version, out ObjectLayoutSnapshot layout, out string errorMessage)
    {
        layout = null!;
        errorMessage = $"Unsupported layout file version: {version}.";
        return false;
    }
}
