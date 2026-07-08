using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Microsoft.Extensions.Logging;
using Penumbra.GameData;
using Penumbra.GameData.Enums;

namespace LightlessSync.Services;

public unsafe sealed class PlayerHeightCalculationService
{
    private readonly delegate* unmanaged[Stdcall]<CharacterUtility*, byte, byte, byte, byte, float> _calculateHeight;

    public PlayerHeightCalculationService(ILogger<PlayerHeightCalculationService> logger, ISigScanner sigScanner)
    {
        try
        {
            var address = sigScanner.ScanText(Sigs.CalculateHeight);
            _calculateHeight = (delegate* unmanaged[Stdcall]<CharacterUtility*, byte, byte, byte, byte, float>)address;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve player height calculation signature");
        }
    }

    internal bool TryCalculateVanillaHeightCentimeters(
        SubRace subRace,
        Gender gender,
        int heightSlider,
        byte bodyType,
        out float heightCentimeters)
    {
        heightCentimeters = 0f;
        if (_calculateHeight == null
            || subRace is < SubRace.Midlander or > SubRace.Veena
            || gender is not (Gender.Male or Gender.Female))
        {
            return false;
        }

        var utility = CharacterUtility.Instance();
        if (utility == null)
        {
            return false;
        }

        var height = (byte)Math.Clamp(heightSlider, 0, 100);
        var meters = _calculateHeight(utility, height, (byte)subRace, gender.ToGameByte(), bodyType);
        if (!float.IsFinite(meters) || meters <= 0f)
        {
            return false;
        }

        heightCentimeters = meters * 100f;
        return true;
    }
}
