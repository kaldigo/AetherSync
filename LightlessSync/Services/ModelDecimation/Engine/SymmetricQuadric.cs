using System.Numerics;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal struct SymmetricQuadric
{
    private double _m00;
    private double _m01;
    private double _m02;
    private double _m03;
    private double _m11;
    private double _m12;
    private double _m13;
    private double _m22;
    private double _m23;
    private double _m33;

    public double Weight { get; private set; }

    public static SymmetricQuadric FromPlane(Vector3 normal, double distance, double weight)
    {
        var x = (double)normal.X;
        var y = (double)normal.Y;
        var z = (double)normal.Z;
        var d = distance;
        return new SymmetricQuadric
        {
            _m00 = x * x * weight,
            _m01 = x * y * weight,
            _m02 = x * z * weight,
            _m03 = x * d * weight,
            _m11 = y * y * weight,
            _m12 = y * z * weight,
            _m13 = y * d * weight,
            _m22 = z * z * weight,
            _m23 = z * d * weight,
            _m33 = d * d * weight,
            Weight = weight,
        };
    }

    public static SymmetricQuadric FromPoint(Vector3 point, double weight)
        => new()
        {
            _m00 = weight,
            _m03 = -point.X * weight,
            _m11 = weight,
            _m13 = -point.Y * weight,
            _m22 = weight,
            _m23 = -point.Z * weight,
            _m33 = Vector3.Dot(point, point) * weight,
            Weight = weight,
        };

    public readonly double Evaluate(Vector3 point)
    {
        var x = (double)point.X;
        var y = (double)point.Y;
        var z = (double)point.Z;
        return (_m00 * x * x)
             + (2d * _m01 * x * y)
             + (2d * _m02 * x * z)
             + (2d * _m03 * x)
             + (_m11 * y * y)
             + (2d * _m12 * y * z)
             + (2d * _m13 * y)
             + (_m22 * z * z)
             + (2d * _m23 * z)
             + _m33;
    }

    public static SymmetricQuadric operator +(in SymmetricQuadric left, in SymmetricQuadric right)
        => new()
        {
            _m00 = left._m00 + right._m00,
            _m01 = left._m01 + right._m01,
            _m02 = left._m02 + right._m02,
            _m03 = left._m03 + right._m03,
            _m11 = left._m11 + right._m11,
            _m12 = left._m12 + right._m12,
            _m13 = left._m13 + right._m13,
            _m22 = left._m22 + right._m22,
            _m23 = left._m23 + right._m23,
            _m33 = left._m33 + right._m33,
            Weight = left.Weight + right.Weight,
        };
}
