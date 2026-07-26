namespace LightlessSync.Services.ModelDecimation.Engine;

internal enum CollapseCostStage : byte
{
    Estimate,
    Refined,
    Exact,
}

internal readonly record struct QueuedCollapse(
    double Cost,
    int Source,
    int Target,
    int SourceRevision,
    int TargetRevision,
    CollapseCostStage Stage)
{
    public static QueuedCollapse CreateEstimate(
        double cost,
        int source,
        int target,
        int sourceRevision,
        int targetRevision)
        => new(
            cost,
            source,
            target,
            sourceRevision,
            targetRevision,
            CollapseCostStage.Estimate);

    public bool NeedsRefinement => Stage == CollapseCostStage.Estimate;
    public bool HasExactCost => Stage == CollapseCostStage.Exact;

    public QueuedCollapse Refine(double cost)
        => this with
        {
            Cost = cost,
            Stage = CollapseCostStage.Refined,
        };

    public QueuedCollapse Complete(double cost)
        => this with { Cost = cost, Stage = CollapseCostStage.Exact };
}

internal sealed class CollapseQueue
{
    private const int Arity = 4;
    private const int InitialCapacity = 4;

    private QueuedCollapse[] _items = [];
    private int _count;

    public void Enqueue(QueuedCollapse item)
    {
        if (_count == _items.Length)
        {
            Array.Resize(ref _items, _items.Length == 0 ? InitialCapacity : _items.Length * 2);
        }

        MoveUp(item, _count++);
    }

    public bool TryDequeue(out QueuedCollapse item)
    {
        if (_count == 0)
        {
            item = default;
            return false;
        }

        item = _items[0];
        var last = _items[--_count];
        if (_count > 0)
        {
            MoveDown(last);
        }

        return true;
    }

    private void MoveUp(QueuedCollapse item, int index)
    {
        while (index > 0)
        {
            var parentIndex = (index - 1) / Arity;
            var parent = _items[parentIndex];
            if (Compare(item, parent) >= 0)
            {
                break;
            }

            _items[index] = parent;
            index = parentIndex;
        }

        _items[index] = item;
    }

    private void MoveDown(QueuedCollapse item)
    {
        var index = 0;
        while (true)
        {
            var firstChild = index * Arity + 1;
            if (firstChild >= _count)
            {
                break;
            }

            var minimumChild = firstChild;
            var childLimit = Math.Min(firstChild + Arity, _count);
            for (var child = firstChild + 1; child < childLimit; child++)
            {
                if (Compare(_items[child], _items[minimumChild]) < 0)
                {
                    minimumChild = child;
                }
            }

            if (Compare(item, _items[minimumChild]) <= 0)
            {
                break;
            }

            _items[index] = _items[minimumChild];
            index = minimumChild;
        }

        _items[index] = item;
    }

    private static int Compare(in QueuedCollapse left, in QueuedCollapse right)
    {
        var comparison = left.Cost.CompareTo(right.Cost);
        if (comparison != 0)
        {
            return comparison;
        }

        comparison = left.Source.CompareTo(right.Source);
        return comparison != 0 ? comparison : left.Target.CompareTo(right.Target);
    }
}
