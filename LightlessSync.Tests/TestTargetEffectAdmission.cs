using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.Tests
{
    internal delegate bool TestApplyTargetExecutor(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded);

    internal delegate ValueTask<bool> TestCleanupTargetExecutor(PairTarget target, Action<PairTarget> action,
        CancellationToken cancellationToken);

    /// <summary>
    /// Test helper that validates a target and prevents replacement while an effect runs.
    /// PairHandler and PairOwnedObjectHandler perform this work in production.
    /// </summary>
    internal sealed class TestTargetAuthority : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<ObjectKind, PairTargetIncarnationLease> _currentTargets = [];
        private long _nextIncarnation;
        private bool _disposed;

        public TestTargetAuthority()
        {
            HandlerLease = new PairHandlerRealizationLease(Guid.NewGuid());
            PenumbraSession = new PairPenumbraSession();
        }

        public PairHandlerRealizationLease HandlerLease { get; }

        public PairIntegrationEffectReceipts EffectReceipts { get; } = new();

        public PairPenumbraSession PenumbraSession { get; }

        public PairTargetIncarnationLease BeginTarget(ObjectKind objectKind)
        {
            if (!Enum.IsDefined(objectKind))
            {
                throw new ArgumentOutOfRangeException(nameof(objectKind));
            }

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var lease = new PairTargetIncarnationLease(HandlerLease.SessionId, objectKind, checked(++_nextIncarnation));
                _currentTargets[objectKind] = lease;
                return lease;
            }
        }

        public bool IsHandlerCurrent(PairHandlerRealizationLease lease)
        {
            lock (_gate)
            {
                return !_disposed && lease == HandlerLease;
            }
        }

        public bool IsCurrent(PairTargetIncarnationLease lease)
        {
            lock (_gate)
            {
                return !_disposed && _currentTargets.TryGetValue(lease.TargetKind, out var current) && current == lease;
            }
        }

        public bool Retire(PairTargetIncarnationLease lease)
        {
            lock (_gate)
            {
                return !_disposed &&
                       _currentTargets.TryGetValue(lease.TargetKind, out var current) &&
                       current == lease &&
                       _currentTargets.Remove(lease.TargetKind);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _currentTargets.Clear();
            }

            EffectReceipts.Clear();
            PenumbraSession.Dispose();
        }
    }

    internal sealed class TestTargetEffectAdmission : IPairTargetEffectAdmission
    {
        private readonly TestTargetAuthority _authority;
        private readonly Func<PairTarget, bool>? _isApplyCurrent;
        private readonly TestApplyTargetExecutor? _executeApply;
        private readonly Func<PairTarget, CancellationToken, ValueTask<bool>>? _isCleanupCurrent;
        private readonly TestCleanupTargetExecutor? _executeCleanup;
        private readonly Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>>? _redrawBarrier;

        private TestTargetEffectAdmission(TestTargetAuthority authority, Func<PairTarget, bool>? isApplyCurrent,
            TestApplyTargetExecutor? executeApply, Func<PairTarget, CancellationToken, ValueTask<bool>>? isCleanupCurrent,
            TestCleanupTargetExecutor? executeCleanup,
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>>? redrawBarrier)
        {
            _authority = authority;
            _isApplyCurrent = isApplyCurrent;
            _executeApply = executeApply;
            _isCleanupCurrent = isCleanupCurrent;
            _executeCleanup = executeCleanup;
            _redrawBarrier = redrawBarrier;
        }

        public static TestTargetEffectAdmission For(TestTargetAuthority authority,
            Func<PairTarget, bool>? isApplyCurrent = null, TestApplyTargetExecutor? executeApply = null,
            Func<PairTarget, CancellationToken, ValueTask<bool>>? isCleanupCurrent = null,
            TestCleanupTargetExecutor? executeCleanup = null,
            Func<PairCleanupContext, CancellationToken, ValueTask<PairCleanupStepResult>>? redrawBarrier = null)
        {
            return new TestTargetEffectAdmission(authority, isApplyCurrent, executeApply, isCleanupCurrent, executeCleanup,
                redrawBarrier);
        }

        public static PairTargetIncarnationLease BeginTarget(TestTargetAuthority authority, ObjectKind objectKind)
        {
            return authority.BeginTarget(objectKind);
        }

        public static bool IsCurrent(TestTargetAuthority authority, PairTargetIncarnationLease lease)
        {
            return authority.IsCurrent(lease);
        }

        public static bool Retire(TestTargetAuthority authority, PairTargetIncarnationLease lease)
        {
            return authority.Retire(lease);
        }

        public static PairIntegrationEffectReceipts Effects(TestTargetAuthority authority)
        {
            return authority.EffectReceipts;
        }

        public static PairPenumbraSession Penumbra(TestTargetAuthority authority)
        {
            return authority.PenumbraSession;
        }

        public bool IsHandlerLifetimeCurrent(PairHandlerRealizationLease handlerLease)
        {
            return _authority.IsHandlerCurrent(handlerLease);
        }

        private bool IsApplyTargetCurrentOnFrameworkThread(PairTarget target)
        {
            return _isApplyCurrent?.Invoke(target) ?? _authority.IsCurrent(target.Lease);
        }

        public bool ExecuteApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
            CancellationToken cancellationToken, out bool actionSucceeded)
        {
            if (_executeApply is not null)
            {
                return _executeApply(target, action, cancellationToken, out actionSucceeded);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsApplyTargetCurrentOnFrameworkThread(target))
            {
                actionSucceeded = false;
                return false;
            }

            actionSucceeded = action(target);
            return true;
        }

        public ValueTask<bool> ExecuteCleanupTargetAsync(PairTarget target, Action<PairTarget>? action,
            CancellationToken cancellationToken)
        {
            if (action is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _isCleanupCurrent?.Invoke(target, cancellationToken) ??
                       ValueTask.FromResult(_authority.IsCurrent(target.Lease));
            }

            if (_executeCleanup is not null)
            {
                return _executeCleanup(target, action, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!_authority.IsCurrent(target.Lease))
            {
                return ValueTask.FromResult(false);
            }

            action(target);
            return ValueTask.FromResult(true);
        }

        public ValueTask<PairCleanupStepResult> RunCleanupRedrawBarrierAsync(PairCleanupContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _redrawBarrier?.Invoke(context, cancellationToken) ??
                   ValueTask.FromResult(PairCleanupStepResult.Completed());
        }
    }
}