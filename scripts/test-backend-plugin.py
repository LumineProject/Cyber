#!/usr/bin/env python3
"""Exercise v1 example backend with test Low IR; no .NET needed for this smoke test."""
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / 'examples/backend-plugin/toy_c_backend.py'


def main():
	manifest = json.loads(subprocess.check_output([sys.executable, str(PLUGIN), '--cyber-backend-info'], text=True))
	assert manifest['protocolVersion'] == 1 and manifest['id'] == 'toy-c'
	assert {'Const', 'Return'}.issubset(set(manifest['supportedOpcodes']))
	if not shutil.which('clang'):
		print('SKIP native emission: clang unavailable (backend handshake PASS)')
		return
	with tempfile.TemporaryDirectory() as tmp:
		folder = Path(tmp)
		ir_path = folder / 'unit.lowir.json'
		ir_path.write_text(json.dumps({
			'Name':'Unit', 'Constants':[{'Type':'I32', 'Bits':7}], 'Strings':[], 'HostImports':[],
			'Globals':[], 'EntryFunction':0,
			'Functions':[{'Name':'main','ReturnType':'I32','ParameterTypes':[],
						  'ValueTypes':['I32'], 'Code':[{'Op':'Const','A':0,'B':0,'C':0,'D':0},
													   {'Op':'Return','A':0,'B':0,'C':0,'D':0}]}]
		}))
		output = folder / ('example.exe' if sys.platform == 'win32' else 'example')
		request_path = folder / 'build.json'
		request_path.write_text(json.dumps({'protocolVersion':1, 'backendId':'toy-c',
			'outputType':'executable', 'outputPath':str(output), 'lowIrPath':str(ir_path)}))
		subprocess.run([sys.executable, str(PLUGIN), '--cyber-backend-compile', str(request_path)], check=True)
		assert output.is_file()
		code = subprocess.run([str(output)], check=False).returncode
		assert code == 7, f'expected exit code 7, got {code}'
		print('PASS backend v1 handshake, JSON Low IR, generated native executable (exit 7)')


if __name__ == '__main__':
	main()
