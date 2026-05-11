using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Instance;
using LightlessSync.Objects.Interop;
using Microsoft.Extensions.Logging;
using Penumbra.GameData;
using System.Diagnostics;
using SceneBgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;
using SceneVfxObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject;

namespace LightlessSync.Objects;

/// <summary>signatures and native targets used by the object subsystem</summary>
internal static unsafe class ObjectSignatures
{
    public const string LodConfig = Sigs.LodConfig;
    public const string ReadFile = Sigs.ReadFile;
    public const string ReadSqPack = Sigs.ReadSqPack;
    public const string CheckFileState = Sigs.CheckFileState;
    public const string LoadMdlFileExtern = Sigs.LoadMdlFileExtern;
    public const string LoadMdlFileLocal = Sigs.LoadMdlFileLocal;
    public const string LoadTexFileLocal = Sigs.LoadTexFileLocal;
    public const string TexHandleOnLoad = Sigs.TexHandleOnLoad;
    public const string TexHandleUpdateCategory = Sigs.TexHandleUpdateCategory;

    public const string GetCachedScheduleResource = Sigs.GetCachedScheduleResource;
    public const string GetResourceCategory =
        "40 53 48 83 EC ?? 44 0F BE 02";

    public const string ModelResourceLoad =
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 F0 48 8B DA 48 8B F9 41 80 F8";

    public const string ApricotResourceLoad =
        "48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 F0 48 8B F9 40 80 FE";

    public const string StaticVfxRemove =
        "40 53 48 83 EC 20 48 8B D9 48 8B 89 ?? ?? ?? ?? 48 85 C9 74 28 33 D2 E8 ?? ?? ?? ?? 48 8B 8B ?? ?? ?? ?? 48 85 C9";

    public const string ActorVfxCreate =
        "40 53 55 56 57 48 81 EC ?? ?? ?? ?? 0F 29 B4 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 0F B6 AC 24 ?? ?? ?? ?? 0F 28 F3 49 8B F8";

    public const string ActorVfxRemove =
        "0F 11 48 10 48 8D 05";

    public const string CallVfxTrigger =
        "E8 ?? ?? ?? ?? 0F B7 43 56";

    public const string FurnitureSnapVariantZero =
        "E8 ?? ?? ?? ?? 84 C0 74 ?? 4C 8D 74 24";

    public const string FurnitureSnapVariantOne =
        "E8 ?? ?? ?? ?? 84 C0 0F 84 ?? ?? ?? ?? 4C 8D 74 24";

    public const string FurnitureCreate =
        "E8 ?? ?? ?? ?? 48 89 04 ?? C6 44 ";

    public const string FurnitureDestroy =
        "E8 ?? ?? ?? ?? 44 88 73 ?? 48 85 FF";

    public const string FurnitureApplyState =
        "E8 ?? ?? ?? ?? 48 8B 8F ?? ?? ?? ?? 0F B6 47";

    public const string HousingFurnitureCullingUpdate =
        "48 89 5C 24 ?? 56 48 83 EC ?? 33 F6 48 8B D9 89 B1 ?? ?? ?? ?? 48 8B 05";

    public const int SharedGroupResourceEventListenerVtableRva = 0x2176050;
    public const int ResourceEventListenerLoadVfuncIndex = 3;

    private static readonly SignatureScanTarget[] SignatureScanTargets =
    [
        new(LodConfig, "object lod config"),
    ];

    public static readonly SignatureHookTarget ModelLoad = new(ModelResourceLoad, "object model resource load");
    public static readonly SignatureHookTarget ApricotLoad = new(ApricotResourceLoad, "object apricot resource load");
    public static readonly SignatureHookTarget CachedScheduleResource =
        new(GetCachedScheduleResource, "object scheduler cached resource");
    public static readonly SignatureHookTarget ResourceReadSqPack = new(ReadSqPack, "object resource read sqpack");
    public static readonly SignatureHookTarget ResourceCheckFileState = new(CheckFileState, "object resource check file state");
    public static readonly SignatureHookTarget ResourceLoadMdlFileExtern =
        new(LoadMdlFileExtern, "object resource model extern load");
    public static readonly SignatureHookTarget ResourceTextureOnLoad = new(TexHandleOnLoad, "object resource texture on load");
    public static readonly SignatureHookTarget AssetStaticVfxRemove = new(StaticVfxRemove, "object asset static vfx remove");
    public static readonly SignatureHookTarget AssetActorVfxCreate = new(ActorVfxCreate, "object asset actor vfx create");
    public static readonly SignatureHookTarget HousingFurnitureCulling =
        new(HousingFurnitureCullingUpdate, "object housing furniture culling update");

    public static readonly RelativeCallHookTarget AssetVfxTrigger = new(CallVfxTrigger, "object asset vfx trigger");
    public static readonly RelativeCallHookTarget FurnitureSnapZero =
        new(FurnitureSnapVariantZero, "object furniture snap variant zero");
    public static readonly RelativeCallHookTarget FurnitureSnapOne =
        new(FurnitureSnapVariantOne, "object furniture snap variant one");

