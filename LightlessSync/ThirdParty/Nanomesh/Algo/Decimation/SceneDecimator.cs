using System.Collections.Generic;
using System.Linq;

namespace Nanomesh;

public class SceneDecimator
{
    private sealed class ModifierAndOccurrences
    {
        public int Occurrences = 1;
        public DecimateModifier Modifier = new();
    }

    private Dictionary<ConnectedMesh, ModifierAndOccurrences> _modifiers = [];
    private int _faceCount;
    private int _initialFaceCount;

    public void Initialize(IEnumerable<ConnectedMesh> meshes)
    {
        _modifiers = [];
        _faceCount = 0;
        _initialFaceCount = 0;

        foreach (var mesh in meshes)
        {
            if (_modifiers.TryGetValue(mesh, out var modifier))
            {
                modifier.Occurrences++;
            }
            else
            {
                modifier = new ModifierAndOccurrences();
                _modifiers.Add(mesh, modifier);
                modifier.Modifier.Initialize(mesh);
            }

            _faceCount += mesh.FaceCount;
        }

        _initialFaceCount = _faceCount;
    }

    public void DecimateToRatio(float targetTriangleRatio)
    {
        targetTriangleRatio = MathF.Clamp(targetTriangleRatio, 0f, 1f);
        DecimateToPolycount((int)MathF.Round(targetTriangleRatio * _initialFaceCount));
    }

    public void DecimatePolycount(int polycount)
    {
        DecimateToPolycount((int)MathF.Round(_initialFaceCount - polycount));
    }

    public void DecimateToPolycount(int targetTriangleCount)
    {
        if (_modifiers.Count == 0 || _faceCount <= targetTriangleCount)
        {
            return;
        }

        while (_faceCount > targetTriangleCount)
        {
            var pair = _modifiers.OrderBy(x => x.Value.Modifier.GetMinimumError()).First();
            var facesBefore = pair.Key.FaceCount;
            pair.Value.Modifier.Iterate();

            if (facesBefore == pair.Key.FaceCount)
            {
                break;
            }

            _faceCount -= (facesBefore - pair.Key.FaceCount) * pair.Value.Occurrences;
        }
    }
}