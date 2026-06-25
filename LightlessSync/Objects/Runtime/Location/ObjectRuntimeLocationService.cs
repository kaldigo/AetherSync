using Dalamud.Plugin.Services;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using LightlessSync.Services;

namespace LightlessSync.Objects.Runtime;

/// <summary>
/// Resolves the current Intoner objects runtime location and optional housing context on the framework thread.
/// </summary>
internal interface IObjectRuntimeLocationService
{
    /// <summary>
    /// Gets the full current location context for Intoner objcts runtime consumers.
    /// </summary>
    /// <returns>The current runtime location context.</returns>
    ObjectRuntimeLocationContext GetCurrentContext();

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

    /// <summary>
    /// Resolves the current housing placement context for the selected housing policy target.
    /// </summary>
    /// <param name="targetState">The selected housing mode state.</param>
    /// <returns>The current housing placement context.</returns>
    HousingPlacementContext ResolveHousingPlacementContext(ObjectHousingModeState targetState);
}

internal sealed class ObjectRuntimeLocationService(
    IFramework framework,
    DalamudUtilService dalamudUtilService,
    ObjectHousingRuntimeContextResolver housingContextResolver) : IObjectRuntimeLocationService
{
    public ObjectRuntimeLocationContext GetCurrentContext()
        => ObjectFrameworkUtility.RunOnFrameworkThread(framework, BuildCurrentContext);

    public ObjectCreationContext GetCurrentCreationContext()
        => ObjectFrameworkUtility.RunOnFrameworkThread(framework, BuildCurrentCreationContext);

    public ObjectLocationScope GetCurrentLocationScope()
        => ObjectFrameworkUtility.RunOnFrameworkThread(framework, BuildCurrentLocationScope);

    public HousingPlacementContext ResolveHousingPlacementContext(ObjectHousingModeState targetState)
        => ObjectFrameworkUtility.RunOnFrameworkThread(
            framework,
            () => housingContextResolver.Resolve(BuildCurrentLocationScope().TerritoryId).ToPlacementContext(targetState));

    private ObjectRuntimeLocationContext BuildCurrentContext()
    {
        ObjectLocationScope scope = BuildCurrentLocationScope();
        ObjectTerritoryMetadata territory = BuildTerritoryMetadata(scope.TerritoryId);
        return new ObjectRuntimeLocationContext(
            scope,
            BuildCreationContext(scope, territory),
            territory,
            housingContextResolver.Resolve(scope.TerritoryId));
    }

    private ObjectCreationContext BuildCurrentCreationContext()
    {
        ObjectLocationScope scope = BuildCurrentLocationScope();
        return BuildCreationContext(scope, BuildTerritoryMetadata(scope.TerritoryId));
    }

    private ObjectLocationScope BuildCurrentLocationScope()
    {
        LocationInfo location = dalamudUtilService.GetMapData();
        return new ObjectLocationScope(
            (ushort)location.ServerId,
            location.TerritoryId,
            location.DivisionId,
            location.WardId,
            location.HouseId,
            location.RoomId);
    }

    private ObjectCreationContext BuildCreationContext(
        ObjectLocationScope scope,
        ObjectTerritoryMetadata territory)
    {
        string worldName = scope.WorldId != 0
                           && dalamudUtilService.WorldData.Value.TryGetValue(scope.WorldId, out string? resolvedWorldName)
            ? resolvedWorldName
            : string.Empty;

        return new ObjectCreationContext
        {
            WorldId = scope.WorldId,
            WorldName = worldName,
            TerritoryId = scope.TerritoryId,
            TerritoryName = territory.TerritoryName,
            DivisionId = scope.DivisionId,
            WardId = scope.WardId,
            HouseId = scope.HouseId,
            RoomId = scope.RoomId,
        };
    }

    private ObjectTerritoryMetadata BuildTerritoryMetadata(uint territoryId)
        => ObjectTerritoryMetadataUtility.BuildForTerritoryId(territoryId, dalamudUtilService);
}
