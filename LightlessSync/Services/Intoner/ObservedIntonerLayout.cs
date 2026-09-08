using LightlessSync.API.Dto.Intoner;
using LightlessSync.FileCache;
using System.Collections.Immutable;
using IntonerApi = Intoner.Objects.Api;

namespace LightlessSync.Services.Intoner
{
    /// <summary>
    /// An Intoner source and the lease keeping its files in the cache.
    /// After a reload, we can verify and pin its files without yet knowing which publication it matches.
    /// </summary>
    internal sealed class ObservedIntonerLayout : IDisposable
    {
        private IDisposable? _resources;

        private ObservedIntonerLayout(IntonerApi.TemporarySourceInfo source, IDisposable? resources,
            IntonerLayoutRefDto? appliedLayout, string? verificationProblem)
        {
            Source = source;
            _resources = resources;
            AppliedLayout = appliedLayout;
            VerificationProblem = verificationProblem;
        }

        internal IntonerApi.TemporarySourceInfo Source { get; private set; }
        internal IntonerLayoutRefDto? AppliedLayout { get; private set; }
        internal string? VerificationProblem { get; }
        internal bool CanAdopt => VerificationProblem is null;

        internal static ObservedIntonerLayout Accept(IntonerApi.TemporarySourceInfo source, PreparedIntonerLayout prepared)
        {
            return new ObservedIntonerLayout(source, prepared, prepared.LayoutRef, null);
        }

        internal static ObservedIntonerLayout Recover(IntonerApi.TemporarySourceInfo source, ObservedIntonerLayout? previous,
            bool hostChanged, IManagedCachePathLeaseProvider leases)
        {
            if (previous is { CanAdopt: true } && SourceContentEquals(source, previous.Source))
            {
                previous.Source = source;
                if (hostChanged)
                {
                    previous.AppliedLayout = null;
                }

                return previous;
            }

            var localPaths = GetLocalFilePaths(source);
            if (localPaths.Length == 0)
            {
                return new ObservedIntonerLayout(source, null, null, null);
            }

            if (leases.TryAcquireVerified(localPaths, out var lease) && lease is not null)
            {
                return new ObservedIntonerLayout(source, lease, null, null);
            }

            return new ObservedIntonerLayout(source, null, null,
                $"Intoner source {source.SourceId} references a managed-cache file that could not be pinned and verified.");
        }

        internal bool Matches(PreparedIntonerLayout candidate)
        {
            return SourceContentEquals(Source, candidate);
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _resources, null)?.Dispose();
        }

        private static bool SourceContentEquals(IntonerApi.TemporarySourceInfo observed, PreparedIntonerLayout prepared)
        {
            return SourceContentEquals(observed.Name, observed.Objects, observed.Collections, prepared.Name,
                prepared.Objects, prepared.Collections);
        }

        private static bool SourceContentEquals(IntonerApi.TemporarySourceInfo observed,
            IntonerApi.TemporarySourceInfo previous)
        {
            return SourceContentEquals(observed.Name, observed.Objects, observed.Collections, previous.Name,
                previous.Objects, previous.Collections);
        }

        private static bool SourceContentEquals(string leftName, IReadOnlyList<IntonerApi.WorldObject> leftObjects,
            IReadOnlyList<IntonerApi.TemporaryObjectCollection> leftCollections, string rightName,
            IReadOnlyList<IntonerApi.WorldObject> rightObjects,
            IReadOnlyList<IntonerApi.TemporaryObjectCollection> rightCollections)
        {
            if (!string.Equals(leftName, rightName, StringComparison.Ordinal) ||
                !leftObjects.SequenceEqual(rightObjects) ||
                leftCollections.Count != rightCollections.Count)
            {
                return false;
            }

            for (var index = 0; index < leftCollections.Count; index++)
            {
                var left = leftCollections[index];
                var right = rightCollections[index];
                if (!string.Equals(left.CollectionId, right.CollectionId, StringComparison.Ordinal) ||
                    !string.Equals(left.Name, right.Name, StringComparison.Ordinal) ||
                    left.Redirects.Count != right.Redirects.Count)
                {
                    return false;
                }

                for (var redirectIndex = 0; redirectIndex < left.Redirects.Count; redirectIndex++)
                {
                    var leftRedirect = left.Redirects[redirectIndex];
                    var rightRedirect = right.Redirects[redirectIndex];
                    if (!string.Equals(leftRedirect.RequestedPath, rightRedirect.RequestedPath, StringComparison.Ordinal) ||
                        leftRedirect.Replacement.Kind != rightRedirect.Replacement.Kind ||
                        !string.Equals(leftRedirect.Replacement.Path, rightRedirect.Replacement.Path,
                            StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static ImmutableArray<string> GetLocalFilePaths(IntonerApi.TemporarySourceInfo source)
        {
            return source.Collections.SelectMany(static collection => collection.Redirects)
                .Where(static redirect =>
                    redirect.Replacement.Kind == IntonerApi.TemporaryCollectionReplacementKind.LocalFile)
                .Select(static redirect => redirect.Replacement.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToImmutableArray();
        }
    }
}