using LightlessSync.LightlessConfiguration.Configurations;
using System.Globalization;

namespace LightlessSync.Utils;

internal static class HeightThresholdUnits
{
    private const float CentimetersPerMeter = 100f;
    private const float CentimetersPerFoot = 30.48f;
    private const float CentimetersPerInch = 2.54f;

    public static readonly HeightThresholdUnit[] Units =
    [
        HeightThresholdUnit.Centimeters,
        HeightThresholdUnit.Meters,
        HeightThresholdUnit.Feet,
        HeightThresholdUnit.Inches,
    ];

    public static readonly string[] UnitLabels =
    [
        "Centimeters (cm)",
        "Meters (m)",
        "Feet (ft)",
        "Inches (in)",
    ];

    public static string Format(float centimeters, HeightThresholdUnit unit)
        => $"{ToDisplayValue(centimeters, unit).ToString(GetNumberFormat(unit), CultureInfo.InvariantCulture)} {GetSuffix(unit)}";

    public static float ToDisplayValue(float centimeters, HeightThresholdUnit unit)
        => centimeters / GetCentimeterFactor(unit);

    public static int ToCentimeters(float value, HeightThresholdUnit unit)
        => Math.Max(1, (int)MathF.Round(Math.Max(0f, value) * GetCentimeterFactor(unit)));

    public static string GetInputFormat(HeightThresholdUnit unit)
        => unit is HeightThresholdUnit.Meters or HeightThresholdUnit.Feet ? "%.2f" : "%.1f";

    public static string GetSuffix(HeightThresholdUnit unit)
        => unit switch
        {
            HeightThresholdUnit.Meters => "m",
            HeightThresholdUnit.Feet   => "ft",
            HeightThresholdUnit.Inches => "in",
            _                          => "cm",
        };

    private static string GetNumberFormat(HeightThresholdUnit unit)
        => unit is HeightThresholdUnit.Meters or HeightThresholdUnit.Feet ? "0.##" : "0.#";

    private static float GetCentimeterFactor(HeightThresholdUnit unit)
        => unit switch
        {
            HeightThresholdUnit.Meters => CentimetersPerMeter,
            HeightThresholdUnit.Feet   => CentimetersPerFoot,
            HeightThresholdUnit.Inches => CentimetersPerInch,
            _                          => 1f,
        };
}
