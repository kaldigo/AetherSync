using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.Services;

public sealed class PlayerHeightThresholdService
{
    private const string CmpPath = "chara/xls/charamake/human.cmp";
    private const string CustomizePlusRootBoneName = "n_root";
    private const int HeightScaleCacheLimit = 2048;
    private const int MaxDecodedGlamourerBytes = 1 * 1024 * 1024;
    private const int MaxDecodedCustomizePlusBytes = 1 * 1024 * 1024;
    private const int MaxEncodedCustomizePlusChars = (MaxDecodedCustomizePlusBytes + 2) / 3 * 4;
    private const int MaxDecodedManipulationBytes = 4 * 1024 * 1024;
    private const int MaxHeightSlider = 100;
    private const int DefaultCustomizeBodyType = 1;
    private const int GzipProbeBytes = 32;
    private const int RspMetaHeaderSize = 9;
    private const int RspMetaRecordSize = 6;

    private readonly ILogger<PlayerHeightThresholdService> _logger;
    private readonly IDataManager _gameData;
    private readonly PlayerHeightCalculationService _heightCalculationService;
    private readonly Lazy<IReadOnlyDictionary<HeightBoundsKey, RspHeightBounds>> _defaultBounds;
    private readonly ConcurrentDictionary<string, CachedHeightMeasurement> _heightMeasurementsByDataHash = new(StringComparer.Ordinal);

    public PlayerHeightThresholdService(
        ILogger<PlayerHeightThresholdService> logger,
        IDataManager gameData,
        PlayerHeightCalculationService heightCalculationService)
    {
        _logger = logger;
        _gameData = gameData;
        _heightCalculationService = heightCalculationService;
        _defaultBounds = new Lazy<IReadOnlyDictionary<HeightBoundsKey, RspHeightBounds>>(LoadDefaultBounds);
    }

    internal bool TryEvaluate(
        CharacterData charaData,
        int thresholdPercent,
        bool useFixedHeightThreshold,
        int fixedHeightThresholdCentimeters,
        out PlayerHeightThresholdEvaluation evaluation)
    {
        evaluation = default;

        if (!TryResolveHeightMeasurement(charaData, out var height))
        {
            return false;
        }

        var thresholdSettings = HeightThresholdSettings.Create(
            thresholdPercent,
            useFixedHeightThreshold,
            fixedHeightThresholdCentimeters);
        if (!TryCreateThreshold(height, thresholdSettings, out var threshold))
        {
            return false;
        }

        evaluation = new PlayerHeightThresholdEvaluation(
            height.SubRace,
            height.Gender,
            height.HeightSlider,
            height.EffectiveRsp,
            height.VanillaMaxRsp,
            height.CustomizePlusRootHeightScale,
            threshold.Rsp,
            height.ActualCentimeters,
            height.VanillaMaxCentimeters,
            threshold.Centimeters,
            thresholdSettings.Percent,
            thresholdSettings.FixedCentimeters,
            thresholdSettings.UsesFixedHeight);
        return true;
    }

    private bool TryResolveHeightMeasurement(CharacterData charaData, out PlayerHeightMeasurement height)
    {
        var dataHash = TryGetDataHash(charaData);
        if (!string.IsNullOrWhiteSpace(dataHash)
            && _heightMeasurementsByDataHash.TryGetValue(dataHash, out var cachedHeight))
        {
            height = cachedHeight.Measurement;
            return cachedHeight.Available;
        }

        var available = TryComputeHeightMeasurement(charaData, out height);
        if (!string.IsNullOrWhiteSpace(dataHash))
        {
            StoreHeightMeasurement(dataHash, new CachedHeightMeasurement(available, height));
        }

        return available;
    }

    private bool TryComputeHeightMeasurement(CharacterData charaData, out PlayerHeightMeasurement height)
    {
        height = default;
        if (!TryReadGlamourerCustomize(charaData, out var customize))
        {
            return false;
        }

        if (!TryResolveVanillaBounds(customize, out var vanillaBounds))
        {
            return false;
        }

        var effectiveBounds = ApplyRspHeightOverrides(charaData.ManipulationData, customize, vanillaBounds);
        if (!TryCalculateEffectiveRsp(effectiveBounds, customize.HeightSlider, out var slider, out var baseRsp))
        {
            return false;
        }

        var customizePlusRootHeightScale = ReadCustomizePlusRootHeightScale(charaData);
        var effectiveRsp = baseRsp * customizePlusRootHeightScale;
        if (!IsPositiveFinite(effectiveRsp))
        {
            return false;
        }

        float? actualCentimeters = null;
        float? vanillaMaxCentimeters = null;
        if (TryCalculateCentimeterHeights(
            customize,
            vanillaBounds.Maximum,
            effectiveRsp,
            out var calculatedActualCentimeters,
            out var calculatedVanillaMaxCentimeters))
        {
            actualCentimeters = calculatedActualCentimeters;
            vanillaMaxCentimeters = calculatedVanillaMaxCentimeters;
        }

        height = new PlayerHeightMeasurement(
            customize.SubRace,
            customize.Gender,
            slider,
            effectiveRsp,
            vanillaBounds.Maximum,
            customizePlusRootHeightScale,
            actualCentimeters,
            vanillaMaxCentimeters);
        return true;
    }

