using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services.Mediator;

namespace LightlessSync.PlayerData.Integrations;

internal sealed class PetNamesIntegration(IPetNamesCharacterIpc ipc)
    : SingleFieldCharacterIntegration(FieldDefinition),
        IOptionalPluginWarningIntegration,
        IFrameworkCharacterApplyStep,
        IPluginStateCleanup
{
    private readonly PlayerStringCaptureSlot _captureSlot =
        new(FieldDefinition, _ => ValueTask.FromResult(ipc.CaptureNames()));

    internal static readonly PlayerStringCharacterFieldDefinition FieldDefinition = new(PairChangeType.PetNames, 150,
        static data => data.PetNamesData, static (data, value) => data.PetNamesData = value, true);

    public override string DisplayName => "Pet Renamer";

    public override LocalCaptureSlot CaptureSlot => _captureSlot;

    public OptionalPluginWarningDescriptor OptionalPluginWarning { get; } =
        new("PetNicknames", FieldDefinition.Type);

    public IpcConnectionState IpcState => ipc.State;

    public override void Subscribe(LocalChangeSubscriptionContext context)
    {
        context.On<PetNamesMessage>(message => _captureSlot.Invalidate(message.PetNicknamesData));
        context.OnIntegrationReady(FieldDefinition.Type, () => _captureSlot.Invalidate());
        context.OnIntegrationDisabled(FieldDefinition.Type, () => _captureSlot.Invalidate(string.Empty));
    }

    public IntegrationApplyResult ApplyOnFrameworkThread(AdmittedPairApplyContext context)
    {
        var succeeded = string.IsNullOrEmpty(context.DesiredValue)
            ? ipc.TryClearOnFrameworkThread(context.Target.ObjectIndex)
            : ipc.TryApplyOnFrameworkThread(context.DesiredValue);
        if (!succeeded)
        {
            return IntegrationApplyResult.IpcCallFailed($"{DisplayName} rejected apply IPC");
        }

        if (string.IsNullOrEmpty(context.DesiredValue))
        {
            context.EffectReceipts.Remove(context.Target.Lease, this);
        }
        else
        {
            context.EffectReceipts.Set(context.Target.Lease, this);
        }

        return IntegrationApplyResult.Applied();
    }

    public ValueTask<PairCleanupStepResult> RestoreAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        return context.RestoreCurrentTargetEffectAsync<PetNamesIntegration>(DisplayName, () => ipc.State,
            (target, _) => ipc.TryClearOnFrameworkThread(target.ObjectIndex)
                ? PairCleanupStepResult.Completed()
                : PairCleanupStepResult.Retry($"{DisplayName} rejected cleanup IPC"), cancellationToken);
    }
}