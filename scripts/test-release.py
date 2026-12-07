#!/usr/bin/env python3
"""Release engineering unit tests; no .NET or GitHub credentials required."""
import importlib.util
import json
import os
import pathlib
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

ROOT = pathlib.Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location('release_pipeline', ROOT / 'scripts/release.py')
release = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(release)


class ReleaseTests(unittest.TestCase):
	def setUp(self):
		self.temp = tempfile.TemporaryDirectory()
		self.root = pathlib.Path(self.temp.name)
		self.cyber, self.runtime = release.versions()
		self.tag = 'v' + self.cyber
		self.commit = '1' * 40

	def tearDown(self):
		self.temp.cleanup()

	def assets(self):
		output = self.root / 'assets'
		output.mkdir()
		for rid in release.RELEASE_RIDS:
			stage = self.root / rid
			metadata = stage / 'versions' / self.cyber / 'sdk.json'
			metadata.parent.mkdir(parents=True)
			metadata.write_text(json.dumps({'version': self.cyber, 'rid': rid, 'sourceCommit': self.commit}))
			ext = '.exe' if rid.startswith('win-') else ''
			for part, tool in (('compiler', 'cyberc'), ('build', 'cyber'), ('runtime', 'lumine')):
				for suffix in ('.dll', '.runtimeconfig.json', '.deps.json', ext):
					file = metadata.parent / part / (tool + suffix)
					file.parent.mkdir(exist_ok=True)
					file.write_bytes(b'unit-test fixture')
			stdlib = metadata.parent / 'compiler/stdlib'
			stdlib.mkdir()
			for source in (ROOT / 'stdlib/src').glob('*.cyber'):
				(stdlib / (source.stem + '.cylib')).write_bytes(b'unit-test fixture')
			for name in ('current.txt', 'cyber.cmd', 'cyberc.cmd', 'cpm.cmd', 'lumine.cmd',
						 'cyber', 'cyberc', 'cpm', 'lumine', 'invoke-cyber.sh'):
				(stage / name).write_bytes(b'unit-test fixture')
			target = output / f'Cyber-SDK-{self.cyber}-{rid}.zip'
			release.zip_tree(stage, target)
			(output / (target.name + '.sha256')).write_text(f'{release.sha256(target)}  {target.name}\n')
		return output

	def test_tag_matches_source_version(self):
		release.validate_tag(self.tag)
		for wrong in ('v99.0.0', '0.1.0', self.tag+'-preview', '../'+self.tag):
			with self.assertRaises(RuntimeError):
				release.validate_tag(wrong)

	def test_zip_roundtrip_and_modes(self):
		root = self.root / 'input'
		root.mkdir()
		launcher = root / 'launcher'
		launcher.write_bytes(b'#!/bin/sh\nexit 0\n')
		launcher.chmod(0o755)
		(root/'file.txt').write_text('payload')
		target = self.root/'archive.zip'
		release.zip_tree(root, target)
		extracted = self.root/'output'
		release.unpack_own_archive(target, extracted)
		self.assertEqual((extracted/'launcher').read_bytes(), launcher.read_bytes())
		self.assertEqual((extracted/'file.txt').read_text(), 'payload')
		if os.name != 'nt':
			self.assertTrue(os.access(extracted/'launcher', os.X_OK))

	def test_assets_checksums_and_tamper(self):
		directory = self.assets()
		with patch.object(release, 'source_commit', return_value=self.commit):
			files = release.checked_assets(directory, self.tag)
			self.assertEqual(files[-1].name, 'SHA256SUMS.txt')
			self.assertEqual(len(files[-1].read_text().splitlines()), len(release.RELEASE_RIDS))
			with files[0].open('ab') as stream:
				stream.write(b'corruption')
			with self.assertRaisesRegex(RuntimeError, 'Checksum mismatch'):
				release.checked_assets(directory, self.tag)

	def test_wrong_commit_rejected(self):
		directory = self.assets()
		with patch.object(release, 'source_commit', return_value='2'*40):
			with self.assertRaisesRegex(RuntimeError, 'commit mismatch'):
				release.checked_assets(directory, self.tag)

	def test_published_immutable_release_rejected(self):
		directory = self.assets()
		calls = []
		def fake_run(*args, **kwargs):
			calls.append(args)
			if args[:2] == ('gh', 'api'):
				return self.commit
			return json.dumps({'isDraft': False, 'isImmutable': True, 'assets': []})
		with patch.object(release, 'source_commit', return_value=self.commit), patch.object(release, 'run', side_effect=fake_run):
			with self.assertRaisesRegex(RuntimeError, 'immutable'):
				release.publish(directory, self.tag, 'owner/repo')
		self.assertFalse(any(c[:3] == ('gh', 'release', 'upload') for c in calls))

	def test_publish_draft_uploads_checksums_last(self):
		directory = self.assets()
		calls = []
		def fake_run(*args, **kwargs):
			calls.append(args)
			if args[:2] == ('gh', 'api'):
				return self.commit
			if args[:3] == ('gh', 'release', 'view'):
				return json.dumps({'isDraft': True, 'isImmutable': False, 'assets': []})
			return ''
		with patch.object(release, 'source_commit', return_value=self.commit), patch.object(release, 'run', side_effect=fake_run):
			release.publish(directory, self.tag, 'owner/repo', draft=True)
		uploads = [c for c in calls if c[:3] == ('gh', 'release', 'upload')]
		self.assertEqual(len(uploads), len(release.RELEASE_RIDS) + 1)
		self.assertEqual(pathlib.Path(uploads[-1][4]).name, 'SHA256SUMS.txt')
		self.assertEqual(calls[-1][:3], ('gh', 'release', 'edit'))
		self.assertTrue(all('--clobber' not in c for c in calls))

	def test_conflicting_existing_asset_blocks_all_uploads(self):
		directory = self.assets()
		files = sorted(directory.glob('*.zip'))
		calls = []
		def fake_run(*args, **kwargs):
			calls.append(args)
			if args[:2] == ('gh', 'api'):
				return self.commit
			if args[:3] == ('gh', 'release', 'view'):
				return json.dumps({'isDraft': False, 'isImmutable': False, 'assets': [{'name': files[0].name}]})
			if args[:3] == ('gh', 'release', 'download'):
				(pathlib.Path(args[args.index('--dir')+1]) / files[0].name).write_bytes(b'previous')
			return ''
		with patch.object(release, 'source_commit', return_value=self.commit), patch.object(release, 'run', side_effect=fake_run):
			with self.assertRaisesRegex(RuntimeError, 'Published asset differs'):
				release.publish(directory, self.tag, 'owner/repo')
		self.assertFalse(any(c[:3] == ('gh', 'release', 'upload') for c in calls))

	def test_auto_release_creates_draft_then_uploads_then_publishes(self):
		directory = self.assets()
		calls = []
		def fake_run(*args, **kwargs):
			calls.append(args)
			if args[:2] == ('gh', 'api'):
				return '[[]]' if args[2].endswith('/releases') else self.commit
			if args[:3] == ('gh', 'release', 'view'):
				return json.dumps({'isDraft': True, 'isImmutable': False, 'assets': []})
			return ''
		with patch.object(release, 'source_commit', return_value=self.commit), patch.object(release, 'run', side_effect=fake_run):
			release.publish(directory, self.tag, 'owner/repo', auto=True)
		create = next(c for c in calls if c[:3] == ('gh', 'release', 'create'))
		self.assertIn('--draft', create)
		self.assertIn('--verify-tag', create)
		self.assertIn('macOS builds are temporarily disabled', create[-1])
		uploads = [c for c in calls if c[:3] == ('gh', 'release', 'upload')]
		self.assertEqual(len(uploads), 4)
		self.assertLess(calls.index(create), calls.index(uploads[0]))
		self.assertEqual(calls[-1][:3], ('gh', 'release', 'edit'))

	def test_auto_release_does_not_create_on_api_error(self):
		directory = self.assets()
		calls = []
		def fake_run(*args, **kwargs):
			calls.append(args)
			if args[2].endswith('/releases'):
				raise subprocess.CalledProcessError(1, args)
			return self.commit
		with patch.object(release, 'source_commit', return_value=self.commit), patch.object(release, 'run', side_effect=fake_run):
			with self.assertRaises(subprocess.CalledProcessError):
				release.publish(directory, self.tag, 'owner/repo', auto=True)
		self.assertFalse(any(c[:2] == ('gh', 'release') for c in calls))

	def test_missing_compiler_blocks_publication(self):
		directory = self.assets()
		rid = release.RELEASE_RIDS[0]
		stage = self.root / rid
		(stage / 'versions' / self.cyber / 'compiler/cyberc.dll').unlink()
		target = directory / f'Cyber-SDK-{self.cyber}-{rid}.zip'
		release.zip_tree(stage, target)
		(directory / (target.name + '.sha256')).write_text(f'{release.sha256(target)}  {target.name}\n')
		with patch.object(release, 'source_commit', return_value=self.commit), patch.object(release, 'run') as command:
			with self.assertRaisesRegex(RuntimeError, 'Incomplete SDK.*cyberc.dll'):
				release.publish(directory, self.tag, 'owner/repo', auto=True)
		command.assert_not_called()

	def test_automatic_matrix_excludes_macos(self):
		self.assertEqual(release.RELEASE_RIDS, ('win-x64', 'linux-x64', 'linux-arm64'))
		for name in ('cyber-ci.yml', 'release.yml'):
			text = (ROOT / '.github/workflows' / name).read_text()
			self.assertNotIn('macos-', text)
			self.assertNotIn('osx-', text)
		with patch.object(release.platform, 'system', return_value='Darwin'), patch.object(release.platform, 'machine', return_value='arm64'):
			self.assertEqual(release.host_rid(), 'osx-arm64')

	@unittest.skipIf(os.name == 'nt', 'POSIX launcher test')
	def test_posix_sdk_launcher_project_pin_and_arguments(self):
		sdk = self.root/'SDK with spaces'
		sdk.mkdir()
		for name in ('cyber','cyberc','cpm','lumine','invoke-cyber.sh'):
			shutil.copy2(ROOT/'scripts/sdk'/name, sdk/name)
			(sdk/name).chmod(0o755)
		(sdk/'current.txt').write_text('0.0.1\n')
		version = sdk/'versions'/self.cyber
		for folder, filename in [('compiler','cyberc.dll'),('compiler/stdlib','core.cylib'),('build','cyber.dll'),('runtime','lumine.dll')]:
			p = version/folder/filename
			p.parent.mkdir(parents=True, exist_ok=True)
			p.touch()
		project = self.root/'project with spaces'
		project.mkdir()
		(project/'.cyber-version').write_text(self.cyber+'\n')
		manifest = project/'App.cyberproj'
		manifest.touch()
		fake_bin = self.root/'bin'
		fake_bin.mkdir()
		fake = fake_bin/'dotnet'
		fake.write_text('#!/bin/sh\nprintf "%s\\n" "$CYBER_VERSION" "$CYBER_STDLIB" "$@"\n')
		fake.chmod(0o755)
		env = release.build_env()
		env['PATH'] = str(fake_bin)+os.pathsep+env['PATH']
		output = subprocess.check_output([str(sdk/'cpm'),'restore',str(manifest),'--offline'], cwd=self.root, env=env, text=True).splitlines()
		self.assertEqual(output, [self.cyber, str(version/'compiler/stdlib'), str(version/'compiler/cyberc.dll'), 'package','restore',str(manifest),'--offline'])
		env['CYBER_VERSION'] = '../escape'
		failed = subprocess.run([str(sdk/'cyber'),'--version'],cwd=project,env=env,capture_output=True)
		self.assertNotEqual(failed.returncode,0)


if __name__ == '__main__':
	unittest.main(verbosity=2)
