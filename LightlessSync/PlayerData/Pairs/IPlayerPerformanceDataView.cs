using LightlessSync.API.Data;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> narrow file replacement view used by performance checks </summary>
internal interface IPlayerPerformanceDataView
{
    string? ReplacementSetCacheKey { get; }
    bool TryGetFileReplacements(ObjectKind objectKind, out IReadOnlyList<FileReplacementData>? replacements);
}
