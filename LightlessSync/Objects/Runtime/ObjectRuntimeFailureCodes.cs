namespace LightlessSync.Objects.Runtime;

/// <summary>
/// Defines shared runtime failure codes reported by the object scene.
/// </summary>
internal static class ObjectRuntimeFailureCodes
{
    /// <summary>
    /// The requested object kind is not currently creatable in this runtime.
    /// </summary>
    public const string ServiceMissing = "service_missing";

    /// <summary>
    /// The runtime failed while creating the scene object for the snapshot.
    /// </summary>
    public const string CreateFailed = "create_failed";

    /// <summary>
    /// The scene object rejected the snapshot update and was not recreated.
    /// </summary>
    public const string UpdateRejected = "update_rejected";
}