    public static readonly SignatureDelegateTarget ResourceReadFile = new(ReadFile, "object resource read file");
    public static readonly SignatureDelegateTarget ResourceLoadMdlFileLocal = new(LoadMdlFileLocal, "object resource model local load");
    public static readonly SignatureDelegateTarget ResourceLoadTexFileLocal = new(LoadTexFileLocal, "object resource texture local load");
    public static readonly SignatureDelegateTarget ResourceUpdateTextureCategory =
        new(TexHandleUpdateCategory, "object resource texture category update");
    public static readonly SignatureDelegateTarget ResourceCategoryFromPath =
        new(GetResourceCategory, "object resource category from path");

    public static readonly RelativeAddressTarget AssetActorVfxRemove =
        new(ActorVfxRemove, 7, "object asset actor vfx remove");

    public static readonly RelativeCallAddressTarget NativeFurnitureCreate =
        new(FurnitureCreate, "object furniture create");
    public static readonly RelativeCallAddressTarget NativeFurnitureDestroy =
        new(FurnitureDestroy, "object furniture destroy");
    public static readonly RelativeCallAddressTarget NativeFurnitureApplyState =
        new(FurnitureApplyState, "object furniture apply state");

    public static readonly AddressHookTarget ResourceSync =
        new((nint)ResourceManager.MemberFunctionPointers.GetResourceSync, "object resource sync");
    public static readonly AddressHookTarget ResourceAsync =
        new((nint)ResourceManager.MemberFunctionPointers.GetResourceAsync, "object resource async");
    public static readonly AddressHookTarget AssetResourceSync =
        new((nint)ResourceManager.MemberFunctionPointers.GetResourceSync, "object asset resource sync");
    public static readonly AddressHookTarget AssetResourceAsync =
        new((nint)ResourceManager.MemberFunctionPointers.GetResourceAsync, "object asset resource async");
    public static readonly AddressHookTarget BgObjectAnimationLoad =
        new((nint)SceneBgObject.MemberFunctionPointers.LoadAnimationData, "object bg object load animation data");
    public static readonly AddressHookTarget AssetStaticVfxCreate =
        new((nint)SceneVfxObject.MemberFunctionPointers.Create, "object asset static vfx create");
    public static readonly AddressHookTarget NativeBgObjectSetModel =
        new((nint)SceneBgObject.MemberFunctionPointers.SetModel, "object bg object set model");
    public static readonly AddressHookTarget MaterialTextureLoad =
        new((nint)MaterialResourceHandle.MemberFunctionPointers.LoadTexFiles, "object material texture load");
    public static readonly AddressHookTarget MaterialShaderLoad =
        new((nint)MaterialResourceHandle.MemberFunctionPointers.LoadShpkFiles, "object material shader load");
    public static readonly AddressHookTarget LayoutSharedGroupInsertObject =
        new((nint)LayoutSharedGroupObject.MemberFunctionPointers.InsertObject, "object layout shared group insert object");
    public static readonly AddressHookTarget ResourceHandleIncRef =
        new((nint)ResourceHandle.MemberFunctionPointers.IncRef, "object resource handle add reference");
    public static readonly AddressHookTarget ResourceHandleDecRef =
        new((nint)ResourceHandle.MemberFunctionPointers.DecRef, "object resource handle release");
    public static readonly AddressHookTarget SchedulerTimelineLoadResources =
        new((nint)SchedulerTimeline.MemberFunctionPointers.LoadTimelineResources, "object scheduler timeline load resources");
    public static readonly AddressHookTarget FurnitureExecuteEmote =
        new((nint)EmoteManager.MemberFunctionPointers.ExecuteEmote, "object furniture emote execute");

    public static readonly VtableHookTarget SharedGroupLayoutResourceLoad =
        new(SharedGroupResourceEventListenerVtableRva, ResourceEventListenerLoadVfuncIndex, "object shared group resource load");
    private static readonly SignatureHookTarget[] SignatureHookTargets =
    [
        ModelLoad,
        ApricotLoad,
        CachedScheduleResource,
        ResourceReadSqPack,
        ResourceCheckFileState,
        ResourceLoadMdlFileExtern,
        ResourceTextureOnLoad,
        AssetStaticVfxRemove,
        AssetActorVfxCreate,
        HousingFurnitureCulling,
    ];

    private static readonly RelativeCallHookTarget[] RelativeCallHookTargets =
    [
        AssetVfxTrigger,
        FurnitureSnapZero,
        FurnitureSnapOne,
    ];

    private static readonly SignatureDelegateTarget[] SignatureDelegateTargets =
    [
        ResourceReadFile,
        ResourceLoadMdlFileLocal,
        ResourceLoadTexFileLocal,
        ResourceUpdateTextureCategory,
        ResourceCategoryFromPath,
    ];

    private static readonly RelativeAddressTarget[] RelativeAddressTargets =
    [
        AssetActorVfxRemove,
    ];

    private static readonly RelativeCallAddressTarget[] RelativeCallAddressTargets =
    [
        NativeFurnitureCreate,
        NativeFurnitureDestroy,
        NativeFurnitureApplyState,
    ];

