using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.ServerConfiguration;

namespace LightlessSync.LightlessConfiguration;

/// <summary>
/// Persists the selected local layout and the last successful publication for each target.
/// </summary>
public sealed class IntonerLayoutConfigService : ConfigurationServiceBase<IntonerLayoutConfig>
{
    public const string ConfigName = "intoner-layouts.json";
    private readonly Lock _lock = new();

    public IntonerLayoutConfigService(string configDirectory)
        : base(configDirectory)
    {
        ConfigReload += OnConfigReload;
    }

    public override string ConfigurationName => ConfigName;

    public event Action? BindingsChanged;

    public IntonerLayoutPublicationBindingConfig? GetBinding(
        string serviceUri,
        string userUid,
        IntonerLayoutPublicationTargetDto target)
    {
        var key = NormalizeKey(serviceUri, userUid, target);
        lock (_lock)
            return FindBinding(Current.PublicationBindings, key);
    }

    public IReadOnlyList<IntonerLayoutPublicationBindingConfig> GetBindings(
        string serviceUri,
        string userUid)
    {
        var owner = NormalizeOwner(serviceUri, userUid);
        lock (_lock)
        {
            return Current.PublicationBindings
                .Where(binding => string.Equals(binding.ServiceUri, owner.ServiceUri, StringComparison.Ordinal)
                    && string.Equals(binding.UserUID, owner.UserUid, StringComparison.Ordinal))
                .ToArray();
        }
    }

    public void Select(
        string serviceUri,
        string userUid,
        IntonerLayoutPublicationTargetDto target,
        Guid localSavedLayoutId)
    {
        if (localSavedLayoutId == Guid.Empty)
            throw new ArgumentException("A saved Intoner layout must be selected.", nameof(localSavedLayoutId));
        var key = NormalizeKey(serviceUri, userUid, target);
        var changed = false;
        lock (_lock)
        {
            var config = Current;
            var current = config.PublicationBindings;
            var index = FindBindingIndex(current, key);
            if (index < 0)
            {
                var replacement = new List<IntonerLayoutPublicationBindingConfig>(current)
                {
                    CreateBinding(key, localSavedLayoutId),
                };
                config.PublicationBindings = replacement;
                changed = true;
            }
            else if (current[index].LocalSavedLayoutId != localSavedLayoutId)
            {
                ReplaceBinding(config, current, index, current[index] with
                {
                    LocalSavedLayoutId = localSavedLayoutId,
                    LastPublication = null,
                });
                changed = true;
            }
        }

        if (changed)
            SaveAndNotify();
    }

    public void RecordPublication(
        string serviceUri,
        string userUid,
        IntonerLayoutPublicationTargetDto target,
        Guid localSavedLayoutId,
        long localRevision,
        string snapshotSha256,
        long serverPublicationRevision)
    {
        if (localRevision <= 0)
            throw new ArgumentOutOfRangeException(nameof(localRevision));
        if (serverPublicationRevision <= 0)
            throw new ArgumentOutOfRangeException(nameof(serverPublicationRevision));
        var digest = NormalizeSnapshotDigest(snapshotSha256);
        var key = NormalizeKey(serviceUri, userUid, target);
        lock (_lock)
        {
            var config = Current;
            var current = config.PublicationBindings;
            var index = FindSelectedBindingIndex(current, key, localSavedLayoutId);
            if (index < 0)
                throw new InvalidOperationException("The selected Intoner layout changed before publication completed.");
            var binding = current[index];
            ReplaceBinding(config, current, index, binding with
            {
                LastPublication = new IntonerLayoutPublishedRevisionConfig(
                    localRevision,
                    digest,
                    serverPublicationRevision),
            });
        }
        SaveAndNotify();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            ConfigReload -= OnConfigReload;
        base.Dispose(disposing);
    }

    private void SaveAndNotify()
    {
        Save();
        BindingsChanged?.Invoke();
    }

    private void OnConfigReload(object? sender, EventArgs args)
        => BindingsChanged?.Invoke();

    private static IntonerLayoutPublicationBindingConfig? FindBinding(
        IReadOnlyList<IntonerLayoutPublicationBindingConfig> bindings,
        PublicationKey key)
    {
        var index = FindBindingIndex(bindings, key);
        return index < 0 ? null : bindings[index];
    }

