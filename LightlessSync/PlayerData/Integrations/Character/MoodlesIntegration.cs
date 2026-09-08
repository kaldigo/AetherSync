using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class MoodlesIntegration(IMoodlesCharacterIpc ipc) : SingleFieldCharacterIntegration(FieldDefinition),
    IFrameworkCharacterApplyStep,
    IOptionalPluginWarningIntegration,
    IPluginStateCleanup
{
    private readonly MoodlesCaptureSlot _captureSlot = new(ipc);

    internal static readonly PlayerStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.Moodles, 250,
        static data => data.MoodlesData, static (data, value) => data.MoodlesData = value, true);

    public override string DisplayName => "Moodles";

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } = new("Moodles", PairChangeType.Moodles);

    public IpcConnectionState IpcState => ipc.State;

    public IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context)
    {
        var target = context.Target;
        if (!context.EffectReceipts.TryGet<MoodlesEffectReceipt>(target.Lease, out var applied))
        {
            var baseline = ipc.GetStatusOnFrameworkThread(target.Address);
            if (baseline is null)
            {
                return IntegrationApplyResult.IpcCallFailed("Moodles could not capture the original status");
            }

            applied = new MoodlesEffectReceipt(baseline, null);
            context.EffectReceipts.Set(target.Lease, applied);
        }

        if (!ipc.TrySetStatusOnFrameworkThread(target.Address, context.DesiredValue))
        {
            return IntegrationApplyResult.IpcCallFailed("Moodles rejected the status apply IPC");
        }

        // Moodles does not report whether Set changed anything. Save the value read
        // afterward when available; otherwise save the requested value so cleanup
        // still knows that Set may have succeeded.
        var observed = ipc.GetStatusOnFrameworkThread(target.Address) ?? context.DesiredValue;
        context.EffectReceipts.Set(target.Lease, applied with { LastApplied = observed });

        return IntegrationApplyResult.Applied();
    }

    public ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context, CancellationToken cancellationToken)
    {
        return context.RestoreCurrentTargetEffectAsync<MoodlesEffectReceipt>(DisplayName, () => ipc.State,
            (target, applied) =>
            {
                var current = ipc.GetStatusOnFrameworkThread(target.Address);
                if (current is null)
                {
                    return PairCleanupStepResult.Retry(
                        "Moodles could not read the current status for conditional cleanup");
                }

                if (!string.Equals(current, applied.LastApplied, StringComparison.Ordinal))
                {
                    return PairCleanupStepResult.NoOp();
                }

                return ipc.TrySetStatusOnFrameworkThread(target.Address, applied.Baseline)
                    ? PairCleanupStepResult.Completed()
                    : PairCleanupStepResult.Retry("Moodles rejected baseline restoration");
            }, cancellationToken, static receipt => receipt.LastApplied is not null,
            context.ReleasesStructuralSources
                ? UnavailableCurrentTargetCleanupPolicy.DropAnyUnavailableState
                : UnavailableCurrentTargetCleanupPolicy.RetainReceipt);
    }

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<MoodlesMessage>(message => _captureSlot.InvalidateAddress(message.Address));
        context.OnIntegrationReady(PairChangeType.Moodles, _captureSlot.InvalidateAll);
        context.OnIntegrationDisabled(PairChangeType.Moodles, _captureSlot.InvalidateClear);
    }

    private sealed class MoodlesCaptureSlot(IMoodlesCharacterIpc ipc)
        : LocalCaptureSlot(FieldDefinition.DebounceMilliseconds)
    {
        private HashSet<nint> _activeAddresses = new(8);
        private HashSet<nint> _pendingAddresses = new(8);
        private bool _activeCapturesAll;
        private bool _pendingCapturesAll;
        private bool _activeClears;
        private bool _pendingClears;

        public void InvalidateAddress(nint address)
        {
            lock (Gate)
            {
                _pendingClears = false;
                if (!_pendingCapturesAll)
                {
                    _pendingAddresses.Add(address);
                }

                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        public void InvalidateAll()
        {
            lock (Gate)
            {
                _pendingClears = false;
                _pendingCapturesAll = true;
                _pendingAddresses.Clear();
                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        public void InvalidateClear()
        {
            lock (Gate)
            {
                _pendingClears = true;
                _pendingCapturesAll = false;
                _pendingAddresses.Clear();
                MarkPendingUnderLock(DateTimeOffset.UtcNow);
            }

            NotifyPending();
        }

        protected override void MovePendingToActiveUnderLock()
        {
            (_activeAddresses, _pendingAddresses) = (_pendingAddresses, _activeAddresses);
            _pendingAddresses.Clear();
            _activeCapturesAll = _pendingCapturesAll;
            _pendingCapturesAll = false;
            _activeClears = _pendingClears;
            _pendingClears = false;
        }

        protected override void MergeActiveIntoPendingUnderLock()
        {
            if (_pendingClears)
            {
                return;
            }

            if (_activeClears)
            {
                if (!HasPendingUnderLock)
                {
                    _pendingClears = true;
                    _pendingCapturesAll = false;
                    _pendingAddresses.Clear();
                }

                return;
            }

            if (_pendingCapturesAll)
            {
                return;
            }

            if (_activeCapturesAll)
            {
                _pendingCapturesAll = true;
                _pendingAddresses.Clear();
                return;
            }

            _pendingAddresses.UnionWith(_activeAddresses);
        }

        protected override void ClearActiveUnderLock()
        {
            _activeAddresses.Clear();
            _activeCapturesAll = false;
            _activeClears = false;
        }

        protected override ValueTask<LocalCaptureResult> CaptureActiveCoreAsync(LocalCaptureContext context,
            CancellationToken cancellationToken)
        {
            if (_activeClears)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(new LocalCaptureResult(FieldDefinition.CreatePatch(string.Empty)));
            }

            return CaptureAsync(_activeCapturesAll, _activeAddresses, context, cancellationToken);
        }

        public override ValueTask<LocalCaptureResult> CaptureFullAsync(ObjectKindSet capturableObjectKinds,
            LocalCaptureContext context, CancellationToken cancellationToken)
        {
            return CaptureAsync(true, null, context, cancellationToken);
        }

        private async ValueTask<LocalCaptureResult> CaptureAsync(bool captureAll, IReadOnlySet<nint>? addresses,
            LocalCaptureContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var addressesSelectOnlyOwnedObjects = !captureAll && addresses is not null;
            if (addressesSelectOnlyOwnedObjects)
            {
                foreach (var address in addresses!)
                {
                    if (!context.TryResolveAddress(address, out var kind) || kind == ObjectKind.Player)
                    {
                        addressesSelectOnlyOwnedObjects = false;
                        break;
                    }
                }
            }

            if (addressesSelectOnlyOwnedObjects ||
                !context.TryGetTargetAddress(ObjectKind.Player, out var player) ||
                player == nint.Zero)
            {
                return LocalCaptureResult.Empty;
            }

            return new LocalCaptureResult(
                FieldDefinition.CreatePatch(await ipc.CaptureStatusAsync(player, cancellationToken).ConfigureAwait(false)));
        }
    }
}