    private bool TryResolveVanillaBounds(GlamourerHeightCustomize customize, out RspHeightBounds bounds)
        => _defaultBounds.Value.TryGetValue(new HeightBoundsKey(customize.SubRace, customize.Gender), out bounds);

    private static RspHeightBounds ApplyRspHeightOverrides(
        string manipulationData,
        GlamourerHeightCustomize customize,
        RspHeightBounds vanillaBounds)
    {
        if (!TryReadRspHeightOverrides(manipulationData, customize.SubRace, customize.Gender, out var overrides))
        {
            return vanillaBounds;
        }

        return vanillaBounds with
        {
            Minimum = overrides.HasMinimum ? overrides.Minimum : vanillaBounds.Minimum,
            Maximum = overrides.HasMaximum ? overrides.Maximum : vanillaBounds.Maximum,
        };
    }

    private static bool TryCreateThreshold(
        PlayerHeightMeasurement height,
        HeightThresholdSettings settings,
        out HeightThreshold threshold)
    {
        threshold = default;
        var thresholdRsp = height.VanillaMaxRsp * settings.Percent / 100f;
        if (!IsPositiveFinite(thresholdRsp))
        {
            return false;
        }

        float? thresholdCentimeters = null;
        if (height.VanillaMaxCentimeters is { } vanillaMaxCentimeters)
        {
            thresholdCentimeters = settings.UsesFixedHeight
                ? settings.FixedCentimeters
                : vanillaMaxCentimeters * settings.Percent / 100f;
        }

        if (thresholdCentimeters is { } centimeters && !IsPositiveFinite(centimeters))
        {
            return false;
        }

        if (settings.UsesFixedHeight
            && (height.ActualCentimeters is null || thresholdCentimeters is null))
        {
            return false;
        }

        threshold = new HeightThreshold(thresholdRsp, thresholdCentimeters);
        return true;
    }

    private static bool TryCalculateEffectiveRsp(RspHeightBounds bounds, int heightSlider, out int slider, out float actualRsp)
    {
        slider = 0;
        actualRsp = 0f;
        if (!IsValidBounds(bounds.Minimum, bounds.Maximum))
        {
            return false;
        }

        slider = Math.Clamp(heightSlider, 0, MaxHeightSlider);
        var t = slider / (float)MaxHeightSlider;
        actualRsp = bounds.Minimum + (bounds.Maximum - bounds.Minimum) * t;
        return IsPositiveFinite(actualRsp);
    }

    private bool TryCalculateCentimeterHeights(
        GlamourerHeightCustomize customize,
        float vanillaMaxRsp,
        float actualRsp,
        out float actualCentimeters,
        out float vanillaMaxCentimeters)
    {
        actualCentimeters = 0f;
        vanillaMaxCentimeters = 0f;
        if (!_heightCalculationService.TryCalculateVanillaHeightCentimeters(
                customize.SubRace,
                customize.Gender,
                MaxHeightSlider,
                customize.BodyType,
                out var vanillaMaxHeightCentimeters))
        {
            return false;
        }

        var centimetersPerRsp = vanillaMaxHeightCentimeters / vanillaMaxRsp;
        var calculatedCentimeters = actualRsp * centimetersPerRsp;
        if (!IsPositiveFinite(centimetersPerRsp)
            || !IsPositiveFinite(calculatedCentimeters))
        {
            return false;
        }

        actualCentimeters = calculatedCentimeters;
        vanillaMaxCentimeters = vanillaMaxHeightCentimeters;
        return true;
    }

