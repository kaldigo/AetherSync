using LightlessSync.Objects.Models;

namespace LightlessSync.Objects.Runtime;

internal sealed class AreaContainmentRule(
    NativePlacementQuery nativeQuery,
    PlacementEvaluationFactory evaluationFactory) : IPlacementRule
{
    public bool TryEvaluate(
        PlacementValidationContext context,
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        out PlacementEvaluation evaluation)
    {
        PlacementValidationStatus containmentStatus = nativeQuery.CheckPlacementAreaContainment(snapshot.Transform.Position);
        if (containmentStatus == PlacementValidationStatus.Invalid)
        {
            evaluation = evaluationFactory.Invalid(
                snapshot,
                PlacementIssueCode.OutsideHousingArea,
                "Furniture is outside the current housing placement area.");
            return true;
        }

        if (containmentStatus == PlacementValidationStatus.Unknown)
        {
            evaluation = evaluationFactory.Unknown(
                snapshot.Id,
                PlacementIssueCode.HousingAreaUnavailable,
                "Housing placement area containment is not available.");
            return true;
        }

        evaluation = default!;
        return false;
    }
}
