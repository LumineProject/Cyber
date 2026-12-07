#!/usr/bin/env python3
"""CPM integration suite. Run after rebuilding cyberc and the CYLIB v1 stdlib.
Usage: python scripts/test-cpm.py [path/to/cyberc.dll|path/to/cyberc]
Does not access the network; isolates all package and project files.
"""
import hashlib
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import zipfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
COMPILER = pathlib.Path(sys.argv[1] if len(sys.argv) > 1 else ROOT / 'src/Cyber.Compiler/bin/Release/net10.0/cyberc.dll').resolve()
if not COMPILER.is_file():
	raise SystemExit(f'Compiler not found: {COMPILER}. Rebuild Cyber.Compiler first.')
COMMAND = ['dotnet', str(COMPILER)] if COMPILER.suffix == '.dll' else [str(COMPILER)]
STDLIB = ROOT / 'stdlib/compiled'


def require_stdlib():
	"""Fail early on a stale/incomplete checkout, before testing the resolver."""
	expected = {p.stem for p in (ROOT / 'stdlib/src').glob('*.cyber')}
	actual = {p.stem: p for p in STDLIB.glob('*.cylib')}
	missing = sorted(expected - actual.keys())
	unexpected = sorted(actual.keys() - expected)
	stale = []
	for module, path in sorted(actual.items()):
		with path.open('rb') as stream:
			header = stream.read(32)
		if len(header) != 32 or header[:4] != b'CYLB':
			stale.append(f'{module}: invalid or truncated header')
		else:
			version = int.from_bytes(header[4:6], 'little')
			if version != 1:
				stale.append(f'{module}: CYLIB v{version}')
	if not expected or missing or unexpected or stale:
		details = []
		if not expected:
			details.append('No stdlib sources found.')
		if missing:
			details.append('Missing: ' + ', '.join(missing))
		if unexpected:
			details.append('Unexpected: ' + ', '.join(unexpected))
		if stale:
			details.append('Invalid/stale: ' + ', '.join(stale))
		raise SystemExit('CPM integration tests require the rebuilt CYLIB v1 stdlib.\n'
						 + '\n'.join(details)
						 + '\nRun Verify-Cyber-CPM.ps1 (or build-stdlib.ps1 with the matching configuration) first.')
	print(f'[OK] stdlib preflight: {len(actual)} CYLIB v1 module headers')


require_stdlib()


def write_json(path, data):
	path.parent.mkdir(parents=True, exist_ok=True)
	path.write_text(json.dumps(data, indent=2) + '\n', encoding='utf-8')


