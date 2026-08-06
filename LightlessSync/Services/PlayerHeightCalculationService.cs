using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Microsoft.Extensions.Logging;
using Penumbra.GameData;
using Penumbra.GameData.Enums;
using System.Collections.Concurrent;

namespace LightlessSync.Services;

public sealed class PlayerHeightCalculationService
{
    private readonly unsafe delegate* unmanaged[Stdcall]<CharacterUtility*, byte, byte, byte, byte, float> _calculateHeight;
    private readonly IFramework _framework;
    private readonly ConcurrentDictionary<HeightCalculationKey, float> _calculatedHeights = [];
    private readonly bool _isAvailable;

    public unsafe PlayerHeightCalculationService(
        ILogger<PlayerHeightCalculationService> logger,
        ISigScanner sigScanner,
        IFramework framework)
    {
        _framework = framework;
        try
        {
            var address = sigScanner.ScanText(Sigs.CalculateHeight);
            _calculateHeight = (delegate* unmanaged[Stdcall]<CharacterUtility*, byte, byte, byte, byte, float>)address;
            _isAvailable = address != nint.Zero;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to resolve player height calculation signature");
        }
    }

    internal Task<float?> CalculateVanillaHeightCentimetersAsync(
        SubRace subRace,
        Gender gender,
        int heightSlider,
        byte bodyType,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isAvailable
            || subRace is < SubRace.Midlander or > SubRace.Veena
            || gender is not (Gender.Male or Gender.Female))
        {
            return Task.FromResult<float?>(null);
        }

        var key = new HeightCalculationKey(
            subRace,
            gender,
            (byte)Math.Clamp(heightSlider, 0, 100),
            bodyType);
        if (_calculatedHeights.TryGetValue(key, out var cachedHeight))
        {
            return Task.FromResult<float?>(cachedHeight);
        }

        return CalculateVanillaHeightCentimetersOnFrameworkAsync(key, cancellationToken);
    }

    private Task<float?> CalculateVanillaHeightCentimetersOnFrameworkAsync(
        HeightCalculationKey key,
        CancellationToken cancellationToken)
        => _framework.RunOnTick(
            () => CalculateVanillaHeightCentimetersOnFramework(key),
            cancellationToken: cancellationToken);

    private unsafe float? CalculateVanillaHeightCentimetersOnFramework(HeightCalculationKey key)
    {
        if (_calculatedHeights.TryGetValue(key, out var cachedHeight))
        {
            return cachedHeight;
        }

        if (!_framework.IsInFrameworkUpdateThread)
        {
            return null;
        }

        var utility = CharacterUtility.Instance();
        if (utility == null)
        {
            return null;
        }

        var meters = _calculateHeight(
            utility,
            key.HeightSlider,
            (byte)key.SubRace,
            key.Gender.ToGameByte(),
            key.BodyType);
        if (!float.IsFinite(meters) || meters <= 0f)
        {
            return null;
        }

        var centimeters = meters * 100f;
        if (!float.IsFinite(centimeters) || centimeters <= 0f)
        {
            return null;
        }

        _calculatedHeights.TryAdd(key, centimeters);
        return centimeters;
    }

    private readonly record struct HeightCalculationKey(
        SubRace SubRace,
        Gender Gender,
        byte HeightSlider,
        byte BodyType);
}
