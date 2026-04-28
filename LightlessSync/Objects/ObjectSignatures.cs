using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Instance;
using LightlessSync.Objects.Interop;
using Microsoft.Extensions.Logging;
using Penumbra.GameData;
using System.Diagnostics;

namespace LightlessSync.Objects;

/// <summary>signatures and native targets used by the object subsystem</summary>
internal static unsafe class ObjectSignatures
{
    public const string GetResourceSync = Sigs.GetResourceSync;
    public const string GetResourceAsync = Sigs.GetResourceAsync;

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

    public const string ModelResourceLoad =
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 F0 48 8B DA 48 8B F9 41 80 F8";

    public const string ApricotResourceLoad =
        "48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 F0 48 8B F9 40 80 FE";

    public const string BgObjectLoadAnimationData =
        "E8 ?? ?? ?? ?? 0F B6 8B ?? ?? ?? ?? 84 C0 74 ?? 80 E1 ?? 80 C9 ?? 88 8B ?? ?? ?? ?? 48 8B CB";

    public const string StaticVfxCreate =
        "E8 ?? ?? ?? ?? F3 0F 10 35 ?? ?? ?? ?? 48 89 43 08";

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

    public const string BgObjectSetModel =
        "48 89 5C 24 ?? 57 48 83 EC 30 48 8B C2 C7 44 24 ?? ?? ?? ?? ??";

    public const string FurnitureCreate =
        "E8 ?? ?? ?? ?? 48 89 04 ?? C6 44 ";

    public const string FurnitureDestroy =
        "E8 ?? ?? ?? ?? 33 C0 0F 57 C9";

    public const string FurnitureApplyState =
        "E8 ?? ?? ?? ?? 48 8B 8F ?? ?? ?? ?? 0F B6 47";

    public const int SharedGroupLayoutResourceListenerVtableRva = 0x20ABCC8;
    public const int ResourceEventListenerLoadVtableOffset = 0x18;
    public const int TimeLineLayoutInstanceVtableRva = 0x20B31C0;
    public const int LayoutInstanceCreatePrimaryVtableOffset = 0xD8;

    private static readonly SignatureScanTarget[] SignatureScanTargets =
    [
        new(LodConfig, "object lod config"),
    ];

    private static readonly SignatureHookTarget[] SignatureHookTargets =
    [
        new(GetResourceSync, "object resource sync"),
        new(GetResourceAsync, "object resource async"),
        new(ModelResourceLoad, "object model resource load"),
        new(ApricotResourceLoad, "object apricot resource load"),
        new(GetCachedScheduleResource, "object scheduler cached resource"),
        new(ReadSqPack, "object resource read sqpack"),
        new(CheckFileState, "object resource check file state"),
        new(LoadMdlFileExtern, "object resource model extern load"),
        new(TexHandleOnLoad, "object resource texture on load"),
        new(GetResourceSync, "object asset resource sync"),
        new(GetResourceAsync, "object asset resource async"),
        new(StaticVfxRemove, "object asset static vfx remove"),
        new(ActorVfxCreate, "object asset actor vfx create"),
    ];

    public static readonly SignatureHookTarget ResourceSync = SignatureHookTargets[0];
    public static readonly SignatureHookTarget ResourceAsync = SignatureHookTargets[1];
    public static readonly SignatureHookTarget ModelLoad = SignatureHookTargets[2];
    public static readonly SignatureHookTarget ApricotLoad = SignatureHookTargets[3];
    public static readonly SignatureHookTarget CachedScheduleResource = SignatureHookTargets[4];
    public static readonly SignatureHookTarget ResourceReadSqPack = SignatureHookTargets[5];
    public static readonly SignatureHookTarget ResourceCheckFileState = SignatureHookTargets[6];
    public static readonly SignatureHookTarget ResourceLoadMdlFileExtern = SignatureHookTargets[7];
    public static readonly SignatureHookTarget ResourceTextureOnLoad = SignatureHookTargets[8];
    public static readonly SignatureHookTarget AssetResourceSync = SignatureHookTargets[9];
    public static readonly SignatureHookTarget AssetResourceAsync = SignatureHookTargets[10];
    public static readonly SignatureHookTarget AssetStaticVfxRemove = SignatureHookTargets[11];
    public static readonly SignatureHookTarget AssetActorVfxCreate = SignatureHookTargets[12];

