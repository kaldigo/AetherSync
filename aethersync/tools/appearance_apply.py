"""Local capture readiness and remote player redraw corrections."""
from pathlib import Path
import shutil


def install(project, replace):
    overlays = Path(__file__).resolve().parents[1]/'overlays'
    for name in ['Pair.Appearance.cs', 'AppearancePolicy.cs', 'AppearanceReadiness.cs', 'PairRedrawManager.Appearance.cs']:
        shutil.copyfile(overlays/name, project/name)

    player = project/'PlayerData'
    pair = player/'Pairs/Pair.cs'
    replace(pair, 'public class Pair : IPairRuntimeOwner', 'public partial class Pair : IPairRuntimeOwner')
    replace(pair, '''        }

        Interlocked.Exchange(ref _lastDataReceivedTicks, DateTime.UtcNow.Ticks);
        ApplyCurrentState();''', '''            Interlocked.Exchange(ref _lastDataReceivedTicks, DateTime.UtcNow.Ticks);
            if (QueueAppearanceLocked(update)) return;
        }

        ApplyCurrentState();''')
    replace(pair, '            _inboundDesiredState = _inboundDesiredStateReducer.Clear();',
            '''            _pendingAppearance = null;
            _inboundDesiredState = _inboundDesiredStateReducer.Clear();''')
    # Activation and replay can otherwise read an intermediate snapshot.
    replace(pair, 'bool TryCaptureReceivedState(out InboundDesiredState state)',
            'bool TryCaptureReceivedState(out InboundDesiredState state, bool forApply = false)')
    replace(pair, '            state = _inboundDesiredState;\n            return _inboundDesiredState.HasState;',
            '''            state = _inboundDesiredState;
            return (!forApply || _pendingAppearance == null) && state.HasState;''')
    replace(player/'Handlers/PairHandler.cs', '_pair.TryCaptureReceivedState(out var received)',
            '_pair.TryCaptureReceivedState(out var received, forApply: true)')
    capture = player/'Integrations/Character/PenumbraCapture.cs'
    runner = player/'Handlers/PairPlayerRealizationRunner.cs'
    manager = player/'Pairs/Apply/PairRedrawManager.cs'

    def before(file, anchor, code):
        replace(file, anchor, code + '\n' + anchor)

    before(project/'Plugin.cs', '        AetherSync.Interop.AetherSyncCoexistence.Initialize(pluginInterface);',
           '        AetherSync.PlayerData.Pairs.AppearanceReadiness.Initialize(pluginInterface);')
    before(capture, '        Dictionary<ObjectKind, LocalModCaptureSidecar> captures = [];', '''
        var watchAppearance = objectKinds.Contains(ObjectKind.Player) || includeManipulation;
        var revision = watchAppearance
            ? await dalamudUtil.RunOnFrameworkThread(AppearanceReadiness.Sample, token).ConfigureAwait(false)
            : 0L;
        if (revision < 0)
            throw new LocalCaptureUnavailableException("Aetherform is preparing player resources");''')
    before(capture, '        return new PenumbraCaptureResult(captures, manipulation);', '''
        if (watchAppearance)
        {
            var current = await dalamudUtil.RunOnFrameworkThread(AppearanceReadiness.Sample, token).ConfigureAwait(false);
            if (AppearanceGate.Retry(revision, current))
                throw new LocalCaptureUnavailableException("Aetherform changed during resource capture");
        }''')
    before(project/'Utils/PairRedrawPathRules.cs', '        foreach (string extension in FullRedrawExtensions)',
           '        if (AetherSync.PlayerData.Pairs.AppearancePolicy.RigOrShader(path)) return true;')
    replace(runner, 'plan, handlerForApply, targetContext, applyCompletedSuccessfully, appliedTypes, token)',
            'plan, prepared, handlerForApply, targetContext, applyCompletedSuccessfully, appliedTypes, token)')
    replace(runner, 'CompletePlayerRedrawAsync(PlayerRealizationPlan plan, GameObjectHandler handlerForApply,',
            'CompletePlayerRedrawAsync(PlayerRealizationPlan plan, PreparedPlayerState prepared, GameObjectHandler handlerForApply,')
    replace(runner, 'targetContext, host._ownedObjectSyncCoordinator, plan.ApplicationBase,',
            'targetContext, host._ownedObjectSyncCoordinator, plan.ApplicationBase, prepared.Snapshot, prepared.ModdedPaths,')
    replace(manager, 'internal sealed class PairRedrawManager(', 'internal sealed partial class PairRedrawManager(')
    replace(manager, '        Guid applicationId,\n        bool applyCompletedSuccessfully,',
            '''        Guid applicationId,
        CharacterSyncSnapshot snapshot,
        Dictionary<(string GamePath, string? Hash), string> mappings,
        bool applyCompletedSuccessfully,''')
    before(manager, '                    await ExecutePlayerRedrawAsync(handler, targetContext, redraws.PlayerDecision, applicationId, token)', '''
                    if (redraws.PlayerDecision == PairRedrawDecision.HardRedraw && targetContext != null)
                    {
                        // Ignore events observed before the last mutation completed.
                        var target = targetContext.Target;
                        var final = redrawEventTracker.CaptureBaseline(target.Address, target.ObjectIndex);
                        lock (_lock) _hardRedrawBaseline = final.IsValid ? final : null;
                        if (AppearanceTrace.Enabled)
                            AppearanceTrace.Record("baseline", () => new { operation = applicationId,
                                index = target.ObjectIndex, phase = "AfterMutation", final.Sequence });
                    }''')
    before(manager, '            token.ThrowIfCancellationRequested();\n            using (OperationTimingProfile.MeasureCurrent("redraw.owned_queue"))', '''
            if (applyCompletedSuccessfully && redraws.PlayerDecision == PairRedrawDecision.HardRedraw
                && targetContext != null)
                await VerifyAppearanceAsync(handler, targetContext, applicationId, snapshot, mappings, token)
                    .ConfigureAwait(false);''')
    before(manager, '        if (AppearanceTrace.Enabled)\n            AppearanceTrace.Record("hard-check", () => new { operation = applicationId, index = target.ObjectIndex,',
           '''        var canSkip = AppearancePolicy.CanSkip(captured.Sequence, observation.LatestSequence,
            observation.Status == PairRedrawEventObservationStatus.ExactEventAfterBaseline);''')
    replace(manager, 'skipped = observation.HasEventAfterBaseline,', 'skipped = canSkip,')
    replace(manager, 'if (observation.HasEventAfterBaseline)', 'if (canSkip)')
