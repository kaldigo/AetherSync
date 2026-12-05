import hashlib,importlib.util,json,tempfile,unittest,zipfile
from pathlib import Path
from unittest.mock import patch

spec=importlib.util.spec_from_file_location('aether_package',Path(__file__).resolve().parents[1]/'tools/package.py')
package=importlib.util.module_from_spec(spec);spec.loader.exec_module(package)

class StablePackageTests(unittest.TestCase):
    def test_normal_install_channel_is_in_both_archive_and_feed(self):
        with tempfile.TemporaryDirectory() as temporary:
            root=Path(temporary)
            built=root/'.aethersync-build/AetherSync/bin/x64/Release'
            (built/'AetherSync').mkdir(parents=True)
            manifest=dict(InternalName='AetherSync',AssemblyVersion='3.3.3.7',IsTestingExclusive=True,
                          TestingAssemblyVersion='3.3.3.6',TestingDalamudApiLevel=15)
            (built/'AetherSync.json').write_text(json.dumps(manifest))
            with zipfile.ZipFile(built/'AetherSync/latest.zip','w') as z:
                z.writestr('AetherSync.dll',b'fixture');z.writestr('AetherSync.json',json.dumps(manifest))
            (root/'aethersync/assets').mkdir(parents=True)
            (root/'aethersync/assets/icon.png').write_bytes(b'icon')
            (root/'LICENSE').write_text('license')
            (root/'.aethersync-build/aethersync-report.json').write_text('{}')
            with patch.object(package,'ROOT',root):package.package('v3.3.3.7')
            feed=json.loads((root/'artifacts/pluginmaster.json').read_text())[0]
            self.assertFalse(feed['IsTestingExclusive'])
            self.assertNotIn('TestingAssemblyVersion',feed)
            self.assertNotIn('TestingDalamudApiLevel',feed)
            archive=root/'artifacts/AetherSync.zip'
            with zipfile.ZipFile(archive) as z:
                self.assertEqual(json.loads(z.read('AetherSync.json')),feed)
            self.assertEqual((root/'artifacts/SHA256SUMS.txt').read_text().split(),
                [hashlib.sha256(archive.read_bytes()).hexdigest(),'AetherSync.zip'])
