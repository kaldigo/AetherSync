using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class SimpleHeelsIntegration(ISimpleHeelsCharacterIpc ipc)
    : SingleFieldCharacterIntegration(FieldDefinition),
        IOptionalPluginWarningIntegration,
        IFrameworkCharacterApplyStep,
        IPluginStateCleanup
{
    private readonly PlayerStringCaptureSlot _captureSlot = new(FieldDefinition, ipc.CaptureOffsetAsync);

    internal static readonly PlayerStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.Heels, 750,
        static data => data.HeelsData, static (data, value) => data.HeelsData = value, true);

    public override string DisplayName => "Simple Heels";

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } =
        new("SimpleHeels", FieldDefinition.Type);

    public IpcConnectionState IpcState => ipc.State;

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<HeelsOffsetMessage>(_ => _captureSlot.Invalidate());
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
        return context.RestoreCurrentTargetEffectAsync<SimpleHeelsIntegration>(DisplayName, () => ipc.State,
            (target, _) => ipc.TryRestoreOnFrameworkThread(target.ObjectIndex)
                ? PairCleanupStepResult.Completed()
                : PairCleanupStepResult.Retry($"{DisplayName} rejected cleanup IPC"), cancellationToken);
    }
}