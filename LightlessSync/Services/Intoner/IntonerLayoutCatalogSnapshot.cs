using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.Services.ServerConfiguration;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace LightlessSync.Services.Intoner
{
    public sealed class IntonerLayoutCatalogScope : IEquatable<IntonerLayoutCatalogScope>
    {
        private readonly string _serviceUri;
        private readonly string _userUid;

        private IntonerLayoutCatalogScope(string serviceUri, string userUid)
        {
            _serviceUri = serviceUri;
            _userUid = userUid;
        }

        internal static IntonerLayoutCatalogScope ForSession(string serviceUri, string userUid)
        {
            if (ServerConfigurationMaintenance.TryNormalizeServiceUri(serviceUri, out var normalizedUri) &&
                !string.IsNullOrWhiteSpace(userUid))
            {
                return new IntonerLayoutCatalogScope(normalizedUri, userUid);
            }

            return Pending(serviceUri);
        }

        internal static IntonerLayoutCatalogScope ForPendingConnection(string serviceUri, string? knownUserUid)
        {
            if (!string.IsNullOrWhiteSpace(knownUserUid))
            {
                return ForSession(serviceUri, knownUserUid);
            }

            return Pending(serviceUri);
        }

        public bool Equals(IntonerLayoutCatalogScope? other)
        {
            return other is not null &&
                   string.Equals(_serviceUri, other._serviceUri, StringComparison.Ordinal) &&
                   string.Equals(_userUid, other._userUid, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj)
        {
            return obj is IntonerLayoutCatalogScope other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(_serviceUri, _userUid);
        }

        internal IntonerLayoutActivationKeyDto OwnPublicationKey => new(IntonerLayoutActivationKind.Pair, _userUid);

        /// <summary>
        /// Includes the service and account so different Lightless connections use
        /// different Intoner source IDs.
        /// </summary>
        internal string SourceNamespace
        {
            get
            {
                var identity = string.Concat(_serviceUri, "\0", _userUid);
                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            }
        }

        private static IntonerLayoutCatalogScope Pending(string serviceUri)
        {
            var normalizedUri = ServerConfigurationMaintenance.TryNormalizeServiceUri(serviceUri, out var normalized)
                ? normalized
                : string.Empty;
            return new IntonerLayoutCatalogScope(normalizedUri, string.Empty);
        }
    }

    /// <summary>
    /// Keeps the catalog and tracks when entries need refreshing.
    /// The catalog comes from the server: it has summaries of layouts that are available
    /// for subscription (from other pairs or syncshells), as well as saved subscriptions.
    /// </summary>
    public sealed record IntonerLayoutCatalogSnapshot(
        IntonerLayoutCatalogScope? Scope,
        bool HasFullCatalog,
        IntonerLayoutSummaryDto? LastKnownOwnPersonalPublication,
        long LastKnownOwnPersonalPublicationRevision,
        IntonerLayoutPersonalAudienceSnapshot PersonalAudience,
        ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutCatalogEntryDto> LastKnownEntries)
    {
        private ImmutableHashSet<IntonerLayoutActivationKeyDto> InvalidatedEntryKeys { get; init; } =
            ImmutableHashSet<IntonerLayoutActivationKeyDto>.Empty;

        public bool IsCurrent => HasFullCatalog && InvalidatedEntryKeys.Count == 0;

        private ImmutableHashSet<IntonerLayoutActivationKeyDto> KnownEntryKeys { get; init; } =
            ImmutableHashSet<IntonerLayoutActivationKeyDto>.Empty;

        public static IntonerLayoutCatalogSnapshot Initial { get; } = new(null, false, null, 0,
            IntonerLayoutPersonalAudienceSnapshot.Default,
            ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutCatalogEntryDto>.Empty);

        internal static IntonerLayoutCatalogSnapshot StaleForScope(IntonerLayoutCatalogScope scope)
        {
            return new IntonerLayoutCatalogSnapshot(scope, false, null, 0, IntonerLayoutPersonalAudienceSnapshot.Default,
                ImmutableDictionary<IntonerLayoutActivationKeyDto, IntonerLayoutCatalogEntryDto>.Empty);
        }

        internal static IntonerLayoutCatalogSnapshot CurrentEmpty(IntonerLayoutCatalogScope scope)
        {
            return StaleForScope(scope) with { HasFullCatalog = true };
        }

        internal bool IsEntryKnown(IntonerLayoutActivationKeyDto activationKey)
        {
            return !InvalidatedEntryKeys.Contains(activationKey) &&
                   (HasFullCatalog || KnownEntryKeys.Contains(activationKey));
        }

        internal bool IsPublicationKnown(IntonerLayoutPublicationTargetDto target)
        {
            return Scope is not null &&
                   IsEntryKnown(target.Kind == IntonerLayoutPublicationTargetKind.Personal
                       ? Scope.OwnPublicationKey
                       : new IntonerLayoutActivationKeyDto(IntonerLayoutActivationKind.Syncshell, target.GroupGID!));
        }

        /// <summary>Marks every entry as stale.</summary>
        internal IntonerLayoutCatalogSnapshot ClearKnownEntries()
        {
            return !HasFullCatalog && KnownEntryKeys.Count == 0 && InvalidatedEntryKeys.Count == 0
                ? this
                : this with
                {
                    HasFullCatalog = false,
                    KnownEntryKeys = ImmutableHashSet<IntonerLayoutActivationKeyDto>.Empty,
                    InvalidatedEntryKeys = ImmutableHashSet<IntonerLayoutActivationKeyDto>.Empty,
                };
        }

        internal IntonerLayoutCatalogSnapshot InvalidateEntries(IEnumerable<IntonerLayoutActivationKeyDto> keys)
        {
            return this with { InvalidatedEntryKeys = InvalidatedEntryKeys.Union(keys) };
        }

        internal IntonerLayoutCatalogSnapshot ApplyEntry(IntonerLayoutCatalogEntryDto entry)
        {
            return this with
            {
                LastKnownEntries =
                entry is { Summary: null, ReceiveIntent: false, PublicationRevision: 0 }
                    ? LastKnownEntries.Remove(entry.ActivationKey)
                    : LastKnownEntries.SetItem(entry.ActivationKey, entry),
                KnownEntryKeys = HasFullCatalog ? KnownEntryKeys : KnownEntryKeys.Add(entry.ActivationKey),
                InvalidatedEntryKeys = InvalidatedEntryKeys.Remove(entry.ActivationKey),
            };
        }

        internal IntonerLayoutCatalogSnapshot CopyEntryFrom(IntonerLayoutCatalogSnapshot source,
            IntonerLayoutActivationKeyDto key)
        {
            var own = key == Scope!.OwnPublicationKey;
            var entries = LastKnownEntries;
            if (!own)
            {
                entries = source.LastKnownEntries.TryGetValue(key, out var entry)
                    ? entries.SetItem(key, entry)
                    : entries.Remove(key);
            }

            var known = source.IsEntryKnown(key);
            return this with
            {
                LastKnownEntries = entries,
                LastKnownOwnPersonalPublication =
                own ? source.LastKnownOwnPersonalPublication : LastKnownOwnPersonalPublication,
                LastKnownOwnPersonalPublicationRevision =
                own ? source.LastKnownOwnPersonalPublicationRevision : LastKnownOwnPersonalPublicationRevision,
                PersonalAudience = own ? source.PersonalAudience : PersonalAudience,
                KnownEntryKeys = known ? KnownEntryKeys.Add(key) : KnownEntryKeys.Remove(key),
                InvalidatedEntryKeys = known ? InvalidatedEntryKeys.Remove(key) : InvalidatedEntryKeys.Add(key),
            };
        }

        internal static IntonerLayoutCatalogSnapshot FromCatalog(IntonerLayoutCatalogScope scope,
            IntonerLayoutCatalogDto catalog)
        {
            return new IntonerLayoutCatalogSnapshot(scope, true, catalog.OwnPersonalPublication,
                catalog.OwnPersonalPublicationRevision,
                IntonerLayoutPersonalAudienceSnapshot.FromDto(catalog.PersonalAudience),
                catalog.Entries.ToImmutableDictionary(entry => entry.ActivationKey));
        }
    }

    public sealed record IntonerLayoutPersonalAudienceSnapshot(
        IntonerLayoutPersonalAudience Audience,
        ImmutableArray<string> SelectedPairUIDs)
    {
        public static IntonerLayoutPersonalAudienceSnapshot Default { get; } = new(
            IntonerLayoutPersonalAudience.DirectPairs, ImmutableArray<string>.Empty);

        internal static IntonerLayoutPersonalAudienceSnapshot FromDto(IntonerLayoutPersonalAudienceDto? audience)
        {
            return audience is null
                ? Default
                : new IntonerLayoutPersonalAudienceSnapshot(audience.Audience,
                    audience.SelectedPairUIDs.Order(StringComparer.Ordinal).ToImmutableArray());
        }
    }
}