using LightlessSync.API.Dto.CharaData;

namespace LightlessSync.Services.CharaData.Models;

public sealed record CharaDataMetaInfoExtendedDto : CharaDataMetaInfoDto
{
    private CharaDataMetaInfoExtendedDto(CharaDataMetaInfoDto baseMeta) : base(baseMeta)
    {
        FullId = baseMeta.Uploader.UID + ":" + baseMeta.Id;
    }

    public List<PoseEntryExtended> PoseExtended { get; private set; } = [];
    public bool HasPoses => PoseExtended.Count != 0;
    public bool HasWorldData => PoseExtended.Exists(p => p.HasWorldData);
    public bool IsOwnData { get; private set; }
    public string FullId { get; private set; }

    public static Task<CharaDataMetaInfoExtendedDto> Create(CharaDataMetaInfoDto baseMeta, DalamudUtilService dalamudUtilService, bool isOwnData = false)
    {
        CharaDataMetaInfoExtendedDto newDto = new(baseMeta);
        foreach (var pose in baseMeta.PoseData)
            newDto.PoseExtended.Add(new PoseEntryExtended(pose, newDto));
        newDto.IsOwnData = isOwnData;
        if (!newDto.HasWorldData)
            return Task.FromResult(newDto);

        return Task.Run(() =>
        {
            foreach (var pose in newDto.PoseExtended)
                pose.ResolveMapData(dalamudUtilService);

            return newDto;
        });
    }
}
