#!/usr/bin/env python3
"""Conservative AT&T/K&R formatting: tabs, same-line braces, separate statements.

Does not rewrite literals, raw-string bodies, preprocessor lines or diagnostic fixtures.
Python is checked against its original AST; YAML requires spaces.
"""
from __future__ import annotations

import argparse
import ast
import io
import re
import sys
import tokenize
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
C_STYLE = {'.cs', '.cyber', '.c', '.cpp', '.h', '.hpp', '.mm'}
OTHER = {'.ps1', '.sh', '.cmd', '.bat', '.csproj', '.props', '.slnx', '.cmake', '.storyboard'}
LITERAL = re.compile(r'"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'')


def indentation(line, width=4):
	prefix = re.match(r'[ \t]*', line).group()
	count = len(prefix.expandtabs(width))
	return '\t' * (count // width) + ' ' * (count % width) + line[len(prefix):]


def python_format(source):
	# Python's significant indentation must stay structurally identical.
	literal_lines = set()
	for token in tokenize.generate_tokens(io.StringIO(source).readline):
		if token.type == tokenize.STRING and token.start[0] != token.end[0]:
			literal_lines.update(range(token.start[0] + 1, token.end[0] + 1))
	result = ''.join(line if i in literal_lines else indentation(line) for i, line in enumerate(source.splitlines(keepends=True), 1))
	if ast.dump(ast.parse(source), include_attributes=False) != ast.dump(ast.parse(result), include_attributes=False):
		raise ValueError('Python AST changed')
	return result


def protected_lines(lines, suffix):
	"""Keep raw/verbatim strings, comments and multiline macro bodies intact."""
	protected = set()
	raw = None
	verbatim = False
	block = False
	continuation = False
	here = None
	for i, line in enumerate(lines):
		stripped = line.strip()
		if raw:
			protected.add(i)
			if raw in line:
				raw = None
			continue
		if here:
			protected.add(i)
			if stripped == here:
				here = None
			continue
		if verbatim:
			protected.add(i)
			if re.search(r'(?<!")"(?!")', line):
				verbatim = False
			continue
		if block:
			protected.add(i)
			if '*/' in line:
				block = False
			continue
		if continuation or stripped.startswith('#') and suffix in C_STYLE:
			protected.add(i)
			continuation = line.rstrip().endswith('\\')
			continue
		if suffix == '.ps1' and re.search(r'@[\'"]\s*$', line):
			protected.add(i)
			here = stripped[-1] + '@'
			continue
		if suffix in C_STYLE:
			if '/*' in line and '*/' not in line.split('/*', 1)[1]:
				protected.add(i)
				block = True
				continue
			match = re.search(r'"{3,}', line)
			if match:
				protected.add(i)
				delimiter = match.group()
				if delimiter not in line[match.end():]:
					raw = delimiter
				continue
			if '@"' in line:
				protected.add(i)
				tail = line.split('@"', 1)[1].replace('""', '')
				if '"' not in tail:
					verbatim = True
				continue
		if suffix == '.sh' and re.search(r'<<-?\s*[\'"]?([A-Za-z_]\w*)', line):
			protected.add(i)
			here = re.search(r'<<-?\s*[\'"]?([A-Za-z_]\w*)', line).group(1)
	return protected


def mask(line):
	# Mask string and character literals before interpreting structural punctuation.
	# Leave complex interpolation with nested literals to the native formatter.
	if any(marker in line for marker in ('//', '/*', '*/', '@"', '"""')):
		return None
	if '$"' in line and line.count('"') != 2:
		return None
	result = LITERAL.sub(lambda m: 'x' + ' ' * (len(m.group()) - 1), line)
	if '"' in result or "'" in result:
		return None
	return result


def split_statements(line):
	stripped = line.strip()
	if not stripped or stripped.startswith('#'):
		return [line]
	visible = mask(line)
	if visible is None or ';' not in visible:
		return [line]
	prefix = re.match(r'[ \t]*', line).group()
	# Preserve auto-properties, expression-bodied members and short initializer data.
	if re.search(r'\{\s*(?:get|set|init)\s*;', visible):
		return [line]
	# Only open braces for clearly recognized control/method blocks; don't touch data initializers.
	inline = re.match(r'^\s*(?:(?:else\s+)?(?:if|for|foreach|while|switch|catch|lock|using)\s*\(|(?:try|else|finally|do)\s*\{|.*\)\s*(?:->\s*[\w<>*,?\[\] ]+)?\s*\{)', visible)
	if inline and '{' in visible and '}' in visible and '=' not in visible[:visible.find('{')].replace('==','').replace('!=','').replace('>=','').replace('<=',''):
		opening = visible.index('{')
		closing = visible.rfind('}')
		if closing > opening and visible[opening + 1:closing].count('{') == visible[opening + 1:closing].count('}') and not visible[closing + 1:].strip():
			body = line[opening + 1:closing].strip()
			if body:
				return [line[:opening].rstrip() + ' {', *split_statements(prefix + '\t' + body), prefix + '}']
	parens = brackets = braces = 0
	cuts = []
	for i, ch in enumerate(visible):
		if ch == '(':
			parens += 1
		elif ch == ')':
			parens -= 1
		elif ch == '[':
			brackets += 1
		elif ch == ']':
			brackets -= 1
		elif ch == '{':
			braces += 1
		elif ch == '}':
			braces -= 1
		elif ch == ';' and parens == brackets == braces == 0:
			rest = visible[i + 1:].strip()
			if rest and not rest.startswith(('}', ')', ']')):
				cuts.append(i + 1)
	if not cuts:
		return [line]
	pieces = []
	start = 0
	for end in cuts + [len(line)]:
		pieces.append(prefix + line[start:end].strip())
		start = end
	return pieces



def wrap_line(line):
	if len(line.expandtabs(4)) <= 120 or line.strip().startswith('#'):
		return [line]
	visible = mask(line)
	if visible is None:
		return [line]
	# Only break at already separated punctuation. Do not split tokens, raw
	# literals, comments, macros, or type/operator names.
	prefix = re.match(r'[ \t]*', line).group()
	start = len(prefix)
	points = [m.end() for m in re.finditer(r',(?=\s)|\|\|(?=\s)|&&(?=\s)', visible)]
	points = [p for p in points if p - start >= 30 and len(line) - p >= 12]
	if not points:
		return [line]
	# Keep continuation lines consistently indented rather than growing one tab
	# on every break.
	result = []
	remaining = line[start:]
	positions = [p - start for p in points]
	last = 0
	indent = prefix
	while len((indent + remaining[last:]).expandtabs(4)) > 120:
		available = 120 - len(indent.expandtabs(4))
		candidates = [p for p in positions if last + 20 <= p <= last + available]
		if not candidates:
			break
		cut = max(candidates)
		result.append(indent + remaining[last:cut].strip())
		last = cut
		indent = prefix + '\t'
	if not result:
		return [line]
	result.append(indent + remaining[last:].strip())
	return result


def c_format(source, suffix):
	lines = source.splitlines()
	protected = protected_lines(lines, suffix)
	result = []
	prior_protected = True
	parens = brackets = 0
	for i, original in enumerate(lines):
		if i in protected:
			result.append(original)
			prior_protected = True
			continue
		line = indentation(original)
		visible = mask(line)
		# Avoid changing a multiline for header or invocation.
		if line.strip() == '{' and result and not prior_protected:
			previous = result[-1]
			prev = mask(previous)
			if prev is not None and previous.strip() and not previous.strip().startswith('#') and re.search(r'(?:[\w>\])]|=>)\s*$', prev):
				result[-1] = previous.rstrip() + ' {'
				prior_protected = False
				continue
		if suffix in C_STYLE and visible is not None and parens == brackets == 0:
			if result and not prior_protected and result[-1].strip() == '}' and re.match(r'^\s*(else|catch|finally)\b', visible):
				line = result.pop().rstrip() + ' ' + line.lstrip()
			for statement in split_statements(line):
				result.extend(wrap_line(statement))
		else:
			result.append(line)
		if visible is not None:
			parens = max(0, parens + visible.count('(') - visible.count(')'))
			brackets = max(0, brackets + visible.count('[') - visible.count(']'))
		prior_protected = visible is None
	output = '\n'.join(result) + ('\n' if source.endswith('\n') else '')
	if re.sub(r'\s+', '', source) != re.sub(r'\s+', '', output):
		raise ValueError('Non-whitespace content changed')
	return output


def format_file(path):
	source = path.read_text(encoding='utf-8-sig')
	if path.suffix == '.py':
		return python_format(source)
	if path.suffix in C_STYLE:
		return c_format(source, path.suffix)
	if path.suffix in {'.json', '.cyberproj'}:
		# Project manifests may contain comments; do not reserialize them.
		return ''.join(indentation(line, width=2) for line in source.splitlines(keepends=True))
	if path.suffix in OTHER or path.name in {'cyber', 'cyberc', 'cpm', 'lumine'}:
		lines = source.splitlines(keepends=True)
		protected = protected_lines(lines, path.suffix)
		width = 2 if path.suffix in {'.csproj', '.props', '.slnx', '.storyboard'} else 4
		return ''.join(line if i in protected else indentation(line, width) for i, line in enumerate(lines))
	return source


def main():
	parser = argparse.ArgumentParser(description=__doc__)
	parser.add_argument('--check', action='store_true')
	args = parser.parse_args()
	changed = []
	for path in sorted(ROOT.rglob('*')):
		relative = path.relative_to(ROOT)
		if not path.is_file() or any(part in {'bin','obj','.git','artifacts','compiled','__pycache__','history','fixtures'} for part in relative.parts):
			continue
		if path.suffix not in C_STYLE | OTHER | {'.py','.json','.cyberproj'} and path.name not in {'cyber','cyberc','cpm','lumine'}:
			continue
		if path.parent.name == 'Fixtures' and path.suffix == '.cyber':
			continue
		before = path.read_text(encoding='utf-8-sig')
		after = format_file(path)
		if before != after:
			changed.append(relative.as_posix())
			if not args.check:
				path.write_text(after, encoding='utf-8', newline='\n')
	print(f'{len(changed)} files {"require formatting" if args.check else "formatted"}')
	if args.check and changed:
		print('\n'.join(changed))
		return 1
	return 0


if __name__ == '__main__':
	sys.exit(main())
