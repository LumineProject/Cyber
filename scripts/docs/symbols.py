"""Source declaration extractor for the GitHub Markdown reference."""
import re

CATEGORY_NAMES={'algorithm':'Алгоритмы','atomic':'Атомарная память','bits':'Битовые операции','collections':'Коллекции','compression':'Сжатие','console':'Консоль','core':'Базовые типы','crypto':'Криптография','cryptorandom':'Криптографический ГСЧ','encoding':'Кодирование','environment':'Среда','filesystem':'Файловая система','generators':'Генераторы исходников','guid':'GUID','hashing':'Хеширование','io':'Потоки и I/O','json':'JSON','math':'Математика','memory':'Управление памятью','network':'Сеть','numerics':'Числовые интерфейсы','path':'Пути','random':'Псевдослучайные числа','serialization':'Сериализация','string':'Строки','system':'Системные типы','text':'Текст и UTF-8','time':'Время','uri':'URI'}
KIND_R=re.compile(r'^\s*(?:(?:pub|priv|prot|intern|readonly|sealed|abstract|static|pure|extern|ref)\s+)*(class|struct|interface|union|enum|delegate)\s+([\w]+)')
FUN_R=re.compile(r'^\s*(?:(?:pub|priv|prot|intern|readonly|sealed|abstract|static|pure|extern|async|virtual|override)\s+)*fn\s+([\w]+)')
MEMBER_R=re.compile(r'^\s*(?:(?:pub|priv|prot|intern|readonly|sealed|abstract|static|pure|extern|async|virtual|override)\s+)*(fn|prop|event|oper|new|finally|var|let|const)\b')
TOP_ALIAS_R=re.compile(r'^\s*(?:(?:pub|priv|prot|intern)\s+)*type\s+([\w]+)')


