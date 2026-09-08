using System.Diagnostics.CodeAnalysis;
using LightlessSync.Interop.Ipc;

namespace LightlessSync.PlayerData.Integrations;

internal sealed record MoodlesEffectReceipt(string Baseline, string? LastApplied);

internal interface IRetainedEffectReceipt
{
}

internal sealed record GlamourerEffectReceipt(int ObjectIndex, string? TargetDisplayName) : IRetainedEffectReceipt;

internal sealed record CustomizePlusEffectReceipt(Guid ProfileId) : IRetainedEffectReceipt;

internal sealed record PulsarEffectReceipt(PulsarPlaybackHandle Handle) : IRetainedEffectReceipt;

/// <summary>Stores the information needed to undo plugin changes for each target.</summary>
internal sealed class PairIntegrationEffectReceipts
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(PairTargetIncarnationLease Lease, Type ReceiptType), object> _receipts = [];

    public void Set<TReceipt>(PairTargetIncarnationLease lease, TReceipt receipt) where TReceipt : class
    {
        lock (_gate)
        {
            _receipts[(lease, typeof(TReceipt))] = receipt;
        }
    }

    public bool TryGet<TReceipt>(PairTargetIncarnationLease lease, [NotNullWhen(true)] out TReceipt? receipt)
        where TReceipt : class
    {
        lock (_gate)
        {
            if (_receipts.TryGetValue((lease, typeof(TReceipt)), out var value))
            {
                receipt = (TReceipt)value;
                return true;
            }

            receipt = null;
            return false;
        }
    }

    public bool Remove<TReceipt>(PairTargetIncarnationLease lease, TReceipt expected) where TReceipt : class
    {
        lock (_gate)
        {
            var key = (lease, typeof(TReceipt));
            return _receipts.TryGetValue(key, out var current) &&
                   ReferenceEquals(current, expected) &&
                   _receipts.Remove(key);
        }
    }

    public async ValueTask<(bool EffectCompleted, bool ReceiptRemoved)> RetireAfterAsync<TReceipt>(
        PairTargetIncarnationLease lease, TReceipt receipt, Func<TReceipt, ValueTask<bool>> completeEffect,
        CancellationToken cancellationToken) where TReceipt : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var completed = await completeEffect(receipt).ConfigureAwait(false);
        var removed = completed && Remove(lease, receipt);
        cancellationToken.ThrowIfCancellationRequested();
        return (completed, removed);
    }

    public IReadOnlyList<(PairTargetIncarnationLease Lease, TReceipt Receipt)> Snapshot<TReceipt>()
        where TReceipt : class
    {
        lock (_gate)
        {
            return _receipts.Where(entry => entry.Key.ReceiptType == typeof(TReceipt))
                .OrderBy(static entry => (int)entry.Key.Lease.TargetKind)
                .ThenBy(static entry => entry.Key.Lease.Incarnation)
                .Select(static entry => (entry.Key.Lease, (TReceipt)entry.Value))
                .ToArray();
        }
    }

    public void AbandonAddressScopedTarget(PairTargetIncarnationLease lease)
    {
        lock (_gate)
        {
            foreach (var key in _receipts.Keys
                         .Where(key => key.Lease == lease && _receipts[key] is not IRetainedEffectReceipt)
                         .ToArray())
            {
                _receipts.Remove(key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _receipts.Clear();
        }
    }
}