    private IReadOnlyDictionary<HeightBoundsKey, RspHeightBounds> LoadDefaultBounds()
    {
        try
        {
            var fileData = _gameData.GetFile(CmpPath)?.Data;
            if (fileData is null || fileData.Length < Unsafe.SizeOf<CmpData>())
            {
                _logger.LogWarning("Unable to load player height RSP bounds from {path}", CmpPath);
                return new Dictionary<HeightBoundsKey, RspHeightBounds>();
            }

            var cmpData = MemoryMarshal.Read<CmpData>(fileData);
            var result = new Dictionary<HeightBoundsKey, RspHeightBounds>();
            for (var subRaceValue = (int)SubRace.Midlander; subRaceValue <= (int)SubRace.Veena; subRaceValue++)
            {
                var subRace = (SubRace)subRaceValue;
                var scaleIndex = subRaceValue - 1;
                var scale = cmpData.Scales[scaleIndex >> 1][scaleIndex & 1];
                AddBounds(result, subRace, Gender.Male, scale.MaleHeight);
                AddBounds(result, subRace, Gender.Female, scale.FemaleHeight);
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load player height RSP bounds from {path}", CmpPath);
            return new Dictionary<HeightBoundsKey, RspHeightBounds>();
        }
    }

    private static void AddBounds(
        Dictionary<HeightBoundsKey, RspHeightBounds> result,
        SubRace subRace,
        Gender gender,
        CmpData.MinMax bounds)
    {
        if (!IsValidBounds(bounds.Minimum, bounds.Maximum))
        {
            return;
        }

        result[new HeightBoundsKey(subRace, gender)] = new RspHeightBounds(bounds.Minimum, bounds.Maximum);
    }

    private static bool TryReadGlamourerCustomize(CharacterData charaData, out GlamourerHeightCustomize customize)
    {
        customize = default;
        if (!TryReadPlayerGlamourerJson(charaData, out var jsonBytes))
        {
            return false;
        }

        return TryParseGlamourerCustomize(jsonBytes, out customize);
    }

    private static bool TryReadPlayerGlamourerJson(CharacterData charaData, out byte[] jsonBytes)
    {
        jsonBytes = [];
        if (!charaData.GlamourerData.TryGetValue(ObjectKind.Player, out var glamourerData)
            || string.IsNullOrWhiteSpace(glamourerData))
        {
            return false;
        }

        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(glamourerData);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!TryDecodeGlamourerJson(raw, out jsonBytes))
        {
            return false;
        }

        return true;
    }

