using Dalamud.Plugin.Services;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using LightlessSync.Services;

namespace LightlessSync.Objects.Runtime;

/// <summary>
/// Resolves the current object creation context and active location scope on the framework thread.
/// </summary>
internal interface IObjectContextService
{
    /// <summary>
    /// Gets the current creation context for new local objects.
    /// </summary>
    /// <returns>The current object creation context.</returns>
    ObjectCreationContext GetCurrentCreationContext();

    /// <summary>
    /// Gets the current location scope used for object activation.
    /// </summary>
    /// <returns>The current location scope.</returns>
    ObjectLocationScope GetCurrentLocationScope();
}

internal sealed class ObjectContextService : IObjectContextService
{
    private readonly IFramework _framework;
    private readonly DalamudUtilService _dalamudUtilService;

    public ObjectContextService(IFramework framework, DalamudUtilService dalamudUtilService)
    {
        _framework = framework;
        _dalamudUtilService = dalamudUtilService;
    }

    public ObjectCreationContext GetCurrentCreationContext()
        => ObjectFrameworkUtility.RunOnFrameworkThread(_framework, BuildCurrentCreationContext);

    public ObjectLocationScope GetCurrentLocationScope()
        => ObjectFrameworkUtility.RunOnFrameworkThread(_framework, BuildCurrentLocationScope);

    private ObjectLocationScope BuildCurrentLocationScope()
    {
        var location = _dalamudUtilService.GetMapData();
        return new ObjectLocationScope(
            (ushort)location.ServerId,
            location.TerritoryId,
            location.DivisionId,
            location.WardId,
            location.HouseId,
            location.RoomId);
    }

    private ObjectCreationContext BuildCurrentCreationContext()
    {
        var locationScope = BuildCurrentLocationScope();
        var worldId = locationScope.WorldId;
        var territoryId = locationScope.TerritoryId;

        var worldName = worldId != 0
                        && _dalamudUtilService.WorldData.Value.TryGetValue(worldId, out var resolvedWorldName)
            ? resolvedWorldName
            : string.Empty;
        ObjectTerritoryMetadata territoryMetadata = ObjectTerritoryMetadataUtility.BuildForTerritoryId(territoryId, _dalamudUtilService);

        return new ObjectCreationContext
        {
            WorldId = worldId,
            WorldName = worldName,
            TerritoryId = territoryId,
            TerritoryName = territoryMetadata.TerritoryName,
            DivisionId = locationScope.DivisionId,
            WardId = locationScope.WardId,
            HouseId = locationScope.HouseId,
            RoomId = locationScope.RoomId,
        };
    }
}
