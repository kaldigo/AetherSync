using Dalamud.Plugin;
using LightlessSync.Objects.Api;
using Penumbra.Api.Helpers;

namespace LightlessSync.Interop.Ipc;

/// <summary> object ipc labels and provider wrappers </summary>
internal static class ObjectIpcSubscribers
{
    private const string Prefix = "Lightless.Objects.";

    /// <summary> ipc initialized event </summary>
    internal static class Initialized
    {
        public const string Label = $"{Prefix}{nameof(Initialized)}";

        public static EventSubscriber Subscriber(IDalamudPluginInterface pluginInterface, params Action[] actions)
            => new(pluginInterface, Label, actions);

        public static EventProvider Provider(IDalamudPluginInterface pluginInterface)
            => new(pluginInterface, Label);
    }

    /// <summary> ipc disposed event </summary>
    internal static class Disposed
    {
        public const string Label = $"{Prefix}{nameof(Disposed)}";

        public static EventSubscriber Subscriber(IDalamudPluginInterface pluginInterface, params Action[] actions)
            => new(pluginInterface, Label, actions);

        public static EventProvider Provider(IDalamudPluginInterface pluginInterface)
            => new(pluginInterface, Label);
    }

    /// <summary> persistent scene changed event </summary>
    internal static class PersistentSceneChanged
    {
        public const string Label = $"{Prefix}{nameof(PersistentSceneChanged)}";

        public static EventSubscriber Subscriber(IDalamudPluginInterface pluginInterface, params Action[] actions)
            => new(pluginInterface, Label, actions);

        public static EventProvider Provider(IDalamudPluginInterface pluginInterface)
            => new(pluginInterface, Label);
    }

    /// <summary> get the api version </summary>
    internal static class ApiVersion
    {
        public const string Label = $"{Prefix}{nameof(ApiVersion)}";

        public static FuncProvider<ObjectApiVersion> Provider(IDalamudPluginInterface pluginInterface, ObjectPluginStateApi api)
            => new(pluginInterface, Label, api.GetApiVersion);
    }

    /// <summary> get the api breaking version </summary>
    internal static class ApiBreakingVersion
    {
        public const string Label = $"{Prefix}{nameof(ApiBreakingVersion)}";

        public static FuncProvider<int> Provider(IDalamudPluginInterface pluginInterface, ObjectPluginStateApi api)
            => new(pluginInterface, Label, () => api.GetApiVersion().Breaking);
    }

    /// <summary> get saved local layouts </summary>
    internal static class GetLayouts
    {
        public const string Label = $"{Prefix}{nameof(GetLayouts)}";

