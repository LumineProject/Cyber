#!/usr/bin/env python3
"""One build/test/package pipeline for contributors and GitHub Actions (Python 3.10+)."""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import platform
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CONFIG = 'Release'
PROJECTS = {
	'compiler': 'src/Cyber.Compiler/Cyber.Compiler.csproj',
	'build': 'src/Cyber.Build/Cyber.Build.csproj',
	'runtime': 'src/Lumine.Runtime.Cli/Lumine.Runtime.Cli.csproj',
}
TESTS = ['Cyber.Compiler.Tests', 'Cyber.Build.Tests']
SELECTORS = ['--local-storage-only', '--crypto-lowering-only', '--static-aliases-only',
			 '--stdlib-contracts-only', '--expression-types-only']
# GitHub distribution only; host_rid() and local packaging still support macOS.
RELEASE_RIDS = ('win-x64', 'linux-x64', 'linux-arm64')
VERSION_RE = re.compile(r'(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\Z')


def require(condition, message):
	if not condition:
		raise RuntimeError(message)


def versions():
	tree = ET.parse(ROOT / 'Directory.Build.props')
	result = tuple(tree.findtext('./PropertyGroup/' + key) for key in ('CyberVersion', 'LumineVersion'))
	for value in result:
		require(value is not None and VERSION_RE.fullmatch(value) and all(int(part) <= 65534 for part in value.split('.')),
				f'Invalid stable three-part assembly/CYLIB version: {value!r}')
	return result


def validate_tag(tag):
	cyber, _ = versions()
	require(tag == 'v' + cyber, f'Release tag must be v{cyber}, got {tag!r}. Update Directory.Build.props before tagging.')


def run(*args, cwd=ROOT, env=None, capture=False):
	command = [str(x) for x in args]
	print('+', subprocess.list2cmdline(command), flush=True)
	result = subprocess.run(command, cwd=cwd, env=env, check=True,
							stdout=subprocess.PIPE if capture else None,
							text=True, encoding='utf-8' if capture else None,
							errors='replace' if capture else None)
	return result.stdout.strip() if capture else None


