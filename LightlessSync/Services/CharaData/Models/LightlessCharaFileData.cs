using System.Text;
using System.Text.Json;

namespace LightlessSync.Services.CharaData.Models;

public record LightlessCharaFileData
{
    public string Description { get; set; } = string.Empty;
    public string GlamourerData { get; set; } = string.Empty;
    public string CustomizePlusData { get; set; } = string.Empty;
    public string ManipulationData { get; set; } = string.Empty;
    public List<FileData> Files { get; set; } = [];
    public List<FileSwap> FileSwaps { get; set; } = [];

    public LightlessCharaFileData() { }
    internal LightlessCharaFileData(string description, CharaDataAppearance appearance,
        IReadOnlyDictionary<string, McdfSourceFile> sourceFiles)
    {
        Description = description;
        GlamourerData = appearance.GlamourerData;
        CustomizePlusData = appearance.CustomizeData;
        ManipulationData = appearance.ManipulationData;
        foreach (var file in appearance.Files.GroupBy(static entry => entry.HashOrFileSwap, StringComparer.Ordinal))
        {
            if (!sourceFiles.TryGetValue(file.Key, out var sourceFile))
                throw new FileNotFoundException($"Character file {file.Key} was not found in the local cache.");
            Files.Add(new FileData(file.Select(static entry => entry.GamePath).ToArray(),
                checked((int)new FileInfo(sourceFile.Path).Length), file.Key));
        }

        foreach (var swap in appearance.Swaps.GroupBy(static entry => entry.HashOrFileSwap, StringComparer.Ordinal))
        {
            FileSwaps.Add(new FileSwap(swap.Select(static entry => entry.GamePath).ToArray(), swap.Key));
        }
    }

    public byte[] ToByteArray()
    {
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this));
    }

    public static LightlessCharaFileData FromByteArray(byte[] data)
    {
        return JsonSerializer.Deserialize<LightlessCharaFileData>(Encoding.UTF8.GetString(data))!;
    }

    public record FileSwap(IEnumerable<string> GamePaths, string FileSwapPath);

    public record FileData(IEnumerable<string> GamePaths, int Length, string Hash);
}