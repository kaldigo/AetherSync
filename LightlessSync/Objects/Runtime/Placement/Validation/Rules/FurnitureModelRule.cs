using LightlessSync.Objects.Models;

namespace LightlessSync.Objects.Runtime;

internal sealed class FurnitureModelRule(PlacementEvaluationFactory evaluationFactory) : IPlacementRule
{
    public bool TryEvaluate(
        PlacementValidationContext context,
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        out PlacementEvaluation evaluation)
    {
        if (snapshot.Model is not FurnitureModel furnitureModel
            || string.IsNullOrWhiteSpace(furnitureModel.SharedGroupPath))
        {
            evaluation = evaluationFactory.Invalid(
                snapshot,
                PlacementIssueCode.InvalidFurnitureModel,
                "Housing mode requires a valid furniture shared group path.");
            return true;
        }

        if (!context.TryGetMetadata(snapshot.Id, out _))
        {
            evaluation = evaluationFactory.Unknown(
                snapshot.Id,
                PlacementIssueCode.MissingFurnitureMetadata,
                "Furniture housing metadata is not available.");
            return true;
        }

        evaluation = default!;
        return false;
    }
}
