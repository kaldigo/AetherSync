"""Generate an isolated client from tracked upstream source; keep wire contracts intact."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess

ROOT=Path(__file__).resolve().parents[2]
def replace_once(path, old, new):
    text=path.read_text(encoding='utf-8-sig')
    if text.count(old)!=1: raise ValueError(f'Upstream integration anchor changed: {path.name}: {old[:60]}')
    path.write_text(text.replace(old,new,1),encoding='utf-8',newline='\n')

def generate(destination):
    dest=Path(destination).resolve()
    assert dest.is_relative_to(ROOT.resolve()) and dest!=ROOT.resolve()
    if dest.exists(): raise ValueError('Use a new output directory; generated sources are never overwritten')
    files=subprocess.check_output(['git','ls-files','--recurse-submodules','-z'],cwd=ROOT).decode().split('\0')
    api_hashes={}
    for name in filter(None,files):
        if name.startswith(('aethersync/','.github/')): continue
        source=ROOT/name
        if not source.is_file(): continue
        target=dest/name
        target.parent.mkdir(parents=True,exist_ok=True);shutil.copyfile(source,target)
        if name.startswith('LightlessAPI/'):
            api_hashes[name]=hashlib.sha256(source.read_bytes()).hexdigest()
    project=dest/'LightlessSync'
    own_files=list(project.rglob('*'))
    for own_project in ['LightlessCompactor','LightlessCompactorWorker']:
        own_files.extend((dest/own_project).rglob('*'))
    for path in own_files:
        if path.is_file() and path.suffix in ('.cs','.csproj','.json','.resx','.props','.targets'):
            value=path.read_text(encoding='utf-8-sig')
            value=re.sub(r'LightlessSync(?!\.API|API)', 'AetherSync',value)
            value=value.replace('Lightless Sync','AetherSync')
            value=value.replace('"/light"','"/aethsync"')
            value=re.sub(r'/light\b','/aethersync',value)
            value=value.replace('Open Lightless','Open AetherSync').replace('sign in to Lightless','sign in to AetherSync')
            value=re.sub(r'(#{2,3})Lightless',r'\1AetherSync',value)
            value=re.sub(r'(?<=###)(?!AetherSync)([A-Za-z]\w*)',r'AetherSync\1',value)
            if path.suffix=='.cs' and 'UI' in path.parts:
                value=value.replace('"Lightless ', '"AetherSync ')
            value=value.replace('Lightless_{uid}','AetherSync_{uid}').replace('"LightlessChara"','"AetherSyncChara"')
            path.write_text(value,encoding='utf-8',newline='\n')
    (project/'LightlessSync.csproj').rename(project/'AetherSync.csproj')
    (project/'LightlessSync.json').rename(project/'AetherSync.json')
    project.rename(dest/'AetherSync');project=dest/'AetherSync'
    (project/'AetherSyncWireAliases.cs').write_text('global using API = global::LightlessSync.API;\n')
    replace_once(project/'Services/CommandManagerService.cs','"/lightless"','"/aethersync"')
    commands=project/'Services/CommandManagerService.cs'
    value=commands.read_text(encoding='utf-8-sig').replace('"/light"','"/aethsync"').replace('/light ', '/aethersync ')
    commands.write_text(value,encoding='utf-8',newline='\n')
    api=project/'WebAPI/SignalR/ApiController.cs'
    replace_once(api,'"Follow the light (Official Central Server)"','"AetherSync (Kaldigo private server)"')
    replace_once(api,'"wss://sync.lightless-sync.org"','"wss://lightless.kaldigo.co.uk"')
    replace_once(project/'LightlessConfiguration/Configurations/ServerConfig.cs',
        'UseOAuth2 = true, AuthProvider = AuthProvider.Discord','UseOAuth2 = false, AuthProvider = AuthProvider.SecretKey')
    replace_once(project/'Interop/Ipc/IpcCallerGlamourer.cs','LockCode = 0x6D617265','LockCode = 0x4153594E')
    # Private keys are opaque, case-sensitive credentials; never normalize their case.
    replace_once(project/'UI/IntroUi.Account.cs','Key = _secretKey.ToUpperInvariant()', 'Key = _secretKey')
    replace_once(project/'UI/ServerInfoBar/ServerInfoBarEntry.cs','var entry = bar.Get(title);',
        'var entry = bar.Get("AetherSync " + title);')
    # First-time setup must be able to release a watcher before selecting storage.
    replace_once(project/'UI/IntroUi.Storage.cs','            string folder = _configService.Current.CacheFolder;',
        '            if (_cacheMonitor.LightlessWatcher is not null && ImGui.Button("Change cache folder..."))\n            {\n                _cacheMonitor.StopMonitoring();\n                _scanRequested = false;\n            }\n            string folder = _configService.Current.CacheFolder;')
    # ImageSharp 4.1.4 security fixes, retaining future upstream versions as supplied.
    csproj=project/'AetherSync.csproj'
    value=csproj.read_text(encoding='utf-8-sig').replace('Include="SixLabors.ImageSharp" Version="4.1.3"','Include="SixLabors.ImageSharp" Version="4.1.4"')
    csproj.write_text(value,encoding='utf-8',newline='\n')
    # Configure ownership checks before native handlers start; no changes to the official plugin.
    replace_once(project/'Plugin.cs','        return _lifecycle.LoadAsync(cancellationToken);',
        '        AetherSync.Interop.AetherSyncCoexistence.Initialize(pluginInterface);\n        return _lifecycle.LoadAsync(cancellationToken);')
    handler=project/'PlayerData/Handlers/PairHandler.cs'
    replace_once(handler,'    private bool CanExecutePlayerTargetEffectUnsafe(PairTarget target, bool requireVisible)\n    {',
        '    private bool CanExecutePlayerTargetEffectUnsafe(PairTarget target, bool requireVisible)\n    {\n        if (AetherSync.Interop.AetherSyncCoexistence.IsOfficialOwner(target.Address)) return false;')
    owned=project/'PlayerData/Pairs/PairOwnedObjectHandler.cs'
    replace_once(owned,'        var binding = GetAdmittedApplyBinding(target);',
        '        if (AetherSync.Interop.AetherSyncCoexistence.IsOfficialOwner(target.Address)) return false;\n        var binding = GetAdmittedApplyBinding(target);')
    replace_once(owned,'    private bool ValidateCleanupTargetOnFrameworkThread(PairTarget target)\n    {',
        '    private bool ValidateCleanupTargetOnFrameworkThread(PairTarget target)\n    {\n        if (AetherSync.Interop.AetherSyncCoexistence.IsOfficialOwner(target.Address)) return false;')
    shutil.copyfile(ROOT/'aethersync/overlays/AetherSyncCoexistence.cs',project/'Interop/AetherSyncCoexistence.cs')
    import appearance_trace
    appearance_trace.install(project, replace_once)
    import appearance_apply
    appearance_apply.install(project, replace_once)
    import appearance_reuse
    appearance_reuse.install(project, replace_once)
    # Keep support attribution accurate while linking the private service and fork.
    for relative in ['UI/IntroUi.Account.cs','UI/IntroUi.Pages.cs','UI/SettingsUi.cs']:
        path=project/relative
        value=path.read_text(encoding='utf-8-sig').replace('"https://lightless-sync.org/"','"https://lightless-web.kaldigo.co.uk/"')
        value=value.replace('"Lightless Discord"','"Upstream Discord"').replace('"open the official Lightless community Discord"','"open the upstream community Discord"')
        value=value.replace('"Lightless Docs"','"Upstream documentation"').replace('"open the Lightless documentation"','"open the upstream documentation"')
        value=value.replace('"Lightless Website"','"AetherSync website"').replace('"open the Lightless website"','"open the AetherSync website"')
        value=value.replace('"Lightless Gitea"','"AetherSync source"').replace('"open the Lightless Gitea repo"','"open the AetherSync source repository"')
        value=value.replace('"https://git.lightless-sync.org/"','"https://github.com/kaldigo/AetherSync"')
        path.write_text(value,encoding='utf-8',newline='\n')
    branding=ROOT/'aethersync/tools/Branding/Branding.csproj'
    subprocess.run(['dotnet','run','--project',str(branding),'-c','Release','--','--self-test'],cwd=branding.parent,check=True)
    subprocess.run(['dotnet','run','--no-build','--project',str(branding),'-c','Release','--',str(project)],cwd=branding.parent,check=True)
    # Update-note prose is embedded YAML, separate from C# labels. Keep upstream credits intact.
    changelog=project/'Changelog/changelog.yaml'
    text=changelog.read_text(encoding='utf-8-sig')
    text=re.sub(r'(?<![\w./:\\\-])Lightless(?: Sync)?(?![\w./:\\\-])','AetherSync',text)
    changelog.write_text(text,encoding='utf-8',newline='\n')
    manifest=json.loads((project/'AetherSync.json').read_text(encoding='utf-8-sig'))
    manifest.update(InternalName='AetherSync',Name='AetherSync',Author='kaldigo; Lightless Team',
        RepoUrl='https://github.com/kaldigo/AetherSync',
        IconUrl='https://raw.githubusercontent.com/kaldigo/AetherSync/testing/aethersync/assets/icon.png',
        Punchline='Private aether synchronization alongside Lightless.',
        Description='A side-by-side Lightless client for the Kaldigo private server. Separate identity, configuration, commands, IPC and appearance ownership. Use /aethersync or /aethsync. Requires a personal server secret key.')
    (project/'AetherSync.json').write_text(json.dumps(manifest,indent=2)+'\n')
    for name,digest in api_hashes.items():
        assert hashlib.sha256((dest/name).read_bytes()).hexdigest()==digest,'Wire API was modified'
    report={'internal_name':'AetherSync','default_server':'wss://lightless.kaldigo.co.uk',
        'upstream_commit':subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip(),
        'wire_api_commit':subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT/'LightlessAPI',text=True).strip(),
        'wire_api_hashes':api_hashes,'glamourer_lock':'0x4153594E','commands':['/aethersync','/aethsync']}
    (dest/'aethersync-report.json').write_text(json.dumps(report,indent=2)+'\n')
    print(project/'AetherSync.csproj')

if __name__=='__main__':
    parser=argparse.ArgumentParser();parser.add_argument('--output',default='.aethersync-build');args=parser.parse_args()
    generate(ROOT/args.output)