    private static int FindBindingIndex(
        IReadOnlyList<IntonerLayoutPublicationBindingConfig> bindings,
        PublicationKey key)
    {
        var found = -1;
        for (var index = 0; index < bindings.Count; index++)
        {
            if (!Matches(bindings[index], key))
                continue;
            if (found >= 0)
                throw new InvalidDataException("The Intoner layout configuration contains duplicate publication bindings.");
            found = index;
        }
        return found;
    }

    private static int FindSelectedBindingIndex(
        IReadOnlyList<IntonerLayoutPublicationBindingConfig> bindings,
        PublicationKey key,
        Guid localSavedLayoutId)
    {
        var index = FindBindingIndex(bindings, key);
        return index >= 0 && bindings[index].LocalSavedLayoutId == localSavedLayoutId ? index : -1;
    }

    private static void ReplaceBinding(
        IntonerLayoutConfig config,
        IReadOnlyList<IntonerLayoutPublicationBindingConfig> current,
        int index,
        IntonerLayoutPublicationBindingConfig replacement)
    {
        var next = new List<IntonerLayoutPublicationBindingConfig>(current);
        next[index] = replacement;
        config.PublicationBindings = next;
    }

    private static bool Matches(IntonerLayoutPublicationBindingConfig binding, PublicationKey key)
        => string.Equals(binding.ServiceUri, key.ServiceUri, StringComparison.Ordinal)
            && string.Equals(binding.UserUID, key.UserUID, StringComparison.Ordinal)
            && binding.Target == key.Target;

    private static IntonerLayoutPublicationBindingConfig CreateBinding(PublicationKey key, Guid localSavedLayoutId)
        => new()
        {
            ServiceUri = key.ServiceUri,
            UserUID = key.UserUID,
            Target = key.Target,
            LocalSavedLayoutId = localSavedLayoutId,
        };

    private static PublicationKey NormalizeKey(
        string serviceUri,
        string userUid,
        IntonerLayoutPublicationTargetDto target)
    {
        var owner = NormalizeOwner(serviceUri, userUid);

        return target.Kind switch
        {
            IntonerLayoutPublicationTargetKind.Personal when string.IsNullOrWhiteSpace(target.GroupGID)
                => new PublicationKey(
                    owner.ServiceUri,
                    owner.UserUid,
                    new IntonerLayoutPublicationTargetDto(target.Kind)),
            IntonerLayoutPublicationTargetKind.Syncshell when !string.IsNullOrWhiteSpace(target.GroupGID)
                => new PublicationKey(
                    owner.ServiceUri,
                    owner.UserUid,
                    new IntonerLayoutPublicationTargetDto(target.Kind, target.GroupGID.Trim())),
            IntonerLayoutPublicationTargetKind.Personal
                => throw new ArgumentException("A personal publication target cannot contain a syncshell ID.", nameof(target)),
            IntonerLayoutPublicationTargetKind.Syncshell
                => throw new ArgumentException("A syncshell publication target requires a syncshell ID.", nameof(target)),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target.Kind, "Unknown publication target kind."),
        };
    }

    private static PublicationOwner NormalizeOwner(string serviceUri, string userUid)
    {
        if (!ServerConfigurationMaintenance.TryNormalizeServiceUri(serviceUri, out var normalizedServiceUri))
            throw new ArgumentException("The Lightless service URI is invalid.", nameof(serviceUri));
        var normalizedUid = userUid.Trim();
        if (normalizedUid.Length == 0)
            throw new ArgumentException("The Lightless user UID is required.", nameof(userUid));
        return new PublicationOwner(normalizedServiceUri, normalizedUid);
    }

    private static string NormalizeSnapshotDigest(string value)
    {
        var digest = value.Trim().ToLowerInvariant();
        if (digest.Length != IntonerLayoutRefDto.Sha256HexLength
            || digest.Any(static character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new ArgumentException("Snapshot digests must be lowercase SHA-256 hexadecimal values.", nameof(value));
        }
        return digest;
    }

    private readonly record struct PublicationKey(
        string ServiceUri,
        string UserUID,
        IntonerLayoutPublicationTargetDto Target);

    private readonly record struct PublicationOwner(string ServiceUri, string UserUid);
}
