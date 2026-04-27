using System;

namespace Nanomesh;

public partial class DecimateModifier
{
    [Flags]
    public enum VertexPolicy : byte
    {
        None = 0,
        HardLock = 1 << 0,
        SoftProtect = 1 << 1,
        Priority = 1 << 2,
    }

    public class EdgeCollapse : IComparable<EdgeCollapse>, IEquatable<EdgeCollapse>
    {
        public int posA;
        public int posB;
        public Vector3 result;
        public double error;
        public int HeapIndex = -1;
        public long HeapSequence;
        public int CachedVersionA = -1;
        public int CachedVersionB = -1;
        public PairConstraintState CachedConstraintState = PairConstraintState.Unknown;
        public double CachedMaxAttributePenalty;
        public bool CachedHasEdgeAttributes;

        private double _weight = -1;

        public ref double Weight => ref _weight;

        public void SetWeight(double weight)
        {
            _weight = weight;
        }

        public EdgeCollapse(int posA, int posB)
        {
            this.posA = posA;
            this.posB = posB;
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var min = posA < posB ? posA : posB;
                var max = posA < posB ? posB : posA;
                return HashCode.Combine(min, max);
            }
        }

        public override bool Equals(object? obj)
        {
            return obj is EdgeCollapse other && Equals(other);
        }

        public bool Equals(EdgeCollapse? pc)
        {
            if (ReferenceEquals(pc, null))
            {
                return false;
            }

            if (ReferenceEquals(this, pc))
            {
                return true;
            }

            return (posA == pc.posA && posB == pc.posB) || (posA == pc.posB && posB == pc.posA);
        }

        public int CompareTo(EdgeCollapse? other)
        {
            if (ReferenceEquals(other, null))
            {
                return 1;
            }

            return error > other.error ? 1 : error < other.error ? -1 : 0;
        }

        public static bool operator >(EdgeCollapse x, EdgeCollapse y)
        {
            return x.error > y.error;
        }

        public static bool operator >=(EdgeCollapse x, EdgeCollapse y)
        {
            return x.error >= y.error;
        }

        public static bool operator <(EdgeCollapse x, EdgeCollapse y)
        {
            return x.error < y.error;
        }

        public static bool operator <=(EdgeCollapse x, EdgeCollapse y)
        {
            return x.error <= y.error;
        }

        public override string ToString()
        {
            return $"<A:{posA} B:{posB} error:{error} topology:{_weight}>";
        }
    }

    public enum PairConstraintState : byte
    {
        Unknown = 0,
        Allowed = 1,
        BoneWeights = 2,
        Topology = 3,
        Protected = 4,
    }
}