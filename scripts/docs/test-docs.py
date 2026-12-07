#!/usr/bin/env python3
"""Unit tests for the Cyber API extractor and documentation generator."""
import importlib.util
import pathlib
import sys
import tempfile
import unittest

ROOT=pathlib.Path(__file__).resolve().parent
sys.path.insert(0,str(ROOT))
import symbols as generator


class DocumentationGeneratorTests(unittest.TestCase):
	def test_preserves_literal_defaults_and_does_not_include_body(self):
		source=['pub fn Describe(text: string = "{value}//literal") -> string {',
				'    return "private body";', '}']
		self.assertEqual(generator.signature_from_lines(source,0,'fn'),
						 'pub fn Describe(text: string = "{value}//literal") -> string;')

	def test_removes_initializer_not_type(self):
		source=['pub const Message: string = "the // message";']
		self.assertEqual(generator.signature_from_lines(source,0,'const'),
						 'pub const Message: string;')

	def test_excludes_private_and_helper_members(self):
		self.assertFalse(generator.public_api('priv fn Hidden() -> void;', 'Hidden','fn'))
		self.assertFalse(generator.public_api('pub fn __Internal() -> void;', '__Internal','fn'))
		self.assertFalse(generator.public_api('extern fn Kernel() -> void;', 'Kernel','fn'))
		self.assertFalse(generator.public_api('finally;', 'finally','finally'))
		self.assertTrue(generator.public_api('pub fn Public() -> void;', 'Public','fn'))
		self.assertTrue(generator.public_api('fn Required() -> void;', 'Required','fn'))

	def test_struct_keeps_public_api_only(self):
		source='''class Sample {
            priv var backing: i32;
            new() { this.backing = 1; }
            pub fn Get() -> i32 { return this.backing; }
            priv fn Helper() -> void { var local = 3; }
            pub fn __ABIPrivate() -> void { }
        }
        fn __ModuleHelper() -> void { }
        '''
		with tempfile.TemporaryDirectory() as tmp:
			path=pathlib.Path(tmp)/'demo.cyber';path.write_text(source,encoding='utf-8')
			data=generator.read_symbols(path)
		self.assertEqual([t['name'] for t in data['types']], ['Sample'])
		signatures=[member['signature'] for member in data['types'][0]['members']]
		self.assertEqual(signatures,['new();','pub fn Get() -> i32;'])
		self.assertEqual(data['functions'],[])

	def test_reference_has_all_modules_and_no_html(self):
		import generate
		pages = generate.reference(generate.ROOT)
		modules = list((generate.ROOT / 'stdlib/src').glob('*.cyber'))
		self.assertEqual(len([k for k in pages if k.startswith('api/modules/')]), len(modules))
		self.assertTrue(all(k.endswith('.md') for k in pages))

	def test_relative_markdown_links(self):
		import re
		root = ROOT.parents[1]
		for file in list((root / 'docs/api').rglob('*.md')) + list((root / 'docs/reference').rglob('*.md')) + list((root / 'docs/guide').rglob('*.md')):
			body = re.sub(r'```[^\n]*\n.*?```', '', file.read_text(encoding='utf-8'), flags=re.S)
			for target in re.findall(r'\]\(([^)]+)\)', body):
				if target.startswith(('https:', 'http:', 'mailto:', '#')):
					continue
				path, _, anchor = target.partition('#')
				self.assertTrue((file.parent / path).exists(), f'{file}: {target}')
				if anchor.startswith('L') and anchor[1:].isdigit():
					self.assertLessEqual(int(anchor[1:]), len((file.parent / path).read_text(encoding='utf-8-sig').splitlines()))

if __name__=='__main__':
	unittest.main(verbosity=2)
