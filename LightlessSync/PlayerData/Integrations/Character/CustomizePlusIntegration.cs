using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class CustomizePlusIntegration(ICustomizePlusCharacterIpc ipc)
    : SingleFieldCharacterIntegration(FieldDefinition),
        IFrameworkCharacterApplyStep,
        IOptionalPluginWarningIntegration,
        IPluginStateCleanup
{
    private readonly ObjectStringCaptureSlot _captureSlot = new(FieldDefinition, ipc.CaptureScaleAsync, false);

    internal static readonly ObjectStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.CustomizePlus, 750,
        static data => data.CustomizePlusData);

    public override string DisplayName => "Customize+";

    public override bool IsRequiredForCharacterDataCapture => true;

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } =
        new("Customize+", PairChangeType.CustomizePlus);

    public IpcConnectionState IpcState => ipc.State;

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<CustomizePlusMessage>(message =>
            _captureSlot.InvalidateAddress(message.Address ?? nint.Zero));
        context.OnIntegrationReady(FieldDefinition.Type, () => _captureSlot.InvalidateAddress(nint.Zero));
        context.OnIntegrationDisabled(FieldDefinition.Type, _captureSlot.InvalidateClearAll);
    }

    public IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context)
    {
        var desired = context.DesiredValue;
        var receipts = context.EffectReceipts;
        var previousLease = context.Target.Lease;
        if (!receipts.TryGet<CustomizePlusEffectReceipt>(previousLease, out var previous) &&
            string.IsNullOrEmpty(desired) &&
            context.Target.ObjectKind == ObjectKind.Player)
        {
            var latest = receipts.Snapshot<CustomizePlusEffectReceipt>()
                .LastOrDefault(entry => entry.Lease.TargetKind == ObjectKind.Player);
            if (latest.Lease.IsValid)
            {
                previousLease = latest.Lease;
                previous = latest.Receipt;
            }
        }

        const string failure = "Customize+ rejected the profile apply IPC";
        var mutation = ipc.ReconcileOnFrameworkThread(context.Target.ObjectIndex, desired, previous?.ProfileId);
        if (mutation.Disposition != CustomizePlusMutationDisposition.Applied)
        {
            return mutation.Disposition switch
            {
                CustomizePlusMutationDisposition.Unavailable => IntegrationApplyResult.Unavailable(
                    mutation.ConnectionState,
                    $"Customize+ became unavailable during apply ({mutation.ConnectionState})"),
                CustomizePlusMutationDisposition.Rejected => IntegrationApplyResult.IpcCallFailed(failure),
                _ => IntegrationApplyResult.Retry(failure)
            };
        }

        if (string.IsNullOrEmpty(desired))
        {
            if (mutation.ProfileId.HasValue)
            {
                return IntegrationApplyResult.Retry("Customize+ returned a profile ID for an explicit clear");
            }

            return previous is null || receipts.Remove(previousLease, previous)
                ? IntegrationApplyResult.Applied()
                : IntegrationApplyResult.Retry("Customize+ receipt changed during explicit clear");
        }

        if (mutation.ProfileId is not { } profileId)
        {
            return IntegrationApplyResult.Retry("Customize+ acknowledged an apply without a cleanup profile ID");
        }

        receipts.Set(context.Target.Lease, new CustomizePlusEffectReceipt(profileId));
        return IntegrationApplyResult.Applied();
    }

    public async ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        var journal = context.EffectReceipts;
        var preparation =
            context.PrepareHandleCleanup<CustomizePlusEffectReceipt>(DisplayName, ipc.State, out var selected);
        if (preparation is { } completed)
        {
            return completed;
        }

        var completedAny = false;
        var retryRequired = false;
        foreach (var entry in selected)
        {
            var (effectCompleted, receiptRemoved) = await journal.RetireAfterAsync(entry.Lease, entry.Receipt,
                    receipt => ipc.TryRevertByIdAsync(receipt.ProfileId), cancellationToken)
                .ConfigureAwait(false);
            completedAny |= effectCompleted;
            retryRequired |= !effectCompleted || !receiptRemoved;
        }

        if (retryRequired)
        {
            return PairCleanupStepResult.Retry("Customize+ could not restore every selected profile");
        }

        return completedAny ? PairCleanupStepResult.Completed() : PairCleanupStepResult.NoOp();
    }
}
