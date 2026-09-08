using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;

namespace LightlessSync.LightlessConfiguration.Configurations;

[Serializable]
public sealed class IntonerLayoutConfig : ILightlessConfiguration
{
    private List<IntonerLayoutPublicationBindingConfig> _publicationBindings = [];

    public int Version { get; set; } = 1;

    /// <summary>
    /// A replace-only snapshot. Configuration saving runs independently of feature
    /// mutations, so readers must see one stable old-or-new binding graph.
    /// </summary>
    public List<IntonerLayoutPublicationBindingConfig> PublicationBindings
    {
        get => Volatile.Read(ref _publicationBindings);
        set => Volatile.Write(ref _publicationBindings, value ?? []);
    }
}

[Serializable]
public sealed record IntonerLayoutPublicationBindingConfig
{
    public string ServiceUri { get; init; } = string.Empty;
    public string UserUID { get; init; } = string.Empty;
    public IntonerLayoutPublicationTargetDto Target { get; init; }
        = new(IntonerLayoutPublicationTargetKind.Personal);
    public Guid LocalSavedLayoutId { get; init; }
    public IntonerLayoutPublishedRevisionConfig? LastPublication { get; init; }
}

[Serializable]
public sealed record IntonerLayoutPublishedRevisionConfig(
    long LocalRevision,
    string SnapshotSha256,
    long ServerPublicationRevision);
