namespace LightlessSync.Services.CharaData.Models;

internal sealed record HandledCharaDataEntry(ActorIdentity Actor, bool IsSelf, Guid? CustomizePlus,
    Guid PenumbraCollection, CharaDataMetaInfoExtendedDto MetaInfo, bool SpawnedByLightless)
{
    public CharaDataMetaInfoExtendedDto MetaInfo { get; set; } = MetaInfo;
}