    private static bool TryParseGlamourerCustomize(byte[] jsonBytes, out GlamourerHeightCustomize customize)
    {
        customize = default;
        try
        {
            using var document = JsonDocument.Parse(jsonBytes);
            if (!document.RootElement.TryGetProperty("Customize", out var customizeElement)
                || !TryReadCustomizeValue(customizeElement, "Clan", out var clanValue)
                || !TryReadCustomizeValue(customizeElement, "Gender", out var genderValue)
                || !TryReadCustomizeValue(customizeElement, "Height", out var heightValue))
            {
                return false;
            }

            var subRace = (SubRace)clanValue;
            var gender = genderValue switch
            {
                0 => Gender.Male,
                1 => Gender.Female,
                _ => Gender.Unknown,
            };

            if (subRace is < SubRace.Midlander or > SubRace.Veena
                || gender is not (Gender.Male or Gender.Female))
            {
                return false;
            }

            var bodyTypeValue = DefaultCustomizeBodyType;
            if (TryReadCustomizeValue(customizeElement, "BodyType", out var parsedBodyType))
            {
                bodyTypeValue = parsedBodyType;
            }

            if (bodyTypeValue is < 0 or > byte.MaxValue)
            {
                return false;
            }

            customize = new GlamourerHeightCustomize(subRace, gender, heightValue, (byte)bodyTypeValue);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryDecodeGlamourerJson(byte[] raw, out byte[] jsonBytes)
    {
        jsonBytes = [];
        if (raw.Length == 0)
        {
            return false;
        }

        if (raw[0] == (byte)'{')
        {
            if (raw.Length > MaxDecodedGlamourerBytes)
            {
                return false;
            }

            jsonBytes = raw;
            return true;
        }

        var gzipStart = FindGzipStart(raw);
        return gzipStart >= 0
            && TryDecompressGzip(raw, gzipStart, MaxDecodedGlamourerBytes, out jsonBytes);
    }

    private static int FindGzipStart(ReadOnlySpan<byte> data)
    {
        var lastStart = Math.Min(data.Length - 3, GzipProbeBytes - 1);
        for (var i = 0; i <= lastStart; i++)
        {
            if (data[i] == 0x1F && data[i + 1] == 0x8B && data[i + 2] == 0x08)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryReadCustomizeValue(JsonElement customizeElement, string property, out int value)
    {
        value = 0;
        return customizeElement.TryGetProperty(property, out var container)
            && container.TryGetProperty("Value", out var valueElement)
            && valueElement.ValueKind == JsonValueKind.Number
            && valueElement.TryGetInt32(out value);
    }

    private static float ReadCustomizePlusRootHeightScale(CharacterData charaData)
        => TryReadCustomizePlusRootHeightScale(charaData, out var scale)
            ? scale
            : 1f;

    private static bool TryReadCustomizePlusRootHeightScale(CharacterData charaData, out float scale)
    {
        scale = 1f;
        if (!charaData.CustomizePlusData.TryGetValue(ObjectKind.Player, out var customizePlusData)
            || customizePlusData.Length == 0
            || customizePlusData.Length > MaxEncodedCustomizePlusChars
            || string.IsNullOrWhiteSpace(customizePlusData))
        {
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent((customizePlusData.Length + 3) / 4 * 3);
        try
        {
            return Convert.TryFromBase64String(customizePlusData, buffer, out var bytesWritten)
                && bytesWritten is > 0 and <= MaxDecodedCustomizePlusBytes
                && TryParseCustomizePlusRootHeightScale(buffer.AsMemory(0, bytesWritten), out scale);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryParseCustomizePlusRootHeightScale(ReadOnlyMemory<byte> jsonBytes, out float scale)
    {
        scale = 1f;
        try
        {
            using var document = JsonDocument.Parse(jsonBytes);
            if (!document.RootElement.TryGetProperty("Bones", out var bones)
                || !bones.TryGetProperty(CustomizePlusRootBoneName, out var rootBone)
                || !rootBone.TryGetProperty("Scaling", out var scaling)
                || !scaling.TryGetProperty("Y", out var scaleYElement)
                || scaleYElement.ValueKind != JsonValueKind.Number
                || !scaleYElement.TryGetSingle(out var scaleY))
            {
                return false;
            }

            scale = Math.Abs(scaleY);
            return float.IsFinite(scale);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadRspHeightOverrides(
        string manipulationData,
        SubRace subRace,
        Gender gender,
        out RspHeightOverrides overrides)
    {
        overrides = default;
        if (string.IsNullOrWhiteSpace(manipulationData))
        {
            return false;
        }

        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(manipulationData);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!TryDecompressGzip(compressed, 0, MaxDecodedManipulationBytes, out var data)
            || !TryReadRspRecordHeader(data, out var offset, out var rspCount))
        {
            return false;
        }

        if ((long)rspCount * RspMetaRecordSize > data.Length - offset)
        {
            return false;
        }

        var targetMin = gender == Gender.Female ? RspAttribute.FemaleMinSize : RspAttribute.MaleMinSize;
        var targetMax = gender == Gender.Female ? RspAttribute.FemaleMaxSize : RspAttribute.MaleMaxSize;
        var hasMinimum = false;
        var hasMaximum = false;
        var minimum = 0f;
        var maximum = 0f;

        for (var i = 0; i < rspCount; i++)
        {
            var entryOffset = offset + i * RspMetaRecordSize;
            if ((SubRace)data[entryOffset] != subRace)
            {
                continue;
            }

            var attribute = (RspAttribute)data[entryOffset + 1];
            var value = MemoryMarshal.Read<float>(data.AsSpan(entryOffset + 2, sizeof(float)));
            if (!float.IsFinite(value) || value <= 0f)
            {
                continue;
            }

            if (attribute == targetMin)
            {
                hasMinimum = true;
                minimum = value;
            }
            else if (attribute == targetMax)
            {
                hasMaximum = true;
                maximum = value;
            }
        }

        overrides = new RspHeightOverrides(hasMinimum, minimum, hasMaximum, maximum);
        return hasMinimum || hasMaximum;
    }

    private static bool TryReadRspRecordHeader(ReadOnlySpan<byte> data, out int offset, out int rspCount)
    {
        offset = RspMetaHeaderSize;
        rspCount = 0;
        return data.Length >= RspMetaHeaderSize
            && data[0] == 1
            && data.Slice(1, 8).SequenceEqual("META0001"u8)
            && TrySkipMetaSectionsBeforeRsp(data, ref offset)
            && TryReadInt32(data, ref offset, out rspCount)
            && rspCount >= 0;
    }

    private static bool TrySkipMetaSectionsBeforeRsp(ReadOnlySpan<byte> data, ref int offset)
        => TrySkipMetaSection(data, 8, 6, ref offset)
            && TrySkipMetaSection(data, 4, 8, ref offset)
            && TrySkipMetaSection(data, 6, 2, ref offset)
            && TrySkipMetaSection(data, 6, 2, ref offset);

    private static bool TrySkipMetaSection(ReadOnlySpan<byte> data, int identifierSize, int entrySize, ref int offset)
    {
        if (!TryReadInt32(data, ref offset, out var count) || count < 0)
        {
            return false;
        }

        var recordSize = identifierSize + entrySize;
        var byteCount = (long)count * recordSize;
        if (byteCount > data.Length - offset)
        {
            return false;
        }

        offset += (int)byteCount;
        return true;
    }

    private static bool TryReadInt32(ReadOnlySpan<byte> data, ref int offset, out int value)
    {
        value = 0;
        if (offset < 0 || offset > data.Length - sizeof(int))
        {
            return false;
        }

        value = MemoryMarshal.Read<int>(data[offset..]);
        offset += sizeof(int);
        return true;
    }

    private static bool TryDecompressGzip(ReadOnlySpan<byte> compressed, int offset, int maxBytes, out byte[] decompressed)
    {
        decompressed = [];
        if (offset < 0 || offset >= compressed.Length)
        {
            return false;
        }

        try
        {
            using var input = new MemoryStream(compressed[offset..].ToArray(), writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > maxBytes)
                    {
                        return false;
                    }

                    output.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            decompressed = output.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsValidBounds(float minimum, float maximum)
        => float.IsFinite(minimum) && float.IsFinite(maximum) && minimum > 0f && maximum > minimum;

    private static bool IsPositiveFinite(float value)
        => float.IsFinite(value) && value > 0f;

    private static string? TryGetDataHash(CharacterData charaData)
    {
        try
        {
            return charaData.DataHash.Value;
        }
        catch
        {
            return null;
        }
    }

    private void StoreHeightMeasurement(string dataHash, CachedHeightMeasurement height)
    {
        if (_heightMeasurementsByDataHash.Count >= HeightScaleCacheLimit)
        {
            _heightMeasurementsByDataHash.Clear();
        }

        _heightMeasurementsByDataHash[dataHash] = height;
    }

    private readonly record struct HeightBoundsKey(SubRace SubRace, Gender Gender);
    private readonly record struct RspHeightBounds(float Minimum, float Maximum);
    private readonly record struct RspHeightOverrides(bool HasMinimum, float Minimum, bool HasMaximum, float Maximum);
    private readonly record struct GlamourerHeightCustomize(SubRace SubRace, Gender Gender, int HeightSlider, byte BodyType);
    private readonly record struct HeightThresholdSettings(int Percent, bool UsesFixedHeight, int FixedCentimeters)
    {
        public static HeightThresholdSettings Create(int percent, bool usesFixedHeight, int fixedCentimeters)
            => new(Math.Max(100, percent), usesFixedHeight, Math.Max(1, fixedCentimeters));
    }

    private readonly record struct HeightThreshold(float Rsp, float? Centimeters);
    private readonly record struct CachedHeightMeasurement(bool Available, PlayerHeightMeasurement Measurement);
    private readonly record struct PlayerHeightMeasurement(
        SubRace SubRace,
        Gender Gender,
        int HeightSlider,
        float EffectiveRsp,
        float VanillaMaxRsp,
        float CustomizePlusRootHeightScale,
        float? ActualCentimeters,
        float? VanillaMaxCentimeters);
}

internal readonly record struct PlayerHeightThresholdEvaluation(
    SubRace SubRace,
    Gender Gender,
    int HeightSlider,
    float EffectiveRsp,
    float VanillaMaxRsp,
    float CustomizePlusRootHeightScale,
    float ThresholdRsp,
    float? ActualCentimeters,
    float? VanillaMaxCentimeters,
    float? ThresholdCentimeters,
    int ThresholdPercent,
    int FixedHeightThresholdCentimeters,
    bool UsesFixedHeightThreshold)
{
    public bool ExceedsThreshold
        => UsesFixedHeightThreshold
            ? ActualCentimeters is { } actualCentimeters
              && ThresholdCentimeters is { } thresholdCentimeters
              && actualCentimeters > thresholdCentimeters
            : EffectiveRsp > ThresholdRsp;

    public float PercentOfVanillaMax
        => VanillaMaxRsp > 0f ? EffectiveRsp / VanillaMaxRsp * 100f : 0f;
}
