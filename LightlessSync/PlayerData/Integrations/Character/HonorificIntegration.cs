using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class HonorificIntegration(IHonorificCharacterIpc ipc)
    : SingleFieldCharacterIntegration(FieldDefinition),
        IOptionalPluginWarningIntegration,
        IFrameworkCharacterApplyStep,
        IPluginStateCleanup
{
    private readonly PlayerStringCaptureSlot _captureSlot = new(FieldDefinition, ipc.CaptureTitleAsync);

    internal static readonly PlayerStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.Honorific, 500,
        static data => data.HonorificData, static (data, value) => data.HonorificData = value, true);

    public override string DisplayName => "Honorific";

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } =
        new("Honorific", FieldDefinition.Type);

    public IpcConnectionState IpcState => ipc.State;

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<HonorificMessage>(message => _captureSlot.Invalidate(message.NewHonorificTitle));
        context.OnIntegrationReady(FieldDefinition.Type, () => _captureSlot.Invalidate());
        context.OnIntegrationDisabled(FieldDefinition.Type, () => _captureSlot.Invalidate(string.Empty));
    }

    public IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context)
    {
        if (!ipc.TryApplyOnFrameworkThread(context.Target.ObjectIndex, context.DesiredValue))
        {
            return IntegrationApplyResult.IpcCallFailed($"{DisplayName} rejected apply IPC");
        }

        context.EffectReceipts.Set(context.Target.Lease, this);
        return IntegrationApplyResult.Applied();
    }

    public ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        return context.RestoreCurrentTargetEffectAsync<HonorificIntegration>(DisplayName, () => ipc.State,
            (target, _) => ipc.TryClearOnFrameworkThread(target.ObjectIndex)
                ? PairCleanupStepResult.Completed()
                : PairCleanupStepResult.Retry($"{DisplayName} rejected cleanup IPC"), cancellationToken);
    }
}