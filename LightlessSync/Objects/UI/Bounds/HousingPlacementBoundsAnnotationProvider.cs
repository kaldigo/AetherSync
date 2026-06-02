using Dalamud.Interface;
using LightlessSync.Objects.Runtime;

namespace LightlessSync.Objects.UI.Bounds;

internal sealed class HousingPlacementBoundsAnnotationProvider
{
    private const BoundsAnnotationCorner DefaultCorner = BoundsAnnotationCorner.BottomRight;

    public void Append(
        IReadOnlyDictionary<Guid, HousingPlacementEvaluation> evaluations,
        ICollection<BoundsAnnotation> annotations)
    {
        foreach (KeyValuePair<Guid, HousingPlacementEvaluation> entry in evaluations)
        {
            HousingPlacementEvaluation evaluation = entry.Value;
            if (evaluation.Status != HousingPlacementStatus.Invalid)
            {
                continue;
            }

            annotations.Add(new BoundsAnnotation(
                evaluation.ObjectId,
                DefaultCorner,
                FontAwesomeIcon.Exclamation,
                EditorColors.HousingPlacementInvalid,
                "Invalid housing placement",
                evaluation.Message));
        }
    }
}
