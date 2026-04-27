namespace LightlessSync.Objects.UI;

internal sealed partial class ObjectEditorWindow
{
    private static string FormatOnOff(bool value)
        => value ? "on" : "off";

    private static string FormatYesNo(bool value)
        => value ? "Yes" : "No";
}