with tempfile.TemporaryDirectory(prefix='cyber-cpm-test-') as name:
	tmp = pathlib.Path(name)
	env = dict(os.environ, CYBER_PACKAGE_HOME=str(tmp / 'store'))
	env.pop('CYBER_LIBRARY_PATH', None)
	env['CYBER_STDLIB'] = str(STDLIB)
	project = tmp / 'App/App.cyberproj'
	lock = project.with_name('cyber.lock')
	write_json(project, {'name':'App', 'root':'main.cyber', 'language':'script', 'target':'lumine', 'packages':{}})
	source = project.with_name('main.cyber')
	source.write_text('fn main() -> i32 { return 0i32; }\n', encoding='utf-8')

	def run(*args, fail=False):
		proc = subprocess.run(COMMAND + [str(x) for x in args], cwd=tmp, env=env, text=True, capture_output=True, timeout=180)
		if (proc.returncode != 0) != fail:
			raise AssertionError(f'Command {args} exit {proc.returncode}\n{proc.stdout}\n{proc.stderr}')
		return proc.stdout

	def cpm(*args, fail=False):
		return run('package', *args, fail=fail)

	def req(version='*', source='local'):
		return {'version': version, 'source': source}

	def pack(id, version, dependencies=None, extra=None, library=None, import_local=True, variant=''):
		stage = tmp / 'staging' / f'{id}-{version}{variant}'
		stage.mkdir(parents=True)
		manifest = {'formatVersion':1, 'id':id, 'version':version, 'type':'meta', 'exports':{}, 'dependencies':dependencies or {}}
		if library:
			module, lib = library
			relative = 'lib/common/probe.cylib'
			(stage / relative).parent.mkdir(parents=True)
			shutil.copyfile(lib, stage / relative)
			manifest.update(type='library', exports={module:{'library':relative}})
		manifest.update(extra or {})
		write_json(stage / 'package.json', manifest)
		output = tmp / 'dist' / f'{id}-{version}{variant}.cypkg'
		cpm('pack', stage, output)
		cpm('verify', output)
		if import_local:
			cpm('local', 'add', output)
		return output

	def graph():
		value = json.loads(lock.read_text(encoding='utf-8'))
		assert value['formatVersion'] == 1 and value['kind'] == 'cpm-lock'
		return {p['id']:p for p in value['packages']}

	def add(id, version='*', fail=False):
		return cpm('add', project, f'{id}@{version}', '--local', '--offline', fail=fail)

	def unchanged(action):
		before = (project.read_bytes(), lock.read_bytes())
		action()
		assert before == (project.read_bytes(), lock.read_bytes()), 'Failed operation modified project/lock'

	core1 = pack('Acme.Core','1.0.0')
	pack('Acme.Core','1.5.0')
	pack('Acme.Core','2.0.0')
	pack('Acme.Core','3.0.0-beta.1')
	pack('Acme.A','1.0.0',{'Acme.Core':req('^1.0.0')})
	pack('Acme.A','2.0.0',{'Acme.Core':req('^2.0.0')})
	pack('Acme.B','1.0.0',{'Acme.Core':req('^1.0.0')})
	pack('Acme.Bad','1.0.0',{'Acme.Core':req('^2.0.0')})
	add('Acme.A')
	assert graph()['acme.a']['version'] == '2.0.0'
	assert graph()['acme.core']['version'] == '2.0.0'
	add('Acme.B')
	assert graph()['acme.a']['version'] == '1.0.0'
	assert graph()['acme.core']['version'] == '1.5.0'
	unchanged(lambda: add('Acme.Bad', fail=True))
	unchanged(lambda: cpm('add', project, 'Acme.Core', '--offline', fail=True))
	print('[OK] backtracking, transitive constraints, stable preference, source isolation, rollback')

	pack('Acme.Zero','0.2.0'); pack('Acme.Zero','0.2.9'); pack('Acme.Zero','0.3.0')
	add('Acme.Zero','^0.2.0')
	assert graph()['acme.zero']['version'] == '0.2.9'
	pack('Acme.Beta','1.0.0-beta.2'); pack('Acme.Beta','1.0.0-beta.10')
	unchanged(lambda: add('Acme.Beta',fail=True))
	add('Acme.Beta','>=1.0.0-beta.1 <1.0.0')
	assert graph()['acme.beta']['version'] == '1.0.0-beta.10'
	print('[OK] zero-major caret, prerelease policy and numeric prerelease precedence')

	pack('Acme.CycleA','1.0.0',{'Acme.CycleB':req()})
	pack('Acme.CycleB','1.0.0',{'Acme.CycleA':req()})
	unchanged(lambda: add('Acme.CycleA',fail=True))
	pack('Acme.NativeOnly','1.0.0',extra={'runtimes':['native']})
	unchanged(lambda: add('Acme.NativeOnly',fail=True))
	pack('Acme.Features','1.0.0',extra={'featureDependencies':{'featureX':{'Acme.Zero':req('0.2.*')}}})
	add('Acme.Features')
	data = json.loads(project.read_text(encoding='utf-8')); data['features'] = {'featureX':True}; write_json(project,data)
	cpm('restore',project,'--locked','--offline',fail=True)
	cpm('restore',project,'--offline')
	assert 'acme.zero' in graph()['acme.features']['dependencies']
	before = lock.read_bytes()
	cpm('restore',project,'--locked','--offline')
	assert lock.read_bytes() == before
	for invalid in ({'formatVersion': 4}, {'kind': 'module-lock'}, {'kind': None}):
		modified = json.loads(before)
		modified.update(invalid)
		if modified['kind'] is None:
			del modified['kind']
		write_json(lock, modified)
		try:
			cpm('restore', project, '--locked', '--offline', fail=True)
		finally:
			lock.write_bytes(before)
	print('[OK] cycles, compatibility, feature graph, stale lock, exact offline restore')

	local_copy = pack('Acme.Core','1.0.0',extra={'description':'changed content'},import_local=False,variant='-changed')
	cpm('local','add',local_copy,fail=True)
	traversal = tmp / 'traversal.cypkg'
	with zipfile.ZipFile(traversal,'w') as archive:
		archive.writestr('../evil.txt','evil')
	cpm('verify',traversal,fail=True)
	duplicate = tmp / 'duplicate.cypkg'
	with zipfile.ZipFile(duplicate,'w') as archive:
		archive.writestr('package.json','{}'); archive.writestr('PACKAGE.JSON','{}')
	cpm('verify',duplicate,fail=True)
	damaged = tmp / 'damaged.cypkg'
	with zipfile.ZipFile(core1) as original, zipfile.ZipFile(damaged,'w') as archive:
		for entry in original.infolist():
			value = original.read(entry.filename)
			if entry.filename == 'package.json': value += b' '
			archive.writestr(entry, value)
	cpm('verify',damaged,fail=True)
	print('[OK] immutable local version, traversal/duplicate rejection, checksum mismatch')

	cpm('registry','publish-local',tmp/'registry',core1)
	cpm('registry','publish-local',tmp/'registry',core1)
	cpm('registry','publish-local',tmp/'registry',local_copy,fail=True)
	index = json.loads((tmp/'registry/v1/packages/acme.core/versions.json').read_text(encoding='utf-8'))
	entry = index['versions'][0]
	assert hashlib.sha256((tmp/'registry'/entry['download']).read_bytes()).hexdigest() == entry['sha256']
	cpm('source','add','example','https://packages.example.invalid/')
	cpm('source','disable','example')
	assert not json.loads(cpm('source','list'))['example']['enabled']
	cpm('source','remove','example')
	print('[OK] static registry immutable publishing and source configuration')

	# Build a real CYLIB using the existing compiler, then import it from CPM only.
	libsrc = tmp / 'probe.cyber'; libsrc.write_text('pub fn PackageValue() -> i32 { return 7i32; }\n',encoding='utf-8')
	lib = tmp / 'probe.cylib'
	run('pack-source-library','acme/probe',libsrc,lib,'1.0.0')
	pack('Acme.Probe','1.0.0',library=('acme/probe',lib))
	add('Acme.Probe')
	source.write_text('import "acme/probe";\nfn main() -> i32 { return PackageValue(); }\n',encoding='utf-8')
	run('check',project,'--locked','--offline')
	node = graph()['acme.probe']; obj = tmp/'store/cache/objects'/node['sha256']
	(obj/'package.cypkg').unlink()
	run('check',project,'--locked','--offline',fail=True)
	cpm('restore',project,'--locked','--offline')
	run('check',project,'--locked','--offline')
	extracted = obj/'files'/node['modules']['acme/probe']
	clean = extracted.read_bytes(); extracted.write_bytes(clean+b'bad')
	run('check',project,'--locked','--offline',fail=True)
	extracted.write_bytes(clean)
	cpm('cache','clean')
	cpm('cache','verify')
	assert (tmp/'store/local').is_dir()
	cpm('remove',project,'Acme.Probe','--offline')
	run('check',project,'--offline',fail=True)
	print('[OK] actual CYLIB import, build cache-only, offline rehydrate, tamper rejection, remove')

print('CPM integration suite passed.')
