using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using LightlessSync.Objects.Utils;
using LightlessSync.Services;
using System.Numerics;
using CollisionSceneWrapper = FFXIVClientStructs.FFXIV.Common.Component.BGCollision.SceneWrapper;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace LightlessSync.Objects.Runtime;

internal sealed class HousingPlacementNativeQuery(
    IFramework framework,
    DalamudUtilService dalamudUtilService)
{
    public bool TryRaycast(Vector3 rayOrigin, Vector3 rayDirection, float maxDistance, out ObjectSurfaceHit hit)
    {
        var result = ObjectFrameworkUtility.RunOnFrameworkThread(framework, () =>
        {
            return ObjectSurfaceRaycastUtility.TryRaycastSurface(rayOrigin, rayDirection, out var resolvedHit, maxDistance)
                ? (Success: true, Hit: resolvedHit)
                : (Success: false, Hit: new ObjectSurfaceHit(Vector3.Zero, Vector3.Zero));
        });

        hit = result.Hit;
        return result.Success;
    }

    public HousingPlacementStatus CheckHousingContainment(Vector3 position)
        => ObjectFrameworkUtility.RunOnFrameworkThread(framework, () => CheckHousingContainmentOnFramework(position));

    private unsafe HousingPlacementStatus CheckHousingContainmentOnFramework(Vector3 position)
    {
        LayoutWorld* layoutWorld = LayoutWorld.Instance();
        LayoutManager* activeLayout = layoutWorld != null
            ? layoutWorld->ActiveLayout
            : null;
        if (activeLayout == null || activeLayout->HousingType != 1)
        {
            return HousingPlacementStatus.Valid;
        }

        if (!TryResolveCurrentHousingBlock(out byte blockId))
        {
            return HousingPlacementStatus.Unknown;
        }

        if (ResolveCollisionSceneWrapper() == null)
        {
            return HousingPlacementStatus.Unknown;
        }

        return TryFindContainingHousingBlock(position, blockId)
            ? HousingPlacementStatus.Valid
            : HousingPlacementStatus.Invalid;
    }

    private unsafe bool TryResolveCurrentHousingBlock(out byte blockId)
    {
        blockId = 0;
        HousingManager* housingManager = HousingManager.Instance();
        if (housingManager == null)
        {
            return false;
        }

        sbyte currentPlot = housingManager->GetCurrentPlot();
        if (currentPlot != -1)
        {
            blockId = unchecked((byte)currentPlot);
            return true;
        }

        if (!dalamudUtilService.GetIsPlayerPresent())
        {
            return false;
        }

        var player = dalamudUtilService.GetPlayerCharacter();
        return player != null && TryFindContainingPlayerHousingBlock(player.Position, out blockId);
    }

    private unsafe bool TryFindContainingPlayerHousingBlock(Vector3 position, out byte blockId)
    {
        blockId = 0;
        if (!TryResolveContainingColliders(position, out CollisionSceneWrapper.ColliderList colliderList))
        {
            return false;
        }

        foreach (var colliderPointer in colliderList.Colliders[..colliderList.Count])
        {
            if (!TryResolvePlacementMapRange(colliderPointer.Value, out MapRangeLayoutInstance* mapRange))
            {
                continue;
            }

            blockId = mapRange->HousingBlockId;
            return true;
        }

        return false;
    }

    private unsafe bool TryFindContainingHousingBlock(Vector3 position, byte blockId)
    {
        if (!TryResolveContainingColliders(position, out CollisionSceneWrapper.ColliderList colliderList))
        {
            return false;
        }

        foreach (var colliderPointer in colliderList.Colliders[..colliderList.Count])
        {
            if (!TryResolvePlacementMapRange(colliderPointer.Value, out MapRangeLayoutInstance* mapRange))
            {
                continue;
            }

            if (mapRange->HousingBlockId == blockId)
            {
                return true;
            }
        }

        return false;
    }

    private unsafe bool TryResolveContainingColliders(Vector3 position, out CollisionSceneWrapper.ColliderList colliderList)
    {
        colliderList = default;
        CollisionSceneWrapper* sceneWrapper = ResolveCollisionSceneWrapper();
        if (sceneWrapper == null)
        {
            return false;
        }

        CollisionSceneWrapper.ColliderList resolvedColliders = default;
        if (!sceneWrapper->FindContainingColliders(&resolvedColliders, &position) || resolvedColliders.Count <= 0)
        {
            return false;
        }

        colliderList = resolvedColliders;
        return true;
    }

    private static unsafe bool TryResolvePlacementMapRange(Collider* collider, out MapRangeLayoutInstance* mapRange)
    {
        mapRange = null;
        if (collider == null)
        {
            return false;
        }

        ILayoutInstance* instance = LayoutWorld.GetColliderLayoutInstance(InstanceType.MapRange, collider);
        if (instance == null)
        {
            return false;
        }

        mapRange = (MapRangeLayoutInstance*)instance;
        return IsPlacementMapRange(mapRange);
    }

    private static unsafe bool IsPlacementMapRange(MapRangeLayoutInstance* mapRange)
        => mapRange != null
            && (mapRange->MapRangeFlags2 & MapRangeFlag2.HousingEnabled) == MapRangeFlag2.HousingEnabled
            && ((byte)mapRange->MapRangeFlags1 & 0x0F) == 0;

    private static unsafe CollisionSceneWrapper* ResolveCollisionSceneWrapper()
    {
        GameFramework* framework = GameFramework.Instance();
        if (framework == null || framework->BGCollisionModule == null)
        {
            return null;
        }

        SceneManager* sceneManager = framework->BGCollisionModule->SceneManager;
        if (sceneManager == null || sceneManager->FirstScene == null || sceneManager->FirstScene->Scene == null)
        {
            return null;
        }

        return sceneManager->FirstScene;
    }
}
