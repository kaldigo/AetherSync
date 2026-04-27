using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> normalized pair ingress update that is hedl at the transport boundary </summary>
internal readonly record struct PairReceivedUpdate(
    UserData User,
    PairInboundUpdateType UpdateType,
    PairInboundDeltaHint[] DeltaHints,
    CharacterData? FullCharacterData = null,
    PairVisualDeltaDto? VisualPayload = null,
    PairModDeltaDto? ModPayload = null,
    bool HasManipulationUpdate = false,
    string ManipulationData = "")
{
    public static PairReceivedUpdate FromFullCharacterData(OnlineUserCharaDataDto dto)
        => new(dto.User, PairInboundUpdateType.Full, Array.Empty<PairInboundDeltaHint>(), FullCharacterData: dto.CharaData);

    public static PairReceivedUpdate FromVisualBatch(PairInboundDto<PairVisualDeltaDto> dto)
        => new(dto.User, PairInboundUpdateType.VisualBatch, BuildVisualDeltaHints(dto.Payload), VisualPayload: dto.Payload);

    public static PairReceivedUpdate FromVisualSingle(PairInboundDto<PairVisualDeltaDto> dto)
        => new(dto.User, PairInboundUpdateType.VisualSingle, BuildVisualDeltaHints(dto.Payload), VisualPayload: dto.Payload);

    public static PairReceivedUpdate FromMod(OnlineUserModDataDto dto)
    {
        var hasManipulationUpdate = dto.HasManipulationUpdate;
        return new PairReceivedUpdate(
            dto.User,
            PairInboundUpdateType.Mods,
            BuildModDeltaHints(dto),
            ModPayload: dto.ModData,
            HasManipulationUpdate: hasManipulationUpdate,
            ManipulationData: dto.ManipulationData);
    }

    private static PairInboundDeltaHint[] BuildVisualDeltaHints(PairVisualDeltaDto visualData)
    {
        if (visualData.Entries is not { Count: > 0 })
        {
            return Array.Empty<PairInboundDeltaHint>();
        }

        var hints = new List<PairInboundDeltaHint>(visualData.Entries.Count);
        var seen = new HashSet<PairInboundDeltaHint>();
        foreach (var entry in visualData.Entries)
        {
            if (!entry.Type.IsSingleVisualType())
            {
                continue;
            }

            var hint = new PairInboundDeltaHint(entry.TargetObject, entry.Type);
            if (seen.Add(hint))
            {
                hints.Add(hint);
            }
        }

        return hints.Count == 0 ? Array.Empty<PairInboundDeltaHint>() : [.. hints];
    }

    private static PairInboundDeltaHint[] BuildModDeltaHints(OnlineUserModDataDto modData)
    {
        var hints = new List<PairInboundDeltaHint>(modData.ModData.FileReplacements.Count + (modData.HasManipulationUpdate ? 1 : 0));
        foreach (var objectKind in modData.ModData.FileReplacements.Keys)
        {
            hints.Add(new PairInboundDeltaHint(objectKind, PairChangeType.ModdedPaths));
        }

        if (modData.HasManipulationUpdate)
        {
            hints.Add(PairChangeTypeRules.CreateHint(PairChangeType.Manipulation, ObjectKind.Player));
        }

        return hints.Count == 0 ? Array.Empty<PairInboundDeltaHint>() : [.. hints];
    }
}