        public static FuncProvider<IReadOnlyList<SavedObjectLayout>> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.GetLayouts);
    }

    /// <summary> get loaded layouts </summary>
    internal static class GetLoadedLayouts
    {
        public const string Label = $"{Prefix}{nameof(GetLoadedLayouts)}";

        public static FuncProvider<IReadOnlyList<LoadedObjectLayout>> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.GetLoadedLayouts);
    }

    /// <summary> get the default layout id </summary>
    internal static class GetDefaultLayout
    {
        public const string Label = $"{Prefix}{nameof(GetDefaultLayout)}";

        public static FuncProvider<Guid?> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.GetDefaultLayoutId);
    }

    /// <summary> create an empty layout </summary>
    internal static class CreateLayout
    {
        public const string Label = $"{Prefix}{nameof(CreateLayout)}";

        public static FuncProvider<string, Guid> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.CreateLayout);
    }

    /// <summary> save current local objects as a layout </summary>
    internal static class SaveCurrentLayout
    {
        public const string Label = $"{Prefix}{nameof(SaveCurrentLayout)}";

        public static FuncProvider<string, Guid?> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.SaveCurrentAsLayout);
    }

    /// <summary> set the default layout </summary>
    internal static class SetDefaultLayout
    {
        public const string Label = $"{Prefix}{nameof(SetDefaultLayout)}";

        public static FuncProvider<Guid, bool> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.SetDefaultLayout);
    }

    /// <summary> clear the default layout </summary>
    internal static class ClearDefaultLayout
    {
        public const string Label = $"{Prefix}{nameof(ClearDefaultLayout)}";

        public static FuncProvider<bool> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.ClearDefaultLayout);
    }

    /// <summary> delete a saved layout </summary>
    internal static class DeleteLayout
    {
        public const string Label = $"{Prefix}{nameof(DeleteLayout)}";

        public static FuncProvider<Guid, bool> Provider(IDalamudPluginInterface pluginInterface, ObjectLayoutApi api)
            => new(pluginInterface, Label, api.DeleteLayout);
    }

    /// <summary> get loaded temporary layouts </summary>
    internal static class GetTemporaryLayouts
    {
        public const string Label = $"{Prefix}{nameof(GetTemporaryLayouts)}";

        public static FuncProvider<IReadOnlyList<LoadedObjectLayout>> Provider(IDalamudPluginInterface pluginInterface, ObjectTemporaryLayoutApi api)
            => new(pluginInterface, Label, api.GetLoadedLayouts);
    }

    /// <summary> apply a full temporary layout for one source </summary>
    internal static class ApplyTemporaryLayout
    {
        public const string Label = $"{Prefix}{nameof(ApplyTemporaryLayout)}";

        public static FuncProvider<TemporaryLayoutApplyRequest, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryLayoutApi api)
            => new(pluginInterface, Label, api.ApplyLayout);
    }

    /// <summary> apply batched temporary object changes for one source </summary>
    internal static class ApplyTemporaryObjectChanges
    {
        public const string Label = $"{Prefix}{nameof(ApplyTemporaryObjectChanges)}";

        public static FuncProvider<TemporaryObjectChangeSet, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryObjectApi api)
            => new(pluginInterface, Label, api.ApplyChanges);
    }

    /// <summary> upsert one temporary object </summary>
    internal static class UpsertTemporaryObject
    {
        public const string Label = $"{Prefix}{nameof(UpsertTemporaryObject)}";

        public static FuncProvider<TemporaryObjectUpsert, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryObjectApi api)
            => new(pluginInterface, Label, api.UpsertObject);
    }

    /// <summary> patch one temporary object </summary>
    internal static class PatchTemporaryObject
    {
        public const string Label = $"{Prefix}{nameof(PatchTemporaryObject)}";

        public static FuncProvider<TemporaryObjectPatch, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryObjectApi api)
            => new(pluginInterface, Label, api.PatchObject);
    }

    /// <summary> remove one temporary object </summary>
    internal static class RemoveTemporaryObject
    {
        public const string Label = $"{Prefix}{nameof(RemoveTemporaryObject)}";

        public static FuncProvider<TemporaryObjectRemoval, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryObjectApi api)
            => new(pluginInterface, Label, api.RemoveObject);
    }

    /// <summary> remove a full temporary layout source </summary>
    internal static class RemoveTemporaryLayout
    {
        public const string Label = $"{Prefix}{nameof(RemoveTemporaryLayout)}";

        public static FuncProvider<TemporaryLayoutRemoval, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryLayoutApi api)
            => new(pluginInterface, Label, api.RemoveLayout);
    }

    /// <summary> apply a full temporary collection set for one source </summary>
    internal static class ApplyTemporaryCollections
    {
        public const string Label = $"{Prefix}{nameof(ApplyTemporaryCollections)}";

        public static FuncProvider<TemporaryCollectionsApplyRequest, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryCollectionApi api)
            => new(pluginInterface, Label, api.ApplyCollections);
    }

    /// <summary> upsert one temporary object collection </summary>
    internal static class UpsertTemporaryCollection
    {
        public const string Label = $"{Prefix}{nameof(UpsertTemporaryCollection)}";

        public static FuncProvider<TemporaryCollectionUpsert, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryCollectionApi api)
            => new(pluginInterface, Label, api.UpsertCollection);
    }

    /// <summary> remove one or more temporary object collections </summary>
    internal static class RemoveTemporaryCollections
    {
        public const string Label = $"{Prefix}{nameof(RemoveTemporaryCollections)}";

        public static FuncProvider<TemporaryCollectionsRemoveRequest, TemporarySourceMutationResult> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporaryCollectionApi api)
            => new(pluginInterface, Label, api.RemoveCollections);
    }

    /// <summary> build temporary layout and collection apply requests </summary>
    internal static class BuildTemporarySource
    {
        public const string Label = $"{Prefix}{nameof(BuildTemporarySource)}";

        public static FuncProvider<TemporarySourceBuildRequest, Task<TemporarySourceBuildResult>> Provider(
            IDalamudPluginInterface pluginInterface,
            ObjectTemporarySourceBuildApi api)
            => new(pluginInterface, Label, api.BuildTemporarySource);
    }

    /// <summary> get the current scene snapshot </summary>
    internal static class GetSceneSnapshot
    {
        public const string Label = $"{Prefix}{nameof(GetSceneSnapshot)}";

        public static FuncProvider<ObjectSceneSnapshot> Provider(IDalamudPluginInterface pluginInterface, ObjectQueryApi api)
            => new(pluginInterface, Label, api.GetSceneSnapshot);
    }

    /// <summary> get one scene object by id </summary>
    internal static class GetObject
    {
        public const string Label = $"{Prefix}{nameof(GetObject)}";

        public static FuncProvider<Guid, WorldObject?> Provider(IDalamudPluginInterface pluginInterface, ObjectQueryApi api)
            => new(pluginInterface, Label, api.GetObject);
    }

    /// <summary> create one local object </summary>
    internal static class CreateObject
    {
        public const string Label = $"{Prefix}{nameof(CreateObject)}";

        public static FuncProvider<WorldObject, Guid?> Provider(IDalamudPluginInterface pluginInterface, ObjectMutationApi api)
            => new(pluginInterface, Label, api.Create);
    }

    /// <summary> import one local object </summary>
    internal static class ImportObject
    {
        public const string Label = $"{Prefix}{nameof(ImportObject)}";

        public static FuncProvider<WorldObject, Guid?> Provider(IDalamudPluginInterface pluginInterface, ObjectMutationApi api)
            => new(pluginInterface, Label, api.Import);
    }

    /// <summary> update one local object </summary>
    internal static class UpdateObject
    {
        public const string Label = $"{Prefix}{nameof(UpdateObject)}";

        public static FuncProvider<WorldObject, bool> Provider(IDalamudPluginInterface pluginInterface, ObjectMutationApi api)
            => new(pluginInterface, Label, api.Update);
    }

    /// <summary> patch one local object </summary>
    internal static class PatchObject
    {
        public const string Label = $"{Prefix}{nameof(PatchObject)}";

        public static FuncProvider<ObjectPatchUpdate, bool> Provider(IDalamudPluginInterface pluginInterface, ObjectMutationApi api)
            => new(pluginInterface, Label, api.Patch);
    }

    /// <summary> remove one local object </summary>
    internal static class RemoveObject
    {
        public const string Label = $"{Prefix}{nameof(RemoveObject)}";

        public static FuncProvider<Guid, bool> Provider(IDalamudPluginInterface pluginInterface, ObjectMutationApi api)
            => new(pluginInterface, Label, api.Remove);
    }

    /// <summary> duplicate one local object </summary>
    internal static class DuplicateObject
    {
        public const string Label = $"{Prefix}{nameof(DuplicateObject)}";

        public static FuncProvider<Guid, Guid?> Provider(IDalamudPluginInterface pluginInterface, ObjectMutationApi api)
            => new(pluginInterface, Label, api.Duplicate);
    }

    /// <summary> get runtime states for the scene </summary>
    internal static class GetRuntimeStates
    {
        public const string Label = $"{Prefix}{nameof(GetRuntimeStates)}";

        public static FuncProvider<IReadOnlyList<RuntimeObjectState>> Provider(IDalamudPluginInterface pluginInterface, ObjectRuntimeApi api)
            => new(pluginInterface, Label, api.GetStates);
    }

    /// <summary> get one runtime state by id </summary>
    internal static class GetRuntimeState
    {
        public const string Label = $"{Prefix}{nameof(GetRuntimeState)}";

        public static FuncProvider<Guid, RuntimeObjectState?> Provider(IDalamudPluginInterface pluginInterface, ObjectRuntimeApi api)
            => new(pluginInterface, Label, api.GetState);
    }
}
