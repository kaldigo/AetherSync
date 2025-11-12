using LightlessSync.API.Dto.Group;
using LightlessSync.UI.Components;

namespace LightlessSync.UI.Models;

public record GroupFolder(GroupFullInfoDto GroupFullInfo, IDrawFolder GroupDrawFolder);
