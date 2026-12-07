#!/usr/bin/env python3
"""Build and verify the source-owned standard library on Windows, Linux or macOS."""
from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
IMPORT = re.compile(r'^\s*import\s+"std/([^"/]+)"', re.M)


def dependency_order(sources):
	dependencies = {
		name: tuple(dict.fromkeys(IMPORT.findall(path.read_text(encoding='utf-8-sig'))))
		for name, path in sources.items()
	}
	ordered, visiting, done = [], set(), set()

	def visit(name):
		if name in visiting:
			raise ValueError(f'Stdlib dependency cycle: std/{name}')
		if name in done:
			return
		if name not in sources:
			raise ValueError(f'Missing dependency: std/{name}')
		visiting.add(name)
		for dependency in dependencies[name]:
			visit(dependency)
		visiting.remove(name)
		done.add(name)
		ordered.append(name)

	for name in sorted(sources):
		visit(name)
	return ordered, dependencies


def run(*args, env):
	print('+', subprocess.list2cmdline([str(a) for a in args]), flush=True)
	subprocess.run([str(a) for a in args], cwd=ROOT, env=env, check=True)


def build(configuration='Release', version=None, skip_compiler=False):
	version = version or ET.parse(ROOT / 'Directory.Build.props').findtext('./PropertyGroup/CyberVersion')
	if not version or not re.fullmatch(r'\d+\.\d+\.\d+', version):
		raise ValueError('Expected a three-part stdlib version')
	env = dict(os.environ)
	env.pop('PYTHONOPTIMIZE', None)
	compiler_project = ROOT / 'src/Cyber.Compiler/Cyber.Compiler.csproj'
	compiler = compiler_project.parent / 'bin' / configuration / 'net10.0/cyberc.dll'
	if not skip_compiler:
		run('dotnet', 'build', compiler_project, '-c', configuration, '--no-incremental', '--nologo', env=env)
	if not compiler.is_file():
		raise FileNotFoundError(compiler)
	sources = {p.stem: p for p in (ROOT / 'stdlib/src').glob('*.cyber')}
	if not sources:
		raise ValueError('No stdlib modules found')
	ordered, dependencies = dependency_order(sources)
	with tempfile.TemporaryDirectory(prefix='cyber-stdlib-v1-') as tmp:
		stage = Path(tmp)
		env['CYBER_STDLIB'] = str(stage)
		probe = stage / 'format-probe.cyber'
		probe.write_text('type __AliasProbe = u8;\npub fn __probe(value: i32) -> i32 { return value + 1; }\npub fn __identity<T>(value: T) -> T { return value; }\n', encoding='utf-8')
		probe_library = stage / 'format-probe.cylib'
		run('dotnet', compiler, 'pack-source-library', 'std/__format_probe', probe, probe_library, version, env=env)
		run('dotnet', compiler, 'library-verify', probe_library, env=env)
		probe.unlink()
		probe_library.unlink()
		status = {}
		errors = {}
		for name in ordered:
			blocked = [d for d in dependencies[name] if status[d] != 'OK']
			if blocked:
				status[name] = 'BLOCKED'
				errors[name] = ', '.join(blocked)
				continue
			target = stage / (name + '.cylib')
			try:
				run('dotnet', compiler, 'pack-source-library', 'std/' + name, sources[name], target, version, env=env)
				run('dotnet', compiler, 'library-verify', target, env=env)
				status[name] = 'OK'
			except subprocess.CalledProcessError as exc:
				target.unlink(missing_ok=True)
				status[name] = 'FAILED'
				errors[name] = str(exc)
		print('Stdlib summary:', ', '.join(f'{list(status.values()).count(s)} {s.lower()}' for s in ('OK', 'FAILED', 'BLOCKED')))
		for name, error in errors.items():
			print(f'[{status[name]}] std/{name}: {error}', file=sys.stderr)
		if errors:
			raise RuntimeError('No stdlib packages published: failed or blocked modules')
		run(sys.executable, ROOT / 'scripts/audit-cylib.py', *sorted(stage.glob('*.cylib')), env=env)
		run(sys.executable, ROOT / 'scripts/check-stdlib-type-collisions.py', stage, env=env)
		destinations = [ROOT / 'stdlib/compiled', compiler.parent / 'stdlib']
		build_dir = ROOT / 'src/Cyber.Build/bin' / configuration / 'net10.0'
		if build_dir.exists():
			destinations.append(build_dir / 'stdlib')
		for destination in destinations:
			destination.mkdir(parents=True, exist_ok=True)
			for path in stage.glob('*.cylib'):
				temporary = destination / (path.name + '.tmp')
				shutil.copyfile(path, temporary)
				os.replace(temporary, destination / path.name)
			for path in destination.glob('*.cylib'):
				if path.stem not in sources:
					path.unlink()
	print(f'[OK] {len(sources)} CYLIB v1 modules installed')


def main():
	parser = argparse.ArgumentParser(description=__doc__)
	parser.add_argument('--configuration', choices=['Debug', 'Release'], default='Release')
	parser.add_argument('--version')
	parser.add_argument('--skip-compiler-build', action='store_true')
	parser.add_argument('--clean', action='store_true', help='Always rebuilds all modules; retained for CLI compatibility')
	args = parser.parse_args()
	build(args.configuration, args.version, args.skip_compiler_build)


if __name__ == '__main__':
	try:
		main()
	except (OSError, ValueError, RuntimeError, subprocess.CalledProcessError) as exc:
		print(f'error: {exc}', file=sys.stderr)
		sys.exit(1)
