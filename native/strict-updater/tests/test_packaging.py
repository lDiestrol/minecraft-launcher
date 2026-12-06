import importlib.util, pathlib, io, zipfile, unittest, argparse, hashlib, contextlib, uuid, os
ROOT=pathlib.Path(__file__).resolve().parents[3]
spec=importlib.util.spec_from_file_location('strict_package',ROOT/'scripts/strict-updater-package.py')
m=importlib.util.module_from_spec(spec);spec.loader.exec_module(m)
R=pathlib.Path(os.environ['LAUNCHER_R012_WORKSPACE'])
assert R.resolve()==pathlib.Path(r'D:\LauncherBuild\R012')
class StrictPackagingTests(unittest.TestCase):
    def bundle(self,kind):
        out=io.BytesIO()
        with zipfile.ZipFile(out,'w') as z:
            z.writestr('app.nuspec','<package><metadata><id>Synthetic</id><version>1.0.0</version></metadata></package>')
            b=(R/'native-output/Update.exe').read_bytes()
            if kind=='stock':b=(R/'tools/stock-update_x64.exe').read_bytes()
            z.writestr('other/Squirrel.exe' if kind=='alias' else 'lib/app/Squirrel.exe',b)
            if kind=='duplicate':z.writestr('OTHER/squirrel.exe',b)
            if kind=='escape':z.writestr('lib/app/../../escape',b'x')
            if kind=='certificate':z.writestr('lib/app/test.pfx',b'x')
            if kind=='diagnostic':z.writestr('lib/app/BootstrapperDiagnostic.exe',b'x')
        return out.getvalue()
    def test_actual_strict_full(self):self.assertIsNotNone(m.package(self.bundle('valid')))
    def test_stock_same_version_rejected(self):
        with self.assertRaises(ValueError):m.package(self.bundle('stock'))
    def test_alias_rejected(self):
        with self.assertRaises(ValueError):m.package(self.bundle('alias'))
    def test_duplicate_rejected(self):
        with self.assertRaises(ValueError):m.package(self.bundle('duplicate'))
    def test_traversal_rejected(self):
        with self.assertRaises(ValueError):m.package(self.bundle('escape'))
    def test_private_certificate_rejected(self):
        with self.assertRaises(ValueError):m.package(self.bundle('certificate'))
    def test_diagnostic_executable_rejected(self):
        with self.assertRaises(ValueError):m.package(self.bundle('diagnostic'))
    def test_wrong_native_digest_rejected(self):
        b=bytearray((R/'native-output/Update.exe').read_bytes());b[-1]^=1
        with self.assertRaises(ValueError):m.updater(b)
    def test_existing_stage_untouched(self):
        stage=R/'sdk-tests/package-negative'/uuid.uuid4().hex;stage.mkdir(parents=True);p=stage/'sentinel';p.write_bytes(b'preserved')
        a=argparse.Namespace(updater=R/'native-output/Update.exe',vpk=pathlib.Path(os.environ['R012_VPK_ARCHIVE']),stage=stage)
        with self.assertRaises(ValueError):m.prepare(a)
        self.assertEqual(p.read_bytes(),b'preserved')
    def test_wrong_vpk_digest_no_stage(self):
        stage=R/'sdk-tests/package-negative'/uuid.uuid4().hex
        a=argparse.Namespace(updater=R/'native-output/Update.exe',vpk=R/'native-output/Update.exe',stage=stage)
        with self.assertRaises(ValueError):m.prepare(a)
        self.assertFalse(stage.exists())
if __name__=='__main__':unittest.main()
