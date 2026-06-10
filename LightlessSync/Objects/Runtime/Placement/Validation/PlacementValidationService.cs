using LightlessSync.Objects.Models;

namespace LightlessSync.Objects.Runtime;

internal sealed class PlacementValidationService(
    IObjectHousingModePolicy housingModePolicy,
    PlacementValidationContextBuilder contextBuilder,
    PlacementRuleRunner ruleRunner,
    AttachmentHierarchyRule attachmentHierarchyRule,
    PlacementEvaluationFactory evaluationFactory)
{
    private static readonly IReadOnlyDictionary<Guid, PlacementEvaluation> EmptyEvaluations =
        new Dictionary<Guid, PlacementEvaluation>();

    private readonly Dictionary<Guid, CachedEvaluation> _cache = [];
    private readonly List<Guid> _staleCacheIds = [];

    public void ClearCache()
    {
        _cache.Clear();
        _staleCacheIds.Clear();
    }

    public IReadOnlyDictionary<Guid, PlacementEvaluation> Evaluate(
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots)
    {
        ObjectHousingModeState state = housingModePolicy.GetState();
        if (!state.IsHousingMode)
        {
            _cache.Clear();
            return EmptyEvaluations;
        }

        PlacementValidationContext context = contextBuilder.Build(localSnapshots, boundsSnapshots);
        Dictionary<Guid, PlacementEvaluation> evaluations = [];
        HashSet<Guid> evaluatedIds = [];
        foreach (ObjectSnapshot snapshot in localSnapshots)
        {
            if (snapshot.Kind != ObjectKind.Furniture)
            {
                continue;
            }

            evaluatedIds.Add(snapshot.Id);
            if (!context.TryGetBounds(snapshot.Id, out ObjectBoundsSnapshot boundsSnapshot))
            {
                evaluations[snapshot.Id] = evaluationFactory.Unknown(
                    snapshot.Id,
                    PlacementIssueCode.BoundsUnavailable,
                    "Furniture bounds are not available yet.");
                continue;
            }

            EvaluationCacheKey cacheKey = new(state, snapshot, boundsSnapshot, context.FootprintSignature, context.AttachmentSignature);
            if (_cache.TryGetValue(snapshot.Id, out CachedEvaluation cached)
                && cached.Key == cacheKey)
            {
                evaluations[snapshot.Id] = cached.Evaluation;
                continue;
            }

            PlacementEvaluation evaluation = ruleRunner.Evaluate(context, snapshot, boundsSnapshot);
            StoreCacheEntry(snapshot.Id, cacheKey, evaluation);
            evaluations[snapshot.Id] = evaluation;
        }

        attachmentHierarchyRule.Apply(context, evaluations);
        RemoveStaleCacheEntries(evaluatedIds);
        return evaluations;
    }

    private void RemoveStaleCacheEntries(IReadOnlySet<Guid> evaluatedIds)
    {
        _staleCacheIds.Clear();
        foreach (Guid cachedId in _cache.Keys)
        {
            if (!evaluatedIds.Contains(cachedId))
            {
                _staleCacheIds.Add(cachedId);
            }
        }

        foreach (Guid cachedId in _staleCacheIds)
        {
            _cache.Remove(cachedId);
        }

        _staleCacheIds.Clear();
    }

    private void StoreCacheEntry(Guid objectId, EvaluationCacheKey cacheKey, PlacementEvaluation evaluation)
    {
        if (!CanCache(evaluation))
        {
            _cache.Remove(objectId);
            return;
        }

        _cache[objectId] = new CachedEvaluation(cacheKey, evaluation);
    }

    private static bool CanCache(PlacementEvaluation evaluation)
    {
        if (evaluation.Status == PlacementValidationStatus.Unknown)
        {
            return false;
        }

        foreach (PlacementValidationIssue issue in evaluation.Issues)
        {
            if (IsTransientIssue(issue.Code))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTransientIssue(PlacementIssueCode issueCode)
        => issueCode is PlacementIssueCode.MissingPlacementSurface
            or PlacementIssueCode.WallSurfaceUnavailable
            or PlacementIssueCode.HousingAreaUnavailable;

    private readonly record struct EvaluationCacheKey(
        ObjectHousingModeState State,
        ObjectSnapshot Snapshot,
        ObjectBoundsSnapshot BoundsSnapshot,
        int FootprintSignature,
        int AttachmentSignature);

    private readonly record struct CachedEvaluation(
        EvaluationCacheKey Key,
        PlacementEvaluation Evaluation);
}
