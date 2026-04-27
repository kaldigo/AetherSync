using System.Collections.Generic;

namespace Nanomesh;

public partial class DecimateModifier
{
    private sealed class EdgeComparer : IComparer<EdgeCollapse>
    {
        public int Compare(EdgeCollapse x, EdgeCollapse y)
        {
            return x.CompareTo(y);
        }
    }
}