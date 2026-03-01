namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     state of which optional plugin warnings were shown
/// </summary>
public record OptionalPluginWarning
{
    public bool ShownHeelsWarning { get; set; } = false;
    public bool ShownCustomizePlusWarning { get; set; } = false;
    public bool ShownHonorificWarning { get; set; } = false;
    public bool ShownMoodlesWarning { get; set; } = false;
    public bool ShowPetNicknamesWarning { get; set; } = false;
}
