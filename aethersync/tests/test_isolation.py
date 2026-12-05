"""Validate generated client identity and preserved network contracts before publication."""
import hashlib,json,os,re,subprocess,unittest,zipfile
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
BUILD=ROOT/os.environ.get('AETHERSYNC_TEST_BUILD','.aethersync-build')
PROJECT=BUILD/'AetherSync'

class IsolationTests(unittest.TestCase):
    def test_distinct_manifest(self):
        value=json.loads((PROJECT/'AetherSync.json').read_text(encoding='utf-8-sig'))
        self.assertEqual(value['InternalName'],'AetherSync')
        self.assertEqual(value['Name'],'AetherSync')
    def test_default_server_and_native_key_login(self):
        self.assertIn('"wss://lightless.kaldigo.co.uk"',(PROJECT/'WebAPI/SignalR/ApiController.cs').read_text(encoding='utf-8-sig'))
        self.assertIn('UseOAuth2 = false, AuthProvider = AuthProvider.SecretKey',(PROJECT/'LightlessConfiguration/Configurations/ServerConfig.cs').read_text(encoding='utf-8-sig'))
    def test_commands_and_appearance_ownership(self):
        commands=(PROJECT/'Services/CommandManagerService.cs').read_text(encoding='utf-8-sig')
        self.assertIn('"/aethersync"',commands);self.assertIn('"/aethsync"',commands)
        self.assertNotIn('"/light"',commands);self.assertNotIn('"/lightless"',commands)
        glamourer=(PROJECT/'Interop/Ipc/IpcCallerGlamourer.cs').read_text(encoding='utf-8-sig')
        self.assertIn('LockCode = 0x4153594E',glamourer);self.assertNotIn('0x6D617265',glamourer)
        penumbra=(PROJECT/'Interop/Ipc/Penumbra/PenumbraCollections.cs').read_text(encoding='utf-8-sig')
        self.assertIn('AetherSync_{uid}',penumbra);self.assertNotIn('"LightlessChara"',penumbra)
    def test_ipc_names_and_official_priority(self):
        ipc=(PROJECT/'Interop/Ipc/IpcProvider.cs').read_text(encoding='utf-8-sig')
        self.assertIn('"AetherSync.GetHandledAddresses"',ipc);self.assertNotIn('"LightlessSync.LoadMcdf"',ipc)
        self.assertIn('LightlessSync.GetHandledAddresses',(PROJECT/'Interop/AetherSyncCoexistence.cs').read_text(encoding='utf-8-sig'))
        self.assertIn('AetherSyncCoexistence.IsOfficialOwner(target.Address)',(PROJECT/'PlayerData/Handlers/PairHandler.cs').read_text(encoding='utf-8-sig'))
        self.assertEqual((PROJECT/'PlayerData/Pairs/PairOwnedObjectHandler.cs').read_text(encoding='utf-8-sig').count('AetherSyncCoexistence.IsOfficialOwner(target.Address)'),2)
    def test_window_ids_do_not_collide(self):
        for file in (PROJECT/'UI').rglob('*.cs'):
            self.assertNotRegex(file.read_text(encoding='utf-8-sig'),r'#{2,3}Lightless',str(file))
        dtr=(PROJECT/'UI/ServerInfoBar/ServerInfoBarEntry.cs').read_text(encoding='utf-8-sig')
        self.assertIn('bar.Get("AetherSync " + title)',dtr)
    def test_all_command_hints_use_aethersync(self):
        for file in PROJECT.rglob('*.cs'):
            if 'obj' not in file.parts:
                self.assertNotRegex(file.read_text(encoding='utf-8-sig'),r'/light\b',str(file))
    def test_product_display_branding(self):
        tool=ROOT/'aethersync/tools/Branding/Branding.csproj'
        subprocess.run(['dotnet','run','--no-build','--project',str(tool),'-c','Release','--','--check',str(PROJECT)],cwd=tool.parent,check=True,capture_output=True)
        settings=(PROJECT/'UI/SettingsUi.cs').read_text(encoding='utf-8-sig')
        self.assertIn('AetherSync Settings',settings)
        self.assertIn('https://lightless-web.kaldigo.co.uk/',settings)
        self.assertIn('https://docs.lightless-sync.org/',settings)
        notes=(PROJECT/'Changelog/changelog.yaml').read_text(encoding='utf-8-sig')
        self.assertNotRegex(notes,r'(?<![\w./:\\\-])Lightless(?: Sync)?(?![\w./:\\\-])')
        self.assertEqual((PROJECT/'Changelog/credits.yaml').read_bytes(),(ROOT/'LightlessSync/Changelog/credits.yaml').read_bytes())
    def test_secret_key_case_is_preserved(self):
        account=(PROJECT/'UI/IntroUi.Account.cs').read_text(encoding='utf-8-sig')
        self.assertIn('Key = _secretKey }',account)
        self.assertNotIn('_secretKey.ToUpperInvariant()',account)
    def test_wire_api_is_unchanged(self):
        report=json.loads((BUILD/'aethersync-report.json').read_text(encoding='utf-8-sig'))
        self.assertTrue(report['wire_api_hashes'])
        for file,digest in report['wire_api_hashes'].items():
            self.assertEqual(hashlib.sha256((BUILD/file).read_bytes()).hexdigest(),digest,file)
    def test_separate_storage(self):
        lifecycle=(PROJECT/'PluginLifecycle.cs').read_text(encoding='utf-8-sig')
        self.assertIn('PluginInterface.ConfigDirectory.FullName',lifecycle)
        self.assertNotIn('_mainConfig.Current.CacheFolder =',lifecycle)
        storage=(PROJECT/'UI/IntroUi.Storage.cs').read_text(encoding='utf-8-sig')
        self.assertIn('ImGui.Button("Change cache folder...")',storage)
        self.assertIn('_cacheMonitor.StopMonitoring();',storage)

if __name__=='__main__':unittest.main()