def clean_line(s):
	# Strip comments and string values before calculating braces.
	s=re.sub(r'"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'', '""', s)
	return s.split('//',1)[0]


def declaration_line(raw):
	"""Remove line comments but retain literal strings in public signatures."""
	quote = None
	escape = False
	for i, c in enumerate(raw):
		if quote:
			if escape:
				escape = False
			elif c == "\\":
				escape = True
			elif c == quote:
				quote = None
			continue
		if c in ('"', "'"):
			quote = c
		elif c == '/' and i + 1 < len(raw) and raw[i + 1] == '/':
			return raw[:i]
	return raw


def signature_from_lines(lines, index, kind):
	"""Extract only the declaration header; preserve defaults and quoted values.

    Expressions and bodies are not part of the API reference. Braces, arrows
    or comment markers inside quotes must not terminate a signature.
    """
	chunks=[]
	parens=brackets=0
	quote=None
	escape=False
	for i in range(index,min(len(lines),index+20)):
		line=declaration_line(lines[i]).strip()
		if not line:continue
		if not chunks and line.startswith('[') and line.endswith(']'):continue
		j=0
		while j<len(line):
			c=line[j]
			if quote:
				if escape:escape=False
				elif c=='\\':escape=True
				elif c==quote:quote=None
				j+=1;continue
			if c in ('"', "'"):
				quote=c;j+=1;continue
			if c=='(':parens+=1
			elif c==')':parens=max(0,parens-1)
			elif c=='[':brackets+=1
			elif c==']':brackets=max(0,brackets-1)
			if parens==0 and brackets==0:
				terminator = c=='{' or c==';' or line[j:j+2]=='=>'
				initializer = kind in ('var','let','const') and c=='=' and (j==0 or line[j-1] not in '<>!=') and (j+1>=len(line) or line[j+1]!='=')
				if terminator or initializer:
					fragment=line[:j].strip()
					if fragment:chunks.append(fragment)
					text=' '.join(chunks).strip().rstrip(';')
					return text+('' if kind in ('class','struct','interface','union','enum','delegate') else ';')
			j+=1
		chunks.append(line)
		if len(' '.join(chunks))>1200:break
	text=' '.join(chunks).strip()[:1200].rstrip(';')
	return text+('' if kind in ('class','struct','interface','union','enum','delegate') else ';')


def public_api(signature, name, kind):
	"""Keep user-facing declarations; omit private implementation details.

    No visibility modifier is not assumed private because Cyber's interfaces
    and several library methods intentionally omit `pub`.
    """
	if name.startswith('__') or name.startswith('_'):
		return False
	if re.match(r'^\s*(?:priv|prot|intern)\b', signature):
		return False
	if re.match(r'^\s*extern\b', signature) and 'pub' not in signature.split('fn',1)[0].split():
		return False
	if kind == 'finally':
		return False
	return True


def safe_description(comments, limit):
	# Historical module-header version annotations are not Cyber language
	# version metadata. Keep descriptive comments, not unrelated build labels.
	lines=[c for c in comments if not re.search(r'\bv?0\.\d+\b|\bP[01]\b|\bfix\s*\d+\b|\bpatch\b',c,re.I)]
	return ' '.join(lines)[:limit]


def enum_cases(value, lineno):
	# Only the public variant headers are recorded, never their implementations.
	cases=[]
	for match in re.finditer(r'(?:^|,)\s*([A-Za-z_]\w*(?:\([^)]*\))?)\s*(?=,|$)',value.strip()):
		case=match.group(1)
		cases.append({'kind':'case','name':case.split('(')[0],
					  'signature':case+';', 'line':lineno,'description':''})
	return cases


def read_symbols(file):
	lines=file.read_text(encoding='utf-8-sig').splitlines()
	types=[];functions=[];aliases=[];scope=None;depth=0;last_comments=[]
	for i,raw in enumerate(lines,1):
		line=raw.strip();code=clean_line(raw)
		if scope and scope.get('entered') and i>scope['line'] and depth<scope['body_depth']:
			scope=None
		if line.startswith('//'):
			last_comments.append(line[2:].strip());last_comments=last_comments[-5:]
			continue
		if not line or line.startswith('[') and code.count('{')==0:
			depth+=code.count('{')-code.count('}')
			continue
		m=KIND_R.match(raw)
		if m and (scope is None or depth <= scope.get('depth',-1)):
			kind,name=m.groups()
			item={'kind':kind,'name':name,'signature':signature_from_lines(lines,i-1,kind),
				'line':i,'members':[],'description':safe_description(last_comments[-3:],450),
				'depth':depth,'body_depth':depth+1,'entered':False}
			if public_api(item['signature'], item['name'], kind):
				types.append(item)
			scope=item
			if kind=='enum' and '{' in code and '}' in code:
				item['members'].extend(enum_cases(code.split('{',1)[1].rsplit('}',1)[0],i))
		else:
			fm=FUN_R.match(raw)
			am=TOP_ALIAS_R.match(raw)
			mm=MEMBER_R.match(raw)
			at_type_level=bool(scope and scope.get('entered') and depth==scope['body_depth'])
			if fm and scope is None:
				sig=signature_from_lines(lines,i-1,'fn')
				if public_api(sig,fm.group(1),'fn'):
					functions.append({'kind':'fn','name':fm.group(1),
						'signature':sig,
						'line':i,'description':safe_description(last_comments[-3:],350)})
			elif am and scope is None:
				sig=signature_from_lines(lines,i-1,'type')
				if public_api(sig,am.group(1),'type'):
					aliases.append({'name':am.group(1),
						'signature':sig, 'line':i})
			elif scope and scope['kind']=='enum' and at_type_level and re.match(r'^\s*[A-Za-z_]\w*(?:\([^)]*\))?\s*,?\s*$',line):
				scope['members'].extend(enum_cases(line.rstrip(',').strip(),i))
			elif mm and at_type_level:
				kind=mm.group(1)
				name=fm.group(1) if fm else None
				if not name:
					found=re.search(r'\b(?:prop|event|oper|var|let|const)\s+([^\s:=({;]+|\[\])',raw)
					name=found.group(1) if found else kind
				sig=signature_from_lines(lines,i-1,kind)
				if public_api(sig,name,kind):
					scope['members'].append({'kind':kind,'name':name,
						'signature':sig,
						'line':i,'description':safe_description(last_comments[-2:],250)})
		before=depth
		depth+=code.count('{')-code.count('}')
		if scope and not scope['entered'] and depth>scope['depth']:
			scope['entered']=True
			scope['body_depth']=scope['depth']+1
		# A class with an empty inline body must not leak into subsequent scope.
		if scope and scope['entered'] and depth<scope['body_depth']:
			scope=None
		last_comments=[]
	return {'module':file.stem,'file':file.name,'lines':len(lines),'types':types,
		'functions':functions,'aliases':aliases}


def enum_names(path,which):
	src=path.read_text(encoding='utf8')
	m=re.search(r'public enum '+re.escape(which)+r'\s*(?::\s*\w+)?\s*\{',src)
	if not m:return []
	sub=src[m.end():];body=sub[:sub.find('}')]
	body=re.sub(r'//[^\n]*','',body)
	return [v.strip().split('=')[0].strip() for v in body.split(',') if re.match(r'^\s*[A-Za-z]\w*',v)]