    private static readonly CallSiteHookTarget[] CallSiteHookTargets =
    [
        new(BgObjectLoadAnimationData, 1, 5, "object bg object load animation data"),
    ];

    public static readonly CallSiteHookTarget BgObjectAnimationLoad = CallSiteHookTargets[0];

    private static readonly RelativeCallHookTarget[] RelativeCallHookTargets =
    [
        new(StaticVfxCreate, 1, 5, "object asset static vfx create"),
        new(CallVfxTrigger, 1, 5, "object asset vfx trigger"),
        new(FurnitureSnapVariantZero, 1, 5, "object furniture snap variant zero"),
        new(FurnitureSnapVariantOne, 1, 5, "object furniture snap variant one"),
    ];

    public static readonly RelativeCallHookTarget AssetStaticVfxCreate = RelativeCallHookTargets[0];
    public static readonly RelativeCallHookTarget AssetVfxTrigger = RelativeCallHookTargets[1];
    public static readonly RelativeCallHookTarget FurnitureSnapZero = RelativeCallHookTargets[2];
    public static readonly RelativeCallHookTarget FurnitureSnapOne = RelativeCallHookTargets[3];

    private static readonly SignatureDelegateTarget[] SignatureDelegateTargets =
    [
        new(ReadFile, "object resource read file"),
        new(LoadMdlFileLocal, "object resource model local load"),
        new(LoadTexFileLocal, "object resource texture local load"),
        new(TexHandleUpdateCategory, "object resource texture category update"),
    ];

    public static readonly SignatureDelegateTarget ResourceReadFile = SignatureDelegateTargets[0];
    public static readonly SignatureDelegateTarget ResourceLoadMdlFileLocal = SignatureDelegateTargets[1];
    public static readonly SignatureDelegateTarget ResourceLoadTexFileLocal = SignatureDelegateTargets[2];
    public static readonly SignatureDelegateTarget ResourceUpdateTextureCategory = SignatureDelegateTargets[3];

    private static readonly RelativeAddressTarget[] RelativeAddressTargets =
    [
        new(ActorVfxRemove, 7, "object asset actor vfx remove"),
    ];

    public static readonly RelativeAddressTarget AssetActorVfxRemove = RelativeAddressTargets[0];

    private static readonly SignatureAddressTarget[] SignatureAddressTargets =
    [
        new(BgObjectSetModel, "object bg object set model"),
    ];

    public static readonly SignatureAddressTarget NativeBgObjectSetModel = SignatureAddressTargets[0];

    private static readonly RelativeCallAddressTarget[] RelativeCallAddressTargets =
    [
        new(FurnitureCreate, 1, 5, "object furniture create"),
        new(FurnitureDestroy, 1, 5, "object furniture destroy"),
        new(FurnitureApplyState, 1, 5, "object furniture apply state"),
    ];

    public static readonly RelativeCallAddressTarget NativeFurnitureCreate = RelativeCallAddressTargets[0];
    public static readonly RelativeCallAddressTarget NativeFurnitureDestroy = RelativeCallAddressTargets[1];
    public static readonly RelativeCallAddressTarget NativeFurnitureApplyState = RelativeCallAddressTargets[2];

