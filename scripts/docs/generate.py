#!/usr/bin/env python3
"""Generate GitHub-readable Markdown API and compiler indexes; no site or dependencies."""
from __future__ import annotations

import argparse
import difflib
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

from symbols import CATEGORY_NAMES, enum_names, read_symbols

ROOT = Path(__file__).resolve().parents[2]


def reference(root):
	version = ET.parse(root / 'Directory.Build.props').findtext('./PropertyGroup/CyberVersion')
	pages = {}
	modules = [read_symbols(p) for p in sorted((root / 'stdlib/src').glob('*.cyber'))]
	all_types = []
	index = ['# Standard library / Стандартная библиотека', '', '[Документация](../README.md) · [Индекс типов](types.md)', '',
			 f'Cyber SDK {version}. Справочник извлечён из исходников; доступность зависит от профиля и backend. Сигнатуры не доказывают полноту реализации.', '',
			 '| Модуль | Назначение | Типы | Функции |', '| --- | --- | ---: | ---: |']
	for module in modules:
		name = module['module']
		path = f'../../../stdlib/src/{module["file"]}'
		index.append(f'| [`std/{name}`](modules/{name}.md) | {CATEGORY_NAMES.get(name, name)} | {len(module["types"])} | {len(module["functions"])} |')
		body = [f'# std/{name}', '', '[Документация](../../README.md) · [Модули](../README.md) · [Индекс типов](../types.md)', '',
				f'{CATEGORY_NAMES.get(name, name)} · SDK {version} · [Исходный файл]({path})', '', '```cyber', f'import "std/{name}";', '```', '']
		if module['types']:
			body.extend(['## Типы', ''])
			for item in module['types']:
				ident = item['name']
				file = f'{name}--{ident}.md'
				body.append(f'- [`{ident}`](../types/{file}) — {item["kind"]}')
				all_types.append((ident, name, file))
				content = [f'# {ident}', '', f'[Документация](../../README.md) · [Модули](../README.md) · [std/{name}](../modules/{name}.md)', '',
						   f'{item["kind"]} · SDK {version} · [Объявление]({path}#L{item["line"]})', '', '```cyber', item['signature'], '```', '']
				if item['description']:
					content.extend([item['description'], ''])
				if item['members']:
					content.extend(['## Члены типа', ''])
					for member in item['members']:
						content.extend(declaration(member, path))
				pages[f'api/types/{file}'] = '\n'.join(content).rstrip() + '\n'
			body.append('')
		for key, title in [('aliases', 'Псевдонимы типов'), ('functions', 'Функции')]:
			if module[key]:
				body.extend([f'## {title}', ''])
				for item in module[key]:
					body.extend(declaration(item, path))
		pages[f'api/modules/{name}.md'] = '\n'.join(body).rstrip() + '\n'
	pages['api/README.md'] = '\n'.join(index) + '\n'
	pages['api/types.md'] = '# Индекс типов std\n\n[Документация](../README.md) · [Модули](README.md)\n\n' + '\n'.join(f'- [`{ident}`](types/{file}) — `std/{module}`' for ident,module,file in sorted(all_types, key=lambda x:(x[0].lower(),x[1]))) + '\n'
	syntax = root / 'src/Cyber.Compiler/Syntax'
	ast = (syntax / 'Ast.cs').read_text(encoding='utf-8-sig')
	nodes = list(dict.fromkeys(re.findall(r'public\s+(?:(?:sealed|abstract|readonly|partial)\s+)*record\s+(?:struct\s+)?(\w+)', ast)))
	refs = [('lexicon','Токены и ключевые слова','src/Cyber.Compiler/Syntax/SyntaxKind.cs',enum_names(syntax/'SyntaxKind.cs','SyntaxKind')), ('ast','Узлы AST','src/Cyber.Compiler/Syntax/Ast.cs',nodes), ('low-ir','Low IR','src/Cyber.Compiler/Lowering/CyberLowIr.cs',enum_names(root/'src/Cyber.Compiler/Lowering/CyberLowIr.cs','CyberLowOp'))]
	pages['reference/README.md'] = '# Внутреннее устройство компилятора\n\n[Документация](../README.md)\n\n'+'\n'.join(f'- [{title}]({name}.md)' for name,title,_,_ in refs)+'\n'
	for name,title,source,items in refs:
		pages[f'reference/{name}.md'] = f'# {title}\n\n[Документация](../README.md) · [Compiler reference](README.md) · [Исходник](../../{source})\n\nВнутренние объявления компилятора. Наличие узла или токена не гарантирует поддержку во всех backend.\n\n'+'\n'.join(f'- `{item}`' for item in items)+'\n'
	return pages


def declaration(item, source):
	text = [f'### `{item["name"]}`', '', '```cyber', item['signature'], '```', '']
	if item.get('description'):
		text.extend([item['description'], ''])
	text.extend([f'[Исходник]({source}#L{item["line"]})', ''])
	return text


def main():
	parser = argparse.ArgumentParser(description=__doc__)
	parser.add_argument('--check', action='store_true', help='Fail if checked-in Markdown is stale')
	args = parser.parse_args()
	pages = reference(ROOT)
	stale = []
	for name, body in pages.items():
		path = ROOT / 'docs' / name
		if args.check:
			if not path.is_file() or path.read_text(encoding='utf-8') != body:
				stale.append(name)
		else:
			path.parent.mkdir(parents=True, exist_ok=True)
			path.write_text(body, encoding='utf-8', newline='\n')
	for directory in ('api', 'reference'):
		for path in (ROOT / 'docs' / directory).rglob('*.md'):
			name = path.relative_to(ROOT / 'docs').as_posix()
			if name not in pages:
				if args.check:
					stale.append(name)
				else:
					path.unlink()
	if stale:
		print('Stale Markdown: ' + ', '.join(stale), file=sys.stderr)
		return 1
	print(f'[OK] {len(pages)} Markdown reference pages')
	return 0


if __name__ == '__main__':
	sys.exit(main())
