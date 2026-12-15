"""Extend generated asset resolution without changing either wire schema."""
from pathlib import Path
import shutil


def install(project, replace):
    overlays = Path(__file__).resolve().parents[1]/'overlays'
    for name in ('AppearanceReuse.cs', 'LocalAppearanceCatalog.cs', 'RefitIndex.cs', 'GeneralSettingsTab.Appearance.cs'):
        shutil.copyfile(overlays/name, project/name)

    def before(file, anchor, code):
        replace(file, anchor, code + '\n' + anchor)

    before(project/'PluginLifecycle.cs', '            _hostStartRequested = true;',
           '            await PlayerData.Pairs.AppearanceReuse.InitializeAsync(dependencies, _mainConfig, cancellationToken).ConfigureAwait(false);')
    before(project/'AppearanceReadiness.cs', '        long value;',
           '        if (!AppearanceReuse.Enabled) return Gate.Sample(0, Environment.TickCount64);')
    before(project/'LightlessConfiguration/Configurations/LightlessConfig.cs',
           '    public bool BlockCharacterLegacyShpk { get; set; } = false;',
           '''    public bool NativeAetherform { get; set; } = true;
    public bool ReuseAetherformFiles { get; set; } = true;
    public bool ReuseReceivedRefits { get; set; } = true;''')
    ui = project/'UI/Settings/Tabs/GeneralSettingsTab.cs'
    before(ui,'        "Shaders"\n    ];','        "Aetherform",')
    before(ui,'            "Shaders" => "shader shaders crash",',
           '            "Aetherform" => "aetherform refits local file reuse clothing cache diagnostics",')
    before(ui,'            "Shaders" =>\n            [','''            "Aetherform" =>
            [
                SettingsSearchTarget.Create("Native Aetherform integration", "aetherform appearance local files reuse refits cache"),
                SettingsSearchTarget.Create("Remember received clothing models", "equipment clothing refit cache"),
            ],''')
    before(ui,'            case "Shaders":','''            case "Aetherform":
                DrawAetherformSection(unifiedSection);
                break;''')
    apply = project/'PlayerData/Pairs/Apply'
    resolver = apply/'PairAssetResolver.cs'
    replace(resolver,'internal sealed class PairAssetResolver','internal sealed partial class PairAssetResolver')
    before(resolver,'        var result = session.CaptureProgress();',
           '        await ReuseAppearanceAsync(session,token).ConfigureAwait(false);')
    before(apply/'PairAssetResolutionSession.cs','    private string? _cacheFolder;', '''    internal HashSet<string> ReuseChecked { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> RefitsChecked { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> Transferred { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> CompletedTransfers { get; } = new(StringComparer.OrdinalIgnoreCase);''')
    before(apply/'PairModAssetPreparer.cs','                        DownloadExecutionResult downloadResult = await downloadManager.DownloadFiles(','''
                        foreach (var transfer in transfers)
                            if (resolutionSession.Transferred.Add(transfer.Hash))
                                Interlocked.Increment(ref AppearanceReuse.Requested);''')
    before(apply/'PairModAssetPreparer.cs','                        if (downloadResult.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)', '''
                        if (downloadResult.NoFailureRecorded)
                            foreach (var transfer in transfers)
                                if (resolutionSession.CompletedTransfers.Add(transfer.Hash))
                                    Interlocked.Increment(ref AppearanceReuse.Completed);''')
    before(project/'PairRedrawManager.Appearance.cs','        AppearanceTrace.Record("corrective-redraw", () => new { operation });',
           '        Interlocked.Increment(ref AppearanceReuse.Corrections);')

    # Hold both storage and wire identities throughout preparation and while
    # Penumbra owns the applied collection, including across an algorithm change.
    penumbra = project/'PlayerData/Integrations/Character/PenumbraIntegration.cs'
    replace(penumbra,'.Where(static hash => FileCacheKey.TryNormalizeHash(hash, out _)), cancellationToken);',
            '.Where(static hash => FileCacheKey.TryNormalizeHash(hash, out _)).SelectMany(AppearanceReuse.LeaseKeys), cancellationToken);')
    replace(penumbra,'await cacheLeases.AcquireAsync(cacheHashes, context.CancellationToken)',
            'await cacheLeases.AcquireAsync(cacheHashes.SelectMany(AppearanceReuse.LeaseKeys), context.CancellationToken)')
