using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public unsafe sealed class NameplateUpdateHookService : IDisposable
{
    public delegate void NameplateUpdatedHandler(RaptureAtkModule* raptureAtkModule, RaptureAtkModule.NamePlateInfo* namePlateInfo,
        NumberArrayData* numArray, StringArrayData* stringArray, BattleChara* battleChara, int numArrayIndex, int stringArrayIndex);

    private readonly Hook<RaptureAtkModule.Delegates.UpdateBattleCharaNameplates> _nameplateHook;

    private readonly ILogger<NameplateUpdateHookService> _logger;

    public NameplateUpdateHookService(ILogger<NameplateUpdateHookService> logger, IGameInteropProvider interop)
    {
        _logger = logger;

        _nameplateHook = interop.HookFromAddress<RaptureAtkModule.Delegates.UpdateBattleCharaNameplates>(
            (nint)RaptureAtkModule.MemberFunctionPointers.UpdateBattleCharaNameplates, UpdateNameplateDetour);
        _nameplateHook.Enable();
    }

    public event NameplateUpdatedHandler? NameplateUpdated;

    /// <summary>
    /// Detour for the game's internal nameplate update function.
    /// This will be called whenever the client updates any nameplate.
    /// </summary>
    private int UpdateNameplateDetour(RaptureAtkModule* raptureAtkModule, RaptureAtkModule.NamePlateInfo* namePlateInfo,
        NumberArrayData* numArray, StringArrayData* stringArray, BattleChara* battleChara, int numArrayIndex, int stringArrayIndex)
    {
        try
        {
            NameplateUpdated?.Invoke(raptureAtkModule, namePlateInfo, numArray, stringArray, battleChara, numArrayIndex, stringArrayIndex);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error in NameplateUpdateHookService UpdateNameplateDetour");
        }

        return _nameplateHook.Original(raptureAtkModule, namePlateInfo, numArray, stringArray, battleChara,
            numArrayIndex, stringArrayIndex);
    }

    public void Dispose()
    {
        _nameplateHook?.Dispose();
    }
}
