import argparse,hashlib,json,zipfile
from pathlib import Path

ROOT=Path(__file__).resolve().parents[2]
def package(tag):
    version=tag.removeprefix('v')
    project=ROOT/'.aethersync-build/AetherSync'
    manifests=list((project/'bin').rglob('AetherSync.json'))
    manifests=[p for p in manifests if p.parent.name=='Release']
    if len(manifests)!=1: raise ValueError(f'Expected one SDK manifest; got {manifests}')
    built=manifests[0].parent
    manifest=json.loads(manifests[0].read_text(encoding='utf-8-sig'))
    assert manifest['AssemblyVersion']==version and manifest['InternalName']=='AetherSync'
    url=f'https://github.com/kaldigo/AetherSync/releases/download/{tag}/AetherSync.zip'
    manifest.update(DownloadLinkInstall=url,DownloadLinkUpdate=url,DownloadLinkTesting=url,
        IsTestingExclusive=False,IconUrl=f'https://raw.githubusercontent.com/kaldigo/AetherSync/{tag}/aethersync/assets/icon.png',
        Changelog='Reuses exact matches from local Aetherform resources and remembers received clothing models across sessions. Includes controls and session statistics under Settings > General > Aetherform. Ordinary downloads remain available when a match is missing.')
    for field in ('TestingAssemblyVersion','TestingDalamudApiLevel','TestingChangelog'):
        manifest.pop(field,None)
    artifacts=ROOT/'artifacts';artifacts.mkdir(exist_ok=True)
    archive=artifacts/'AetherSync.zip'
    with zipfile.ZipFile(built/'AetherSync/latest.zip') as original,zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED) as target:
        for item in original.infolist():
            if item.is_dir() or item.filename in ('AetherSync.json','images/icon.png','icon.png'):continue
            target.writestr(item.filename,original.read(item))
        target.writestr('AetherSync.json',json.dumps(manifest,indent=2))
        target.writestr('LICENSE',(ROOT/'LICENSE').read_bytes())
        target.writestr('images/icon.png',(ROOT/'aethersync/assets/icon.png').read_bytes())
        target.writestr('aethersync-build.json',(ROOT/'.aethersync-build/aethersync-report.json').read_bytes())
    (artifacts/'pluginmaster.json').write_text(json.dumps([manifest],indent=2)+'\n',encoding='utf-8')
    (artifacts/'SHA256SUMS.txt').write_text(hashlib.sha256(archive.read_bytes()).hexdigest()+'  AetherSync.zip\n')
    print(archive)
if __name__=='__main__':
    parser=argparse.ArgumentParser();parser.add_argument('--tag',required=True);args=parser.parse_args();package(args.tag)
