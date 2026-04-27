namespace LightlessSync.UI.Settings;

internal readonly record struct SettingsSearchTarget(
    string TargetKey,
    string TargetLabel,
    string Keywords)
{
    public static SettingsSearchTarget Create(string label, string keywords)
        => new(label, label, keywords);

    public static SettingsSearchTarget ForCard(string cardKey, string label, string keywords)
        => new(cardKey, label, keywords);

    public static SettingsSearchTarget ForSection(string sectionKey, string label, string keywords)
        => new(sectionKey, label, keywords);
}
