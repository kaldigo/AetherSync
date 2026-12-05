"""Advance a source-preserving rebrand fork to the newest stable client release."""
import json,os,re,subprocess,xml.etree.ElementTree as ET
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
URL='https://git.lightless-sync.org/Lightless-Sync/LightlessClient.git'
def git(*args):return subprocess.check_output(['git',*args],cwd=ROOT,text=True).strip()

def minimum_version():
    value=ET.parse(ROOT/'LightlessSync/LightlessSync.csproj').findtext('.//Version')
    if not value or not re.fullmatch(r'\d+(?:\.\d+){2,3}',value):
        raise ValueError('Upstream client assembly version is no longer numeric')
    parts=list(map(int,value.split('.')))
    if any(part>65534 for part in parts):raise ValueError('Upstream assembly version exceeds release limits')
    return '.'.join(map(str,parts+[0]*(4-len(parts))))

def advance():
    subprocess.run(['git','config','user.name','github-actions[bot]'],cwd=ROOT,check=True)
    subprocess.run(['git','config','user.email','41898282+github-actions[bot]@users.noreply.github.com'],cwd=ROOT,check=True)
    refs=git('ls-remote','--tags',URL)
    tags={}
    for line in refs.splitlines():
        commit,ref=line.split();tag=ref.removeprefix('refs/tags/').removesuffix('^{}')
        if re.fullmatch(r'v?\d+(?:\.\d+){2,3}',tag):
            if tag not in tags or ref.endswith('^{}'):tags[tag]=commit
    if not tags:raise ValueError('No upstream stable release tags; refusing to follow an unreviewed development branch')
    tag=max(tags,key=lambda name:tuple(map(int,name.removeprefix('v').split('.'))))
    commit=tags[tag]
    subprocess.run(['git','fetch','--no-tags',URL,commit],cwd=ROOT,check=True)
    ancestor=subprocess.run(['git','merge-base','--is-ancestor',commit,'HEAD'],cwd=ROOT).returncode==0
    if not ancestor:
        subprocess.run(['git','merge','--no-edit','--no-ff',commit],cwd=ROOT,check=True)
        (ROOT/'aethersync/upstream.json').write_text(json.dumps({'repository':URL,'tag':tag,'commit':commit},indent=2)+'\n')
        subprocess.run(['git','add','aethersync/upstream.json'],cwd=ROOT,check=True)
        subprocess.run(['git','commit','-m',f'Record upstream client {tag} for generated AetherSync build'],cwd=ROOT,check=True)
        subprocess.run(['git','push','origin','HEAD:refs/heads/testing'],cwd=ROOT,check=True)
    source=git('log','--first-parent','-1','--format=%H','--','.',':!pluginmaster.json')
    if os.environ.get('GITHUB_OUTPUT'):
        with open(os.environ['GITHUB_OUTPUT'],'a') as output:output.write(f'source={source}\nupstream={commit}\nminimum={minimum_version()}\n')
    print(f'Client {tag}; exact fork source {source}')

if __name__=='__main__':advance()
