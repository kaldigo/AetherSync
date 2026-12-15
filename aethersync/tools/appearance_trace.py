"""Fail closed on upstream drift. Only instrument the generated fork."""
from pathlib import Path
import shutil


def install(project, replace):
    shutil.copyfile(Path(__file__).resolve().parents[1]/'overlays/AppearanceTrace.cs',
                    project/'AppearanceTrace.cs')
    player = project/'PlayerData'
    apply = player/'Pairs/Apply'
    character = player/'Integrations/Character'

    def before(file, anchor, code):
        replace(file, anchor, code + '\n' + anchor)

    def after(file, anchor, code):
        replace(file, anchor, anchor + '\n' + code)

    capture = character/'PenumbraCapture.cs'
    replace(capture, 'PopulateHashes(replacements, token), token)',
            'PopulateHashes(replacements, token, kind: handler.ObjectKind), token)')
    replace(capture, 'CancellationToken token, bool requireAllFiles = false)',
            'CancellationToken token, bool requireAllFiles = false, ObjectKind? kind = null)')
    replace(capture, 'ApplyHashes(replacements, hashesByPath, token, requireAllFiles);',
            'ApplyHashes(replacements, hashesByPath, token, requireAllFiles, kind);')
    replace(capture, 'CancellationToken token, bool requireAllFiles)',
            'CancellationToken token, bool requireAllFiles, ObjectKind? kind = null)')
    before(capture, '        return replacements.RemoveWhere(static replacement =>', '''
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("capture", () => new { kind = kind?.ToString() ?? "Export",
                files = replacements.SelectMany(r => r.GamePaths.Select(p => new {
                    game = AppearanceTrace.Game(p), local = AppearanceTrace.Local(r.ResolvedPath),
                    hash = r.Hash, swap = r.IsFileSwap, omitted = !r.IsFileSwap && string.IsNullOrEmpty(r.Hash)
                })).ToArray()
            });''')
    after(capture, '        var replacements = BuildStaticReplacements(resolvedPaths);', '''
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("observed", () => new { kind = handler.ObjectKind.ToString(),
                files = resolvedPaths.SelectMany(r => r.Value.Select(p => new {
                    game = AppearanceTrace.Game(p), local = AppearanceTrace.Local(r.Key)
                })).ToArray() });''')

    upload = project/'WebAPI/Files/FileUploadManager.cs'
    before(upload, '            var missing = results.Where(static result => result.Value == FileTransferStatus.Missing).ToList();', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("upload", () => new {
                    results = results.Select(r => new { hash = r.Key, status = r.Value.ToString() }).ToArray()
                });''')
    before(upload, '        return fileReplacements.ToDictionary(', '''
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("upload-filter", () => new {
                files = fileReplacements.Values.SelectMany(list => list).Select(r => new {
                    hash = r.Hash, excluded = forbiddenHashes.Contains(r.Hash)
                }).ToArray()
            });''')
    outbound = player/'Pairs/Outbound/PairOutboundDistributionCoordinator.cs'
    before(outbound, '            var sent = plan.Route switch', '''
            var traceId = AppearanceTrace.Enabled ? Guid.NewGuid() : Guid.Empty;
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Snapshot("outbound", traceId, () => plan.Projection, plan.Route.ToString());''')
    before(outbound, '            if (!sent)\n            {\n                if (plan.Route', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("sent", () => new { operation = traceId, sent });''')

    runner = player/'Handlers/PairPlayerRealizationRunner.cs'
    after(player/'Pairs/Pair.cs', '            _inboundDesiredState = transition.State;\n\n            if (transition.Disposition == InboundDesiredMutationDisposition.BufferedUntilBaseline)\n            {',
          '''                if (AppearanceTrace.Enabled)
                    AppearanceTrace.Record("buffered", () => new { full = update.IsFull });''')
    before(player/'Pairs/Pair.cs', '            if (transition.Disposition != InboundDesiredMutationDisposition.Changed)', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Snapshot("inbound", Guid.NewGuid(),
                    () => _characterSyncAlgebra.ApplyPatch(CharacterSyncAlgebra.Empty, transition.State.Authority).Snapshot,
                    (update.IsFull ? "full/" : "patch/") + transition.Disposition);''')
    before(runner, '            var result = new PairPlayerRealizationResult();', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Snapshot("desired", applicationBase, () => plan.DesiredSnapshot, selectedTypes.ToString());''')
    after(apply/'PairAssetResolver.cs', '        var result = session.CaptureProgress();', '''
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("progress", () => new { operation = session.ApplicationBase,
                result.MissingInvalidMods, result.MissingForbiddenMods, result.MissingCriticalMods,
                resolved = session.ResolvedPathCount,
                files = session.Groups.Values.SelectMany(g => g.Items).Concat(session.HashlessWorkItems)
                    .Select(item => new { game = AppearanceTrace.Game(item.GamePath), hash = item.Hash,
                        status = item.Status.ToString(), local = AppearanceTrace.Local(item.ResolvedPath),
                        managed = !string.IsNullOrEmpty(item.ResolvedPath) &&
                            CachePathUtils.IsCacheManagedPath(item.ResolvedPath, _fileDbManager.CacheFolder)
                    }).ToArray() });''')
    before(runner, '                if (papPrewarmCancellation != null)', '''
                if (AppearanceTrace.Enabled)
                    AppearanceTrace.Record("end", () => new { operation = applicationBase, applyStarted,
                        retry = result.RetryAfterTypes.ToString(), cancelled = preparationToken.IsCancellationRequested });''')
    before(apply/'PairModAssetPreparer.cs', '                return new PairAssetsBlocked(new PairAssetPreparationFailure(kind, reason), latestResolution);', '''
                if (AppearanceTrace.Enabled)
                    AppearanceTrace.Record("blocked", () => new { operation = applicationBase, reason = kind.ToString() });''')
    before(apply/'PairModAssetPreparer.cs', '                        DownloadExecutionResult downloadResult = await downloadManager.DownloadFiles(', '''
                        if (AppearanceTrace.Enabled)
                            AppearanceTrace.Record("download", () => new { operation = applicationBase,
                                hashes = transfers.Select(t => t.Hash).ToArray() });''')
    before(apply/'PairModAssetPreparer.cs', '                        if (downloadResult.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)', '''
                        if (AppearanceTrace.Enabled)
                            AppearanceTrace.Record("download-result", () => new { operation = applicationBase,
                                failure = downloadResult.FailureKind.ToString() });''')
    after(character/'CustomizePlusIntegration.cs',
          '        var mutation = ipc.ReconcileOnFrameworkThread(context.Target.ObjectIndex, desired, previous?.ProfileId);', '''
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("customize-profile", () => new { index = context.Target.ObjectIndex,
                profile = AppearanceTrace.Digest(desired), previous = previous != null,
                active = mutation.ProfileId.HasValue, status = mutation.Disposition.ToString() });''')
    before(runner, '            AddApplyOutcome(outcomes, PairChangeType.ModdedPaths, penumbraResult);', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("collection", () => new { operation = plan.ApplicationBase,
                    index = targetContext.Target.ObjectIndex, status = penumbraResult.Disposition.ToString(),
                    files = prepared.ModdedPaths.Select(r => new { game = AppearanceTrace.Game(r.Key.GamePath),
                        hash = r.Key.Hash, local = AppearanceTrace.Local(r.Value) }).ToArray() });''')
    before(runner, '                AddApplyOutcome(outcomes, step.Types, step.Result);', '''
                if (AppearanceTrace.Enabled)
                    AppearanceTrace.Record("customization", () => new { operation = plan.ApplicationBase,
                        types = step.Types.ToString(), status = step.Result.Disposition.ToString(),
                        intent = step.Result.RedrawIntent.ToString() });''')
    after(runner, '                realizationResult.Merge(settlement);', '''
                if (AppearanceTrace.Enabled)
                    AppearanceTrace.Record("settlement", () => new { operation = plan.ApplicationBase,
                        types = settlement.AppliedTypes.ToString(), redrawSucceeded, applyCompletedSuccessfully });''')

    redraw = apply/'PairRedrawManager.cs'
    after(redraw, '                _hardRedrawBaseline = baseline.IsValid ? baseline : null;', '''
                if (AppearanceTrace.Enabled)
                    AppearanceTrace.Record("baseline", () => new { index = objectIndex,
                        phase = phase.ToString(), baseline.Sequence });''')
    after(apply/'PairRedrawEventTracker.cs', '            _latestRedrawByObjectIndex[message.ObjTblIdx] = sequence;', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("redraw-event", () => new { index = message.ObjTblIdx, sequence, message.WasRequested });''')
    after(redraw, '        var observation = redrawEventTracker.ObserveRedrawAfter(captured, target.Address, target.ObjectIndex);', '''
        if (AppearanceTrace.Enabled)
            AppearanceTrace.Record("hard-check", () => new { operation = applicationId, index = target.ObjectIndex,
                skipped = observation.HasEventAfterBaseline, reason = observation.Status.ToString(),
                baseline = captured.Sequence, latest = observation.LatestSequence });''')
    before(redraw, '                                    operationResult = applied', '''
                                    if (AppearanceTrace.Enabled)
                                        AppearanceTrace.Record("hard-request", () => new { operation = applicationId,
                                            index = target.ObjectIndex, applied });''')
    before(redraw, '            if (redraws.PlayerDecision != PairRedrawDecision.None)', '''
            if (AppearanceTrace.Enabled)
                AppearanceTrace.Record("decision", () => new { operation = applicationId,
                    decision = redraws.PlayerDecision.ToString(), types = appliedTypes.ToString() });''')
    before(runner, '                    if (applyCompletedSuccessfully && redrawDecision == PairRedrawDecision.HardRedraw &&', '''
                    if (AppearanceTrace.Enabled && targetContext is { } traceContext && applyCompletedSuccessfully)
                    {
                        var target = traceContext.Target;
                        try
                        {
                            var resources = handlerForApply.Address == target.Address
                                ? await host._ipcManager.Penumbra.GetCharacterData(handlerForApply).ConfigureAwait(false)
                                : null;
                            AppearanceTrace.Record("readback", () => new { operation = plan.ApplicationBase,
                                index = target.ObjectIndex, decision = redrawDecision.ToString(),
                                valid = resources != null && handlerForApply.Address == target.Address,
                                files = resources?.SelectMany(r => r.Value.Select(p => new {
                                    game = AppearanceTrace.Game(p), local = AppearanceTrace.Local(r.Key)
                                })).ToArray() });
                        }
                        catch (Exception)
                        {
                            AppearanceTrace.Record("readback", () => new { operation = plan.ApplicationBase, valid = false });
                        }
                    }''')
