#!/usr/bin/env python3
"""Validate the source distribution layout without requiring .NET/Android SDK."""
from pathlib import Path
import json
import re
import sys
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
checks = 0

def check(cond, msg):
	global checks
	checks += 1
	if not cond:
		raise RuntimeError(msg)

required = [
	'src/Cyber.Compiler/Cyber.Compiler.csproj',
	'src/Cyber.Build/Cyber.Build.csproj',
	'src/Lumine.Runtime/Lumine.Runtime.csproj',
	'stdlib/src/core.cyber',
	'stdlib/src/collections.cyber',
	'platforms/android/native/bridge.cpp',
	'platforms/ios/native/main.mm',
	'platforms/ios/resources/LaunchScreen.storyboard',
	'src/Cyber.Build/Platforms/Android/Android.cs',
	'src/Cyber.Build/Platforms/Android/AndroidSdk.cs',
	'src/Cyber.Build/Platforms/Android/GradleBootstrap.cs',
	'src/Cyber.Build/Platforms/iOS/Ios.cs',
	'src/Cyber.Build/Platforms/Desktop/Desktop.cs',
	'examples/android/ui-demo/Game.cyberproj',
	'examples/android/ui-demo/native/android/bridge.cpp',
	'tests/Cyber.Build.Tests/Cyber.Build.Tests.csproj',
	'tests/Cyber.Compiler.Tests/Cyber.Compiler.Tests.csproj',
]
for item in required:
	check((root / item).is_file(), 'Missing ' + item)
for item in ['samples', 'tools/mobile-support', 'tests/mobile-mocks', 'src/Cyber.Compiler/StandardLibrary']:
	check(not (root/item).exists(), 'Stale directory ' + item)
check(not any(root.glob('PATCH_*.md')), 'obsolete patch documentation still present')
check(not (root/'stdlib/src/game.cyber').exists(), 'game code entered stdlib')
config = json.loads((root/'examples/android/ui-demo/Game.cyberproj').read_text())
mobile = config['mobile']
check(mobile['java']['home'] is None, 'portable demo must not pin local Java installation')
check((root/'examples/android/ui-demo'/mobile['androidBridge']).is_file(), 'missing demo bridge')
for project in root.rglob('*.csproj'):
	tree = ET.parse(project)
	for ref in tree.findall('.//ProjectReference'):
		dest = (project.parent / ref.attrib['Include'].replace('\\','/')).resolve()
		check(dest.is_file(), f'Broken project reference {project}: {dest}')
# The compiler's stdlib packaged assets must come from the new root.
compiler = ET.parse(root/'src/Cyber.Compiler/Cyber.Compiler.csproj')
check(any('../../stdlib/compiled' in x.attrib.get('Include','') for x in compiler.findall('.//Content')), 'stdlib path absent from compiler project')
build = ET.parse(root/'src/Cyber.Build/Cyber.Build.csproj')
for content in build.findall('.//Content'):
	p = root/'src/Cyber.Build'/content.attrib['Include'].replace('\\','/')
	check(p.resolve().is_file(), 'platform asset not present: ' + str(p))
	check(content.findtext('TargetPath','').startswith('mobile-support/'), 'platform asset output layout changed')
for md in list(root.glob('*.md')) + list((root/'docs').glob('*.md')):
	body = md.read_text()
	check('samples/mobile-game' not in body and 'tools/mobile-support' not in body and 'src/Cyber.Compiler/StandardLibrary' not in body, 'stale reference in '+str(md))
	for link in re.findall(r'\]\(([^)]+)\)', body):
		if link.startswith(('http:', 'https:', 'mailto:', '#')):
			continue
		link_file = link.split('#',1)[0]
		if link_file:
			check((md.parent/link_file).exists(), f'Broken markdown link: {md} -> {link}')
print(f'OK: {checks} source-layout and reference checks')