def build_env():
	env = dict(os.environ)
	# Never resolve compiler or libraries through an installed SDK or local CPM cache.
	for name in ('CYBER_HOME', 'CYBER_SDK_ROOT', 'CYBER_VERSION', 'CYBERC_DLL', 'CYBER_COMPILER',
				 'CYBER_STDLIB', 'CYBER_LIBRARY_PATH', 'CYBER_PACKAGE_CACHE', 'CYBER_PACKAGE_HOME'):
		env.pop(name, None)
	env.pop('PYTHONOPTIMIZE', None)
	env.update(DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1', PYTHONUTF8='1')
	return env


def dll(project, name):
	return ROOT / Path(project).parent / 'bin' / CONFIG / 'net10.0' / (name + '.dll')


def test_dll(name):
	return ROOT / 'tests' / name / 'bin' / CONFIG / 'net10.0' / (name + '.dll')


def check_version(command, title, version, env, cwd=ROOT):
	output = run(*command, '--version', cwd=cwd, env=env, capture=True)
	first = output.splitlines()[0] if output else ''
	require(first == title + version or first.startswith(title + version + '+'),
			f'Version mismatch: expected {title}{version}, got {first!r}')
	print(first)


def stdlib_audit(directory):
	cyber, _ = versions()
	expected = {p.stem for p in (ROOT / 'stdlib/src').glob('*.cyber')}
	files = {p.stem: p for p in directory.glob('*.cylib')}
	require(expected and files.keys() == expected,
			f'Stdlib mismatch: missing={sorted(expected-files.keys())}, extra={sorted(files.keys()-expected)}')
	spec = importlib.util.spec_from_file_location('cylib_audit', ROOT / 'scripts/audit-cylib.py')
	audit = importlib.util.module_from_spec(spec)
	sys.modules[spec.name] = audit
	spec.loader.exec_module(audit)
	for name, file in sorted(files.items()):
		info = audit.parse(file)
		require(info['module'] == 'std/' + name and info['version'] == cyber,
				f'Wrong module/version in {file}: {info["module"]} {info["version"]}')
	print(f'[OK] {len(files)} verified CYLIB v1 modules, version {cyber}')


def verify(env):
	cyber, runtime = versions()
	require(shutil.which('dotnet'), 'Install .NET SDK 10 (global.json).')
	sdk = run('dotnet', '--version', env=env, capture=True)
	require(sdk.startswith('10.'), f'Expected .NET SDK 10, got {sdk}')
	run(sys.executable, 'scripts/check-layout.py', env=env)
	run(sys.executable, 'scripts/test-release.py', env=env)
	run(sys.executable, 'scripts/docs/generate.py', '--check', env=env)
	run(sys.executable, 'scripts/docs/test-docs.py', env=env)
	# Explicit project list: NativeAOT needs platform-specific linkers and is not part of this managed SDK.
	for project in PROJECTS.values():
		run('dotnet', 'build', project, '-c', CONFIG, '-t:Rebuild', '--no-incremental',
			'-p:UseSharedCompilation=false', '--nologo', env=env)
	check_version(['dotnet', dll(PROJECTS['compiler'], 'cyberc')], 'Cyber Compiler ', cyber, env)
	check_version(['dotnet', dll(PROJECTS['build'], 'cyber')], 'Cyber.Build ', cyber, env)
	check_version(['dotnet', dll(PROJECTS['runtime'], 'lumine')], 'Lumine Runtime ', runtime, env)
	run(sys.executable, ROOT / 'scripts/build-stdlib.py', '--configuration', CONFIG,
		'--skip-compiler-build', env=env)
	stdlib = ROOT / 'stdlib/compiled'
	stdlib_audit(stdlib)
	tests_env = {**env, 'CYBER_STDLIB': str(stdlib)}
	run(sys.executable, ROOT / 'scripts/test-cpm.py', dll(PROJECTS['compiler'], 'cyberc'), env=tests_env)
	for name in TESTS:
		run('dotnet', 'build', f'tests/{name}/{name}.csproj', '-c', CONFIG,
			'-t:Rebuild', '--no-incremental', '-p:UseSharedCompilation=false', '--nologo', env=tests_env)
		if name == 'Cyber.Compiler.Tests':
			run('dotnet', test_dll(name), *SELECTORS, env=tests_env)
		run('dotnet', test_dll(name), env=tests_env)
	run(sys.executable, ROOT / 'scripts/test-backend-plugin.py', env=tests_env)
	print('[OK] Release verification complete')


def host_rid():
	system = {'Windows': 'win', 'Linux': 'linux', 'Darwin': 'osx'}.get(platform.system())
	machine = {'amd64': 'x64', 'x86_64': 'x64', 'arm64': 'arm64', 'aarch64': 'arm64'}.get(platform.machine().lower())
	require(system and machine, f'Unsupported SDK host: {platform.system()} {platform.machine()}')
	return f'{system}-{machine}'


def sha256(path):
	with path.open('rb') as stream:
		return hashlib.file_digest(stream, 'sha256').hexdigest() if hasattr(hashlib, 'file_digest') else hashlib.sha256(stream.read()).hexdigest()


def source_commit(env):
	if not shutil.which('git') or not (ROOT / '.git').exists():
		return None
	return run('git', 'rev-parse', 'HEAD', env=env, capture=True)


def zip_tree(root, output):
	# Preserve executable Unix launchers and apphosts. Fixed archive timestamps, not a claim of deterministic compilation.
	with zipfile.ZipFile(output, 'w', compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
		for path in sorted(root.rglob('*')):
			if not path.is_file():
				continue
			info = zipfile.ZipInfo(path.relative_to(root).as_posix(), date_time=(2020, 1, 1, 0, 0, 0))
			info.create_system = 3
			info.external_attr = (stat.S_IFREG | (path.stat().st_mode & 0o777)) << 16
			info.compress_type = zipfile.ZIP_DEFLATED
			with path.open('rb') as stream, archive.open(info, 'w') as destination:
				shutil.copyfileobj(stream, destination)
	with zipfile.ZipFile(output) as archive:
		require(archive.testzip() is None, 'ZIP CRC validation failed')


def unpack_own_archive(archive_path, destination):
	with zipfile.ZipFile(archive_path) as archive:
		for item in archive.infolist():
			target = destination / item.filename
			require(not item.filename.startswith('/') and '\\' not in item.filename and '..' not in Path(item.filename).parts,
					f'Unsafe archive path: {item.filename}')
			target.parent.mkdir(parents=True, exist_ok=True)
			with archive.open(item) as source, target.open('wb') as out:
				shutil.copyfileobj(source, out)
			if os.name != 'nt':
				target.chmod((item.external_attr >> 16) & 0o777)


def smoke_sdk(root, env):
	cyber, runtime = versions()
	installed = root / 'versions' / cyber
	compiler = installed / 'compiler' / 'cyberc.dll'
	stdlib = compiler.parent / 'stdlib'
	# Use the extracted SDK, not a build directory or caller's environment.
	stdlib_audit(stdlib)
	sdk_env = {**env, 'CYBER_PACKAGE_HOME': str(root.parent / 'isolated-cpm')}
	check_version(['dotnet', compiler], 'Cyber Compiler ', cyber, sdk_env, cwd=root)
	check_version(['dotnet', installed / 'build/cyber.dll'], 'Cyber.Build ', cyber, sdk_env, cwd=root)
	check_version(['dotnet', installed / 'runtime/lumine.dll'], 'Lumine Runtime ', runtime, sdk_env, cwd=root)
	# Invoke the actual version selector on Windows without cmd.exe string re-parsing.
	# The .cmd shims delegate to this same script.
	def tool(name, *args):
		if os.name == 'nt':
			selected = 'cyberc' if name == 'cpm' else name
			if name == 'cpm':
				args = ('package', *args)
			run('powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
				'-File', root / 'Invoke-Cyber.ps1', *args, cwd=work,
				env={**sdk_env, 'CYBER_SDK_TOOL': selected})
		else:
			run(root / name, *args, cwd=work, env=sdk_env)
	work = root.parent / 'smoke-project'
	work.mkdir()
	tool('cyber', 'new', 'ReleaseSmoke')
	project = work / 'ReleaseSmoke' / 'ReleaseSmoke.cyberproj'
	tool('cpm', 'restore', project, '--offline')
	tool('cyber', 'check', project, '--locked', '--offline')
	tool('cyber', 'run', project, '--locked', '--offline')
	tool('lumine', '--version')
	print('[OK] Extracted SDK: shims, project creation, CPM, compiler and VM')


def package(env, output, rid, tag=None):
	cyber, runtime = versions()
	require(rid == host_rid(), f'Package and smoke test on the target host: requested {rid}, host {host_rid()}')
	output.mkdir(parents=True, exist_ok=True)
	name = f'Cyber-SDK-{cyber}-{rid}.zip'
	with tempfile.TemporaryDirectory(prefix='cyber-release-') as tmp:
		work = Path(tmp)
		root = work / 'sdk'
		release = root / 'versions' / cyber
		for part, project in PROJECTS.items():
			target = release / part
			run('dotnet', 'publish', project, '-c', CONFIG, '-r', rid, '--self-contained', 'false',
				'-p:UseAppHost=true', '-o', target, '--nologo', env=env)
		compiled = release / 'compiler/stdlib'
		# Never publish stale copies from MSBuild item evaluation.
		if compiled.exists():
			shutil.rmtree(compiled)
		shutil.copytree(ROOT / 'stdlib/compiled', compiled)
		stdlib_audit(compiled)
		(root / 'current.txt').write_text(cyber + '\n', encoding='ascii')
		for name_ in ('Invoke-Cyber.ps1', 'Set-CyberVersion.ps1', 'cyber.cmd', 'cyberc.cmd', 'cpm.cmd', 'lumine.cmd',
					  'invoke-cyber.sh', 'cyber', 'cyberc', 'cpm', 'lumine'):
			dest = root / name_
			shutil.copy2(ROOT / 'scripts/sdk' / name_, dest)
			if name_ in ('invoke-cyber.sh', 'cyber', 'cyberc', 'cpm', 'lumine'):
				dest.chmod(0o755)
		for directory in ('include', 'sdk/cmake'):
			shutil.copytree(ROOT / directory, release / directory)
		for name_ in ('CHANGELOG.md',):
			shutil.copy2(ROOT / name_, root / name_)
		shutil.copy2(ROOT / 'docs/INSTALL.md', root / 'INSTALL.md')
		for file in ROOT.glob('LICENSE*'):
			if file.is_file():
				shutil.copy2(file, root / file.name)
		for file in ROOT.glob('NOTICE*'):
			if file.is_file():
				shutil.copy2(file, root / file.name)
		meta = {'version': cyber, 'lumineVersion': runtime, 'configuration': CONFIG, 'rid': rid,
				'deployment': 'framework-dependent', 'requiredDotnetRuntime': '10.0', 'sourceCommit': source_commit(env),
				'build': 'build/cyber.dll', 'compiler': 'compiler/cyberc.dll', 'runtime': 'runtime/lumine.dll',
				'stdlib': 'compiler/stdlib', 'standardLibraryModules': sorted(p.name for p in compiled.glob('*.cylib'))}
		require(tag is None or meta['sourceCommit'], 'Tagged packaging requires a git checkout')
		(release / 'sdk.json').write_text(json.dumps(meta, indent=2) + '\n', encoding='utf-8')
		archive = work / name
		zip_tree(root, archive)
		extracted = work / 'extracted SDK'
		unpack_own_archive(archive, extracted)
		smoke_sdk(extracted, env)
		# Publish only after all checks, replacing only this local output file.
		target = output / name
		staged = output / (name + '.tmp')
		shutil.copyfile(archive, staged)
		os.replace(staged, target)
		(output / (name + '.sha256')).write_text(f'{sha256(target)}  {name}\n', encoding='ascii')
		print(f'[OK] {target}')


def checked_assets(directory, tag):
	validate_tag(tag)
	cyber, _ = versions()
	assets = []
	commit = source_commit(build_env())
	require(commit is not None, 'Publication requires a git checkout')
	for rid in RELEASE_RIDS:
		name = f'Cyber-SDK-{cyber}-{rid}.zip'
		archive = directory / name
		checksum = directory / (name + '.sha256')
		require(archive.is_file() and checksum.is_file(), f'Missing release artifact: {name}')
		digest = sha256(archive)
		require(checksum.read_text(encoding='ascii').strip() == f'{digest}  {name}', f'Checksum mismatch: {name}')
		with zipfile.ZipFile(archive) as z:
			require(z.testzip() is None, f'Invalid archive: {name}')
			meta = json.loads(z.read(f'versions/{cyber}/sdk.json'))
			require(meta['version'] == cyber and meta['rid'] == rid and meta['sourceCommit'] == commit,
					f'SDK metadata/commit mismatch: {name}')
			prefix = f'versions/{cyber}/'
			ext = '.exe' if rid.startswith('win-') else ''
			files = [
				f'{part}/{tool}{suffix}'
				for part, tool in (('compiler', 'cyberc'), ('build', 'cyber'), ('runtime', 'lumine'))
				for suffix in ('.dll', '.runtimeconfig.json', '.deps.json', ext)
			]
			files += ['compiler/stdlib/' + path.stem + '.cylib'
				for path in sorted((ROOT / 'stdlib/src').glob('*.cyber'))]
			required = [prefix + path for path in files]
			required += ['current.txt', 'cyber.cmd', 'cyberc.cmd', 'cpm.cmd', 'lumine.cmd'] if ext else [
				'current.txt', 'cyber', 'cyberc', 'cpm', 'lumine', 'invoke-cyber.sh']
			entries = {item.filename: item for item in z.infolist()}
			for file in required:
				require(file in entries and entries[file].file_size > 0, f'Incomplete SDK {name}: {file}')
		assets.append(archive)
	checksum = directory / 'SHA256SUMS.txt'
	checksum.write_text(''.join(f'{sha256(p)}  {p.name}\n' for p in assets), encoding='ascii')
	return [*assets, checksum]


def release_notes(tag):
	return (
		f'Cyber SDK {tag[1:]} — prebuilt compiler, project CLI, CPM, Lumine Runtime and verified standard library.\n\n'
		'**Downloads:** Windows x64, Linux x64 and Linux ARM64.\n\n'
		'Automated macOS builds are temporarily disabled; no macOS SDK archive is published. '
		'Local macOS source builds remain available, but are not covered by the current CI matrix.\n\n'
		'Install .NET Runtime 10.0, verify SHA256SUMS.txt and extract the matching ZIP. '
		'Native LLVM/mobile toolchains and NativeAOT embedding binaries are not included.'
	)


def ensure_release(repository, tag):
	# A failed API call must abort, not be interpreted as a missing release.
	pages = json.loads(run('gh', 'api', f'repos/{repository}/releases',
		'--paginate', '--slurp', capture=True))
	matches = [entry for page in pages for entry in page if entry['tag_name'] == tag]
	require(len(matches) <= 1, f'Multiple releases found for {tag}')
	if not matches:
		run('gh', 'release', 'create', tag, '--repo', repository, '--verify-tag',
			'--draft', '--title', f'Cyber SDK {tag[1:]}', '--notes', release_notes(tag))


def publish(directory, tag, repository, draft=False, auto=False):
	# Only the GitHub upload job needs contents:write; build/test never needs it.
	paths = checked_assets(directory, tag)
	local = source_commit(build_env())
	remote = run('gh', 'api', f'repos/{repository}/commits/{tag}', '--jq', '.sha', capture=True)
	require(local == remote, 'Release tag moved or does not match the built commit')
	if auto:
		ensure_release(repository, tag)
	metadata = json.loads(run('gh', 'release', 'view', tag, '--repo', repository,
							  '--json', 'isDraft,isImmutable,assets', capture=True))
	if auto:
		draft = metadata['isDraft']
	require(not metadata['isImmutable'], 'Published release is immutable; attach assets to a draft before publishing.')
	require(metadata['isDraft'] == draft, 'Expected a draft release' if draft else 'Expected an already published release')
	existing = {a['name']: a for a in metadata['assets']}
	missing = []
	# Preflight all existing assets before uploading any. Never overwrite a release binary.
	with tempfile.TemporaryDirectory(prefix='cyber-release-existing-') as tmp:
		for path in paths:
			if path.name not in existing:
				missing.append(path)
				continue
			run('gh', 'release', 'download', tag, '--repo', repository, '--pattern', path.name, '--dir', tmp)
			require(sha256(Path(tmp) / path.name) == sha256(path), f'Published asset differs: {path.name}. Use a new version.')
	for path in missing:  # SHA256SUMS.txt goes last.
		run('gh', 'release', 'upload', tag, str(path), '--repo', repository)
	if draft:
		run('gh', 'release', 'edit', tag, '--repo', repository, '--draft=false')
	print('[OK] GitHub Release assets attached without replacing existing files')


def main():
	require(sys.flags.optimize == 0, 'Release audits require Python assertions; do not use -O.')
	parser = argparse.ArgumentParser(description=__doc__)
	sub = parser.add_subparsers(dest='command', required=True)
	sub.add_parser('verify', help='Build and run all release-gate tests')
	build = sub.add_parser('build', help='Verify, publish and smoke-test a managed SDK ZIP for the current host')
	build.add_argument('--tag')
	build.add_argument('--rid', default=None)
	build.add_argument('--output', type=Path, default=ROOT / 'artifacts/release')
	pub = sub.add_parser('publish', help='Verify and attach all release artifacts through GitHub CLI')
	pub.add_argument('--tag', required=True)
	pub.add_argument('--repository', required=True)
	pub.add_argument('--directory', type=Path, required=True)
	mode = pub.add_mutually_exclusive_group()
	mode.add_argument('--draft', action='store_true')
	mode.add_argument('--auto', action='store_true', help='Create a draft when absent and publish after upload')
	args = parser.parse_args()
	if args.command == 'publish':
		publish(args.directory.resolve(), args.tag, args.repository, args.draft, args.auto)
	else:
		if args.command == 'build' and args.tag:
			validate_tag(args.tag)
			commit = source_commit(build_env())
			require(commit is not None, 'Tagged packaging requires a git checkout')
			tag_commit = run('git', 'rev-parse', args.tag + '^{}', env=build_env(), capture=True)
			require(commit == tag_commit, 'HEAD does not match the requested tag')
			require(not run('git', 'status', '--porcelain', '--untracked-files=normal', env=build_env(), capture=True),
					'Tagged packaging requires a clean working tree')
		with tempfile.TemporaryDirectory(prefix='cyber-release-cache-') as cache:
			env = build_env()
			env['CYBER_PACKAGE_HOME'] = str(Path(cache) / 'packages')
			env['CYBER_PACKAGE_CACHE'] = str(Path(cache) / 'legacy')
			verify(env)
			if args.command == 'build':
				package(env, args.output.resolve(), args.rid or host_rid(), args.tag)


if __name__ == '__main__':
	try:
		main()
	except (RuntimeError, OSError, ValueError, subprocess.CalledProcessError, zipfile.BadZipFile) as exc:
		print(f'error: {exc}', file=sys.stderr)
		sys.exit(1)