    private static readonly AddressHookTarget[] AddressHookTargets =
    [
        new((nint)MaterialResourceHandle.MemberFunctionPointers.LoadTexFiles, "object material texture load"),
        new((nint)MaterialResourceHandle.MemberFunctionPointers.LoadShpkFiles, "object material shader load"),
        new((nint)LayoutSharedGroupObject.MemberFunctionPointers.InsertObject, "object layout shared group insert object"),
        new((nint)ResourceHandle.MemberFunctionPointers.IncRef, "object resource handle add reference"),
        new((nint)ResourceHandle.MemberFunctionPointers.DecRef, "object resource handle release"),
        new((nint)SchedulerTimeline.MemberFunctionPointers.LoadTimelineResources, "object scheduler timeline load resources"),
        new((nint)EmoteManager.MemberFunctionPointers.ExecuteEmote, "object furniture emote execute"),
    ];

    public static readonly AddressHookTarget MaterialTextureLoad = AddressHookTargets[0];
    public static readonly AddressHookTarget MaterialShaderLoad = AddressHookTargets[1];
    public static readonly AddressHookTarget LayoutSharedGroupInsertObject = AddressHookTargets[2];
    public static readonly AddressHookTarget ResourceHandleIncRef = AddressHookTargets[3];
    public static readonly AddressHookTarget ResourceHandleDecRef = AddressHookTargets[4];
    public static readonly AddressHookTarget SchedulerTimelineLoadResources = AddressHookTargets[5];
    public static readonly AddressHookTarget FurnitureExecuteEmote = AddressHookTargets[6];

    private static readonly VtableHookTarget[] VtableHookTargets =
    [
        new(SharedGroupLayoutResourceListenerVtableRva, ResourceEventListenerLoadVtableOffset, "object shared group resource load"),
        new(TimeLineLayoutInstanceVtableRva, LayoutInstanceCreatePrimaryVtableOffset, "object timeline layout create primary"),
    ];

    public static readonly VtableHookTarget SharedGroupLayoutResourceLoad = VtableHookTargets[0];
    public static readonly VtableHookTarget TimeLineLayoutCreatePrimary = VtableHookTargets[1];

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

        foreach (var target in CallSiteHookTargets)
        {
            if (!TryScanSingle(sigScanner, logger, target.Signature, target.Label, out nint address))
            {
                failed = true;
                continue;
            }

            if (ObjectNativeUtility.TryResolveRipRelativeTarget(
                logger,
                address,
                target.DisplacementOffset,
                target.InstructionLength,
                target.Label) == nint.Zero)
            {
                logger.LogWarning("object signature {Label} resolved a zero call-site target", target.Label);
                failed = true;
            }
        }

        foreach (var target in SignatureDelegateTargets)
        {
            failed |= !TryScanSingle(sigScanner, logger, target.Signature, target.Label, out _);
        }

        foreach (var target in SignatureAddressTargets)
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

            if (ObjectNativeUtility.TryResolveRipRelativePointerTarget(logger, address, target.Offset, target.Label) == nint.Zero)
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

            if (ObjectNativeUtility.TryResolveRipRelativeTarget(
                logger,
                address,
                target.DisplacementOffset,
                target.InstructionLength,
                target.Label) == nint.Zero)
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

            if (ObjectNativeUtility.TryResolveRipRelativeTarget(
                logger,
                address,
                target.DisplacementOffset,
                target.InstructionLength,
                target.Label) == nint.Zero)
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

    public readonly record struct SignatureHookTarget(string Signature, string Label);
    public readonly record struct SignatureDelegateTarget(string Signature, string Label);
    public readonly record struct SignatureAddressTarget(string Signature, string Label);
    public readonly record struct RelativeAddressTarget(string Signature, int Offset, string Label);
    public readonly record struct CallSiteHookTarget(string Signature, int DisplacementOffset, int InstructionLength, string Label);
    public readonly record struct RelativeCallHookTarget(string Signature, int DisplacementOffset, int InstructionLength, string Label);
    public readonly record struct RelativeCallAddressTarget(string Signature, int DisplacementOffset, int InstructionLength, string Label);
    public readonly record struct AddressHookTarget(nint Address, string Label);
    public readonly record struct VtableHookTarget(int VtableRva, int VfunctionOffset, string Label);
    private readonly record struct SignatureScanTarget(string Signature, string Label);
}
