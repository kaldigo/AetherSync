using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

internal sealed class ProfilePresentationDraft
{
    public bool IsInitialized { get; private set; }
    public ProfilePresentation Current { get; private set; }
    public ProfilePresentation Saved { get; private set; }

    public void Sync(ProfilePresentation presentation)
    {
        if (!IsInitialized || Current == Saved)
            Current = presentation;

        Saved = presentation;
        IsInitialized = true;
    }

    public void Set(ProfilePresentation presentation)
    {
        Current = presentation;
    }

    public void Replace(ProfilePresentation presentation)
    {
        Current = presentation;
        Saved = presentation;
        IsInitialized = true;
    }

    public void Commit(ProfilePresentation presentation)
    {
        if (!IsInitialized)
            Current = presentation;

        Saved = presentation;
        IsInitialized = true;
    }

    public void Clear()
    {
        Current = default;
        Saved = default;
        IsInitialized = false;
    }
}