    private static readonly AddressHookTarget[] AddressHookTargets =
    [
        ResourceSync,
        ResourceAsync,
        AssetResourceSync,
        AssetResourceAsync,
        BgObjectAnimationLoad,
        AssetStaticVfxCreate,
        NativeBgObjectSetModel,
        MaterialTextureLoad,
        MaterialShaderLoad,
        LayoutSharedGroupInsertObject,
        ResourceHandleIncRef,
        ResourceHandleDecRef,
        SchedulerTimelineLoadResources,
        FurnitureExecuteEmote,
    ];

    private static readonly VtableHookTarget[] VtableHookTargets =
    [
        SharedGroupLayoutResourceLoad,
    ];

    [Conditional("DEBUG")]
    public static void TestSignatures(ISigScanner sigScanner, ILogger logger)
    {
        var failed = false;

        foreach (var target in SignatureScanTargets)
        {
            failed |= !TryScanSingle(sigScanner, logger, target.Signature, target.Label, out _);
        }

        foreach (var target in SignatureHookTargets)
        {
            failed |= !TryScanSingle(sigScanner, logger, target.Signature, target.Label, out _);
        }

        foreach (var target in SignatureDelegateTargets)
        {
            failed |= !TryScanSingle(sigScanner, logger, target.Signature, target.Label, out _);
        }

        foreach (var target in RelativeAddressTargets)
        {
            if (!TryScanSingle(sigScanner, logger, target.Signature, target.Label, out nint address))
            {
                failed = true;
                continue;
            }

            if (ObjectNativeUtility.TryResolveRipRelativePointerTarget(logger, sigScanner, address, target.Offset, target.Label) == nint.Zero)
            {
                logger.LogWarning("object signature {Label} resolved a zero RIP pointer target", target.Label);
                failed = true;
            }
        }

        foreach (var target in RelativeCallHookTargets)
        {
            if (!TryScanSingle(sigScanner, logger, target.Signature, target.Label, out nint address))
            {
                failed = true;
                continue;
            }

            if (!VerifyCallOrJumpOpcode(logger, address, target.Label))
            {
                failed = true;
                continue;
            }

            if (ObjectNativeUtility.TryResolveRipRelativeTarget(logger, sigScanner, target) == nint.Zero)
            {
                logger.LogWarning("object signature {Label} resolved a zero relative call target", target.Label);
                failed = true;
            }
        }

        foreach (var target in RelativeCallAddressTargets)
        {
            if (!TryScanSingle(sigScanner, logger, target.Signature, target.Label, out nint address))
            {
                failed = true;
                continue;
            }

            if (!VerifyCallOrJumpOpcode(logger, address, target.Label))
            {
                failed = true;
                continue;
            }

            if (ObjectNativeUtility.TryResolveRipRelativeTarget(logger, sigScanner, target) == nint.Zero)
            {
                logger.LogWarning("object signature {Label} resolved a zero relative call target", target.Label);
                failed = true;
            }
        }

        foreach (var target in AddressHookTargets)
        {
            if (target.Address == nint.Zero)
            {
                logger.LogWarning("object signature {Label} has a zero ClientStructs function pointer target", target.Label);
                failed = true;
            }
        }

        foreach (var target in VtableHookTargets)
        {
            if (ObjectNativeUtility.TryResolveVtableFunction(logger, target) == nint.Zero)
            {
                failed = true;
            }
        }

        if (failed)
        {
            logger.LogWarning("object signature verification found unresolved targets");
        }
    }

    private static bool TryScanSingle(ISigScanner sigScanner, ILogger logger, string signature, string label, out nint address)
    {
        address = nint.Zero;
        try
        {
            var results = sigScanner.ScanAllText(signature);
            switch (results.Length)
            {
                case 0:
                    logger.LogWarning("object signature {Label} had no matches", label);
                    return false;
                case 1:
                    address = results[0];
                    return true;
                default:
                    logger.LogWarning("object signature {Label} had {Count} matches", label, results.Length);
                    return false;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "object signature {Label} failed during verification", label);
            return false;
        }
    }

    private static bool VerifyCallOrJumpOpcode(ILogger logger, nint address, string label)
    {
        try
        {
            var opcode = *(byte*)address;
            if (opcode is 0xE8 or 0xE9)
            {
                return true;
            }

            logger.LogWarning(
                "object signature {Label} expected an E8/E9 call or jump target but matched opcode 0x{Opcode:X2}",
                label,
                opcode);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "object signature {Label} failed during call-site opcode verification", label);
            return false;
        }
    }

    public readonly record struct SignatureHookTarget(string Signature, string Label);
    public readonly record struct SignatureDelegateTarget(string Signature, string Label);
    public readonly record struct RelativeAddressTarget(string Signature, int Offset, string Label);
    public readonly record struct RelativeCallHookTarget(string Signature, string Label);
    public readonly record struct RelativeCallAddressTarget(string Signature, string Label);
    public readonly record struct AddressHookTarget(nint Address, string Label);
    public readonly record struct VtableHookTarget(int VtableRva, int VfunctionIndex, string Label);
    private readonly record struct SignatureScanTarget(string Signature, string Label);
}
