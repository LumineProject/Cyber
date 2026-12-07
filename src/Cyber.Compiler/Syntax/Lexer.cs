using System.Globalization;
using System.Text;

namespace Cyber.Compiler.Syntax;

public sealed class Lexer {
	private static readonly Dictionary<string, SyntaxKind> Keywords = new(StringComparer.Ordinal) {
		["fn"] = SyntaxKind.FnKeyword,
		["var"] = SyntaxKind.VarKeyword,
		["let"] = SyntaxKind.LetKeyword,
		["const"] = SyntaxKind.ConstKeyword,
		["type"] = SyntaxKind.TypeKeyword,
		["struct"] = SyntaxKind.StructKeyword,
		["union"] = SyntaxKind.UnionKeyword,
		["class"] = SyntaxKind.ClassKeyword,
		["ref"] = SyntaxKind.RefKeyword,
		["interface"] = SyntaxKind.InterfaceKeyword,
		["impl"] = SyntaxKind.ImplKeyword,
		["enum"] = SyntaxKind.EnumKeyword,
		["new"] = SyntaxKind.NewKeyword,
		["delete"] = SyntaxKind.DeleteKeyword,
		["finally"] = SyntaxKind.FinallyKeyword,
		["using"] = SyntaxKind.UsingKeyword,
		["defer"] = SyntaxKind.DeferKeyword,
		["if"] = SyntaxKind.IfKeyword,
		["else"] = SyntaxKind.ElseKeyword,
		["while"] = SyntaxKind.WhileKeyword,
		["do"] = SyntaxKind.DoKeyword,
		["for"] = SyntaxKind.ForKeyword,
		["in"] = SyntaxKind.InKeyword,
		["loop"] = SyntaxKind.LoopKeyword,
		["match"] = SyntaxKind.MatchKeyword,
		["return"] = SyntaxKind.ReturnKeyword,
		["break"] = SyntaxKind.BreakKeyword,
		["continue"] = SyntaxKind.ContinueKeyword,
		["try"] = SyntaxKind.TryKeyword,
		["catch"] = SyntaxKind.CatchKeyword,
		["throw"] = SyntaxKind.ThrowKeyword,
		["throws"] = SyntaxKind.ThrowsKeyword,
		["throwable"] = SyntaxKind.ThrowableKeyword,
		["true"] = SyntaxKind.TrueKeyword,
		["false"] = SyntaxKind.FalseKeyword,
		["null"] = SyntaxKind.NullKeyword,
		["pub"] = SyntaxKind.PubKeyword,
		["priv"] = SyntaxKind.PrivKeyword,
		["prot"] = SyntaxKind.ProtKeyword,
		["intern"] = SyntaxKind.InternKeyword,
		["export"] = SyntaxKind.ExportKeyword,
		["import"] = SyntaxKind.ImportKeyword,
		["from"] = SyntaxKind.FromKeyword,
		["as"] = SyntaxKind.AsKeyword,
		["is"] = SyntaxKind.IsKeyword,
		["virtual"] = SyntaxKind.VirtualKeyword,
		["override"] = SyntaxKind.OverrideKeyword,
		["abstract"] = SyntaxKind.AbstractKeyword,
		["sealed"] = SyntaxKind.SealedKeyword,
		["static"] = SyntaxKind.StaticKeyword,
		["readonly"] = SyntaxKind.ReadonlyKeyword,
		["out"] = SyntaxKind.OutKeyword,
		["move"] = SyntaxKind.MoveKeyword,
		["unsafe"] = SyntaxKind.UnsafeKeyword,
		["checked"] = SyntaxKind.CheckedKeyword,
		["unchecked"] = SyntaxKind.UncheckedKeyword,
		["asm"] = SyntaxKind.AsmKeyword,
		["async"] = SyntaxKind.AsyncKeyword,
		["await"] = SyntaxKind.AwaitKeyword,
		["pure"] = SyntaxKind.PureKeyword,
		["lazy"] = SyntaxKind.LazyKeyword,
		["extern"] = SyntaxKind.ExternKeyword,
		["where"] = SyntaxKind.WhereKeyword,
		["when"] = SyntaxKind.WhenKeyword,
		["pin"] = SyntaxKind.PinKeyword,
		["prop"] = SyntaxKind.PropKeyword,
		["oper"] = SyntaxKind.OperKeyword,
		["delegate"] = SyntaxKind.DelegateKeyword,
		["event"] = SyntaxKind.EventKeyword,
		["yield"] = SyntaxKind.YieldKeyword,
		["typeof"] = SyntaxKind.TypeofKeyword,
		["get"] = SyntaxKind.GetKeyword,
		["set"] = SyntaxKind.SetKeyword,
	};

	private static readonly string[] TypedCharacterPrefixes = ["isize", "usize", "i16", "i32", "i64", "u16", "u32",
		"u64", "i8", "u8"];

	private readonly SourceText _source;
	private readonly string _text;
	private readonly List<Diagnostic> _diagnostics = [];
	private int _position;

	public Lexer(string text) {
		_source = new SourceText(text);
		_text = _source.Text;
	}

	public Lexer(SourceText source) {
		_source = source ?? throw new ArgumentNullException(nameof(source));
		_text = source.Text;
	}
	public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

	private char Current => Peek(0);
	private char Peek(int offset) {
		var index = _position + offset;
		return index >= _text.Length ? '\0' : _text[index];
	}

	public IReadOnlyList<SyntaxToken> Lex() {
		var tokens = new List<SyntaxToken>();
		while (true) {
			SkipTrivia();
			var token = NextToken();
			if (token.Kind != SyntaxKind.BadToken) tokens.Add(token);
			if (token.Kind == SyntaxKind.EndOfFileToken)
				break;
		}
		return tokens;
	}

	private void SkipTrivia() {
		while (true) {
			if (char.IsWhiteSpace(Current)) {
				_position++;
				continue;
			}

			if (Current == '/' && Peek(1) == '/') {
				_position += 2;
				while (Current is not ('\r' or '\n' or '\0')) _position++;
				continue;
			}

			if (Current == '/' && Peek(1) == '*') {
				var start = _position;
				_position += 2;
				var depth = 1;
				while (depth > 0 && Current != '\0') {
					if (Current == '/' && Peek(1) == '*') {
						depth++;
						_position += 2;
					} else if (Current == '*' && Peek(1) == '/') {
						depth--;
						_position += 2;
					} else _position++;
				}
				if (depth != 0)
					_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position),
						"Unterminated block comment."));
				continue;
			}

			break;
		}
	}

	private SyntaxToken NextToken() {
		var start = _position;
		if (Current == '\0')
			return new SyntaxToken(SyntaxKind.EndOfFileToken, new TextSpan(_position, 0), _source);

		// Typed character literals keep low-level byte/word constants readable while
		// still entering semantic analysis as ordinary integer literals. Examples:
		// u8'\n', i8'A', u16'\r', u32'λ'.
		foreach (var prefix in TypedCharacterPrefixes) {
			if (MatchAtCurrent(prefix) && Peek(prefix.Length) == '\'')
				return LexTypedChar(prefix);
		}

		// `c"..."` is a first-class C string literal, not an identifier followed by
		// an ordinary Cyber string. Recognize it before the general identifier path.
		if (Current == 'c' && Peek(1) == '"')
			return LexCString();

		if (IsIdentifierStart(Current))
			return LexIdentifier();

		if (char.IsDigit(Current))
			return LexNumber();

		if (Current == '\'' )
			return LexChar();

		if (Current == '"' ||
			(Current == '@' && Peek(1) == '"') ||
			(Current == '$' && Peek(1) == '"') ||
			(Current == '$' && Peek(1) == '@' && Peek(2) == '"') ||
			(Current == '@' && Peek(1) == '$' && Peek(2) == '"'))
			return LexString();

		SyntaxToken Single(SyntaxKind kind) {
			_position++;
			return new SyntaxToken(kind, new TextSpan(start, 1), _source);
		}

		SyntaxToken Multi(SyntaxKind kind, int length) {
			_position += length;
			return new SyntaxToken(kind, new TextSpan(start, length), _source);
		}

		if (Match("..=")) return Multi(SyntaxKind.DotDotEqualsToken, 3);
		if (Match("<<=")) return Multi(SyntaxKind.LessLessEqualsToken, 3);
		if (Match(">>=")) return Multi(SyntaxKind.GreaterGreaterEqualsToken, 3);
		if (Match("?.")) return Multi(SyntaxKind.QuestionDotToken, 2);
		if (Match("??")) return Multi(SyntaxKind.QuestionQuestionToken, 2);
		if (Match("->")) return Multi(SyntaxKind.ArrowToken, 2);
		if (Match("=>")) return Multi(SyntaxKind.FatArrowToken, 2);
		if (Match("++")) return Multi(SyntaxKind.PlusPlusToken, 2);
		if (Match("--")) return Multi(SyntaxKind.MinusMinusToken, 2);
		if (Match("+=")) return Multi(SyntaxKind.PlusEqualsToken, 2);
		if (Match("-=")) return Multi(SyntaxKind.MinusEqualsToken, 2);
		if (Match("*=")) return Multi(SyntaxKind.StarEqualsToken, 2);
		if (Match("/=")) return Multi(SyntaxKind.SlashEqualsToken, 2);
		if (Match("%=")) return Multi(SyntaxKind.PercentEqualsToken, 2);
		if (Match("&=")) return Multi(SyntaxKind.AmpersandEqualsToken, 2);
		if (Match("|=")) return Multi(SyntaxKind.PipeEqualsToken, 2);
		if (Match("^=")) return Multi(SyntaxKind.CaretEqualsToken, 2);
		if (Match("==")) return Multi(SyntaxKind.EqualsEqualsToken, 2);
		if (Match("!=")) return Multi(SyntaxKind.BangEqualsToken, 2);
		if (Match("<=")) return Multi(SyntaxKind.LessEqualsToken, 2);
		if (Match(">=")) return Multi(SyntaxKind.GreaterEqualsToken, 2);
		if (Match("&&")) return Multi(SyntaxKind.AmpersandAmpersandToken, 2);
		if (Match("||")) return Multi(SyntaxKind.PipePipeToken, 2);
		if (Match("<<")) return Multi(SyntaxKind.LessLessToken, 2);
		if (Match(">>")) return Multi(SyntaxKind.GreaterGreaterToken, 2);
		if (Match("..")) return Multi(SyntaxKind.DotDotToken, 2);

		return Current switch {
			'(' => Single(SyntaxKind.OpenParenToken), ')' => Single(SyntaxKind.CloseParenToken),
			'{' => Single(SyntaxKind.OpenBraceToken), '}' => Single(SyntaxKind.CloseBraceToken),
			'[' => Single(SyntaxKind.OpenBracketToken), ']' => Single(SyntaxKind.CloseBracketToken),
			',' => Single(SyntaxKind.CommaToken), '.' => Single(SyntaxKind.DotToken),
			':' => Single(SyntaxKind.ColonToken), ';' => Single(SyntaxKind.SemicolonToken),
			'?' => Single(SyntaxKind.QuestionToken), '@' => Single(SyntaxKind.AtToken),
			'+' => Single(SyntaxKind.PlusToken), '-' => Single(SyntaxKind.MinusToken),
			'*' => Single(SyntaxKind.StarToken), '/' => Single(SyntaxKind.SlashToken),
			'%' => Single(SyntaxKind.PercentToken), '&' => Single(SyntaxKind.AmpersandToken),
			'|' => Single(SyntaxKind.PipeToken), '^' => Single(SyntaxKind.CaretToken),
			'~' => Single(SyntaxKind.TildeToken), '!' => Single(SyntaxKind.BangToken),
			'=' => Single(SyntaxKind.EqualsToken), '<' => Single(SyntaxKind.LessToken),
			'>' => Single(SyntaxKind.GreaterToken),
			_ => LexBadToken(),
		};
	}

	private SyntaxToken LexIdentifier() {
		var start = _position++;
		while (IsIdentifierPart(Current)) _position++;
		var text = _text[start.._position];
		var kind = Keywords.GetValueOrDefault(text, SyntaxKind.IdentifierToken);
		return new SyntaxToken(kind, TextSpan.FromBounds(start, _position), _source);
	}

	private SyntaxToken LexNumber() {
		var start = _position;
		var numberBase = 10;
		if (Current == '0' && Peek(1) is 'x' or 'X') {
			numberBase = 16;
			_position += 2;
		} else if (Current == '0' && Peek(1) is 'b' or 'B') {
			numberBase = 2;
			_position += 2;
		} else if (Current == '0' && Peek(1) is 'o' or 'O') {
			numberBase = 8;
			_position += 2;
		}

		while (IsDigitForBase(Current, numberBase) || Current == '_') _position++;

		var hasFractionOrExponent = false;
		if (numberBase == 10 && Current == '.' && Peek(1) != '.' && char.IsDigit(Peek(1))) {
			hasFractionOrExponent = true;
			_position++;
			while (char.IsDigit(Current) || Current == '_') _position++;
		}
		if (numberBase == 10 && Current is 'e' or 'E') {
			hasFractionOrExponent = true;
			_position++;
			if (Current is '+' or '-') _position++;
			if (!char.IsDigit(Current))
				_diagnostics.Add(new Diagnostic(new TextSpan(_position, 0), "Expected exponent digits."));
			while (char.IsDigit(Current) || Current == '_') _position++;
		}

		while (char.IsLetterOrDigit(Current)) _position++; // type suffix: u64, i16, f32, ...

		var text = _text.AsSpan(start, _position - start);
		object? value = null;
		var suffixStart = FindSuffixStart(text, hasFractionOrExponent, numberBase);
		var suffix = text[suffixStart..];
		var suffixValid = numberBase == 10
			? SuffixIsOneOf(suffix, DecimalNumberSuffixes)
			: SuffixIsOneOf(suffix, IntegerNumberSuffixes);

		if (!suffixValid) {
			var message = numberBase != 10 && suffix.Length > 0 && char.IsDigit(suffix[0])
				? $"Digit '{suffix[0]}' is not valid in a base-{numberBase} literal."
				: $"Unknown or invalid numeric suffix '{suffix.ToString()}'.";
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start + suffixStart, _position), message));
		}

		var core = text[..suffixStart];
		if (HasInvalidDigitSeparators(core, numberBase))
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, start + suffixStart),
				"Digit separator '_' must appear between digits."));

		// A trailing `f` is the concise f32 suffix (4f, 4.5f, 1e3f).
		var floating = hasFractionOrExponent || suffix.Equals("f", StringComparison.OrdinalIgnoreCase)
			|| suffix.Equals("f32", StringComparison.OrdinalIgnoreCase) || suffix.Equals("f64",
				StringComparison.OrdinalIgnoreCase);
		var parsed = floating
			? numberBase == 10 && TryParseFloating(core, out value)
			: TryParseUnsigned(core, numberBase, out value);
		if (!parsed)
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position),
				$"Invalid numeric literal '{text.ToString()}'."));
		return new SyntaxToken(SyntaxKind.NumberToken, TextSpan.FromBounds(start, _position), _source, value);
	}

	private static int FindSuffixStart(ReadOnlySpan<char> text, bool floating, int numberBase) {
		if (floating) {
			if (text.EndsWith("f32", StringComparison.OrdinalIgnoreCase) || text.EndsWith("f64",
				StringComparison.OrdinalIgnoreCase))
				return text.Length - 3;
			if (text.EndsWith("f", StringComparison.OrdinalIgnoreCase))
				return text.Length - 1;
			return text.Length;
		}

		var min = numberBase == 10 ? 0 : 2;
		for (var i = min; i < text.Length; i++) {
			var c = text[i];
			if (IsDigitForBase(c, numberBase) || c == '_') continue;
			return i;
		}
		return text.Length;
	}

	private static bool HasInvalidDigitSeparators(ReadOnlySpan<char> core, int numberBase) {
		var value = numberBase == 10 ? core : core.Length >= 2 ? core[2..] : ReadOnlySpan<char>.Empty;
		if (value.IsEmpty) return false;
		if (value[0] == '_' || value[^1] == '_') return true;
		for (var i = 0; i < value.Length; i++) {
			if (value[i] != '_') continue;
			if (i + 1 < value.Length && value[i + 1] == '_') return true;
			var previous = i == 0 ? '\0' : value[i - 1];
			var next = i + 1 >= value.Length ? '\0' : value[i + 1];
			if (previous == '.' || next == '.' || previous is 'e' or 'E' || next is 'e' or 'E' ||
				previous is '+' or '-') return true;
		}
		return false;
	}

	private static readonly string[] IntegerNumberSuffixes = ["", "i8", "i16", "i32", "i64", "u8", "u16", "u32", "u64",
		"isize", "usize"];
	private static readonly string[] DecimalNumberSuffixes = [.. IntegerNumberSuffixes, "f", "f32", "f64"];

	private static bool SuffixIsOneOf(ReadOnlySpan<char> suffix, string[] values) {
		for (var i = 0; i < values.Length; i++)
			if (suffix.Equals(values[i], StringComparison.OrdinalIgnoreCase)) return true;
		return false;
	}

	private static bool TryParseUnsigned(ReadOnlySpan<char> core, int numberBase, out object? value) {
		var digits = numberBase == 10 ? core : core.Length >= 2 ? core[2..] : ReadOnlySpan<char>.Empty;
		ulong result = 0;
		var sawDigit = false;
		foreach (var c in digits) {
			if (c == '_') continue;
			var digit = c switch {
				>= '0' and <= '9' => c - '0',
				>= 'a' and <= 'f' => c - 'a' + 10,
				>= 'A' and <= 'F' => c - 'A' + 10,
				_ => -1
			};
			if (digit < 0 || digit >= numberBase || result > (ulong.MaxValue - (uint)digit) / (uint)numberBase) {
				value = null;
				return false;
			}
			sawDigit = true;
			result = result * (uint)numberBase + (uint)digit;
		}
		value = result;
		return sawDigit;
	}

	private static bool TryParseFloating(ReadOnlySpan<char> core, out object? value) {
		// double.TryParse accepts spans, but separators are Cyber syntax rather than .NET numeric syntax.
		// Materialize only when '_' is actually present; the common case stays allocation-free.
		if (core.IndexOf('_') < 0 && double.TryParse(core, NumberStyles.Float, CultureInfo.InvariantCulture,
			out var direct)) {
			value = direct;
			return true;
		}
		var normalized = string.Create(core.Length, core.ToString(), static (buffer, source) => {
			var write = 0;
			foreach (var c in source) if (c != '_') buffer[write++] = c;
			buffer[write..].Fill(' ');
		}).TrimEnd();
		if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) {
			value = parsed;
			return true;
		}
		value = null;
		return false;
	}

	private SyntaxToken LexCString() {
		var start = _position;
		_position++; // c prefix

		// Reuse Cyber's ordinary escaped-string rules, but deliberately do not allow
		// interpolation/verbatim/raw prefixes here. A C literal is a compile-time UTF-8
		// byte sequence with one implicit trailing NUL.
		if (Current != '"')
			return LexBadToken();

		var value = new StringBuilder();
		_position++; // opening quote
		while (Current != '\0') {
			if (Current == '"')
				break;

			if (Current == '\\') {
				var escapeStart = _position++;
				if (Current == '\0') break;
				value.Append(Current switch {
					'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0',
					'\\' => '\\', '"' => '"', '\'' => '\'',
					_ => Current,
				});
				if (Current is not ('n' or 'r' or 't' or '0' or '\\' or '"' or '\''))
					_diagnostics.Add(new Diagnostic(new TextSpan(escapeStart, 2),
						$"Unknown escape sequence \\{Current}."));
				_position++;
				continue;
			}

			value.Append(Current);
			_position++;
		}

		if (Current != '"')
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position), "Unterminated C string literal."));
		else
			_position++;

		return new SyntaxToken(SyntaxKind.CStringToken, TextSpan.FromBounds(start, _position), _source,
			value.ToString());
	}

	private SyntaxToken LexString() {
		var start = _position;
		var interpolated = false;
		var verbatim = false;
		if (Current is '$' or '@') {
			interpolated |= Current == '$';
			verbatim |= Current == '@';
			_position++;
			if (Current is '$' or '@') {
				interpolated |= Current == '$';
				verbatim |= Current == '@';
				_position++;
			}
		}

		if (interpolated)
			return LexInterpolatedString(start, verbatim);

		var raw = Current == '"' && Peek(1) == '"' && Peek(2) == '"';
		var value = new StringBuilder();
		if (raw) {
			_position += 3;
			while (Current != '\0' && !(Current == '"' && Peek(1) == '"' && Peek(2) == '"'))
				value.Append(_text[_position++]);
			if (Current == '\0')
				_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position),
					"Unterminated raw string literal."));
			else _position += 3;
		} else {
			_position++; // opening quote
			while (Current != '\0') {
				if (Current == '"') {
					if (verbatim && Peek(1) == '"') {
						value.Append('"');
						_position += 2;
						continue;
					}
					break;
				}

				if (!verbatim && Current == '\\') {
					var escapeStart = _position++;
					if (Current == '\0') break;
					value.Append(Current switch {
						'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0',
						'\\' => '\\', '"' => '"', '\'' => '\'',
						_ => Current,
					});
					if (Current is not ('n' or 'r' or 't' or '0' or '\\' or '"' or '\''))
						_diagnostics.Add(new Diagnostic(new TextSpan(escapeStart, 2),
							$"Unknown escape sequence \\{Current}."));
					_position++;
					continue;
				}
				value.Append(Current);
				_position++;
			}
			if (Current != '"')
				_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position), "Unterminated string literal."));
			else _position++;
		}

		return new SyntaxToken(SyntaxKind.StringToken, TextSpan.FromBounds(start, _position), _source,
			value.ToString());
	}

	private SyntaxToken LexInterpolatedString(int start, bool verbatim) {
		var raw = Current == '"' && Peek(1) == '"' && Peek(2) == '"';
		var quoteLength = raw ? 3 : 1;
		_position += quoteLength;
		var parts = new List<InterpolatedStringTokenPart>();
		var text = new StringBuilder();
		var textStart = _position;

		void FlushText(int end) {
			if (text.Length != 0) parts.Add(new InterpolatedStringTextTokenPart(text.ToString(),
				TextSpan.FromBounds(textStart, end)));
			text.Clear();
		}

		while (Current != '\0') {
			if (IsStringCloser(_position, raw, verbatim)) {
				FlushText(_position);
				_position += quoteLength;
				return new SyntaxToken(
					SyntaxKind.StringToken,
					TextSpan.FromBounds(start, _position),
					_source,
					new InterpolatedStringTokenValue(parts));
			}

			if (Current == '{') {
				if (Peek(1) == '{') {
					text.Append('{');
					_position += 2;
					continue;
				}

				FlushText(_position);
				_position++;
				var expressionStart = _position;
				if (!TryScanInterpolationExpression(out var expressionEnd)) {
					_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(expressionStart - 1, _position),
						"Unterminated interpolation expression; expected '}'."));
					return new SyntaxToken(
						SyntaxKind.StringToken,
						TextSpan.FromBounds(start, _position),
						_source,
						new InterpolatedStringTokenValue(parts));
				}
				parts.Add(new InterpolatedStringExpressionTokenPart(
					_text[expressionStart..expressionEnd],
					TextSpan.FromBounds(expressionStart, expressionEnd)));
				_position = expressionEnd + 1;
				textStart = _position;
				continue;
			}

			if (Current == '}') {
				if (Peek(1) == '}') {
					text.Append('}');
					_position += 2;
					continue;
				}
				_diagnostics.Add(new Diagnostic(new TextSpan(_position, 1),
					"Unexpected '}' in interpolated string; escape it as '}}'."));
				text.Append('}');
				_position++;
				continue;
			}

			if (!raw && !verbatim && Current == '\\') {
				var escapeStart = _position++;
				if (Current == '\0') break;
				text.Append(Current switch {
					'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0',
					'\\' => '\\', '"' => '"', '\'' => '\'',
					_ => Current,
				});
				if (Current is not ('n' or 'r' or 't' or '0' or '\\' or '"' or '\''))
					_diagnostics.Add(new Diagnostic(new TextSpan(escapeStart, 2),
						$"Unknown escape sequence \\{Current}."));
				_position++;
				continue;
			}

			if (!raw && verbatim && Current == '"' && Peek(1) == '"') {
				text.Append('"');
				_position += 2;
				continue;
			}

			text.Append(Current);
			_position++;
		}

		FlushText(_position);
		_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position),
			"Unterminated interpolated string literal."));
		return new SyntaxToken(
			SyntaxKind.StringToken,
			TextSpan.FromBounds(start, _position),
			_source,
			new InterpolatedStringTokenValue(parts));
	}

	private bool TryScanInterpolationExpression(out int expressionEnd) {
		var depth = 1;
		while (_position < _text.Length) {
			if (Current == '/' && Peek(1) == '/') {
				_position += 2;
				while (Current is not ('\r' or '\n' or '\0')) _position++;
				continue;
			}
			if (Current == '/' && Peek(1) == '*') {
				_position += 2;
				var commentDepth = 1;
				while (_position < _text.Length && commentDepth != 0) {
					if (Current == '/' && Peek(1) == '*') {
						commentDepth++;
						_position += 2;
					} else if (Current == '*' && Peek(1) == '/') {
						commentDepth--;
						_position += 2;
					} else _position++;
				}
				continue;
			}
			if (Current == '\'' ) {
				SkipNestedCharLiteral();
				continue;
			}
			if (LooksLikeStringStart(_position)) {
				SkipNestedStringLiteral();
				continue;
			}
			if (Current == '{') {
				depth++;
				_position++;
				continue;
			}
			if (Current == '}') {
				depth--;
				if (depth == 0) {
					expressionEnd = _position;
					return true;
				}
				_position++;
				continue;
			}
			_position++;
		}
		expressionEnd = _position;
		return false;
	}

	private bool LooksLikeStringStart(int position) {
		if (position >= _text.Length) return false;
		if (_text[position] == '"') return true;
		if (_text[position] is '$' or '@') {
			var next = position + 1;
			if (next < _text.Length && _text[next] is '$' or '@') next++;
			return next < _text.Length && _text[next] == '"';
		}
		return false;
	}

	private void SkipNestedCharLiteral() {
		_position++;
		while (_position < _text.Length) {
			if (Current == '\\') {
				_position += Math.Min(2, _text.Length - _position);
				continue;
			}
			if (Current == '\'') {
				_position++;
				return;
			}
			if (Current is '\r' or '\n') return;
			_position++;
		}
	}

	private void SkipNestedStringLiteral() {
		var interpolated = false;
		var verbatim = false;
		if (Current is '$' or '@') {
			interpolated |= Current == '$';
			verbatim |= Current == '@';
			_position++;
			if (Current is '$' or '@') {
				interpolated |= Current == '$';
				verbatim |= Current == '@';
				_position++;
			}
		}
		var raw = Current == '"' && Peek(1) == '"' && Peek(2) == '"';
		var quoteLength = raw ? 3 : 1;
		_position += quoteLength;
		while (_position < _text.Length) {
			if (IsStringCloser(_position, raw, verbatim)) {
				_position += quoteLength;
				return;
			}
			if (interpolated && Current == '{' && Peek(1) != '{') {
				_position++;
				_ = TryScanInterpolationExpression(out var end);
				_position = Math.Min(_text.Length, end + 1);
				continue;
			}
			if (interpolated && ((Current == '{' && Peek(1) == '{') || (Current == '}' && Peek(1) == '}'))) {
				_position += 2;
				continue;
			}
			if (!raw && !verbatim && Current == '\\') {
				_position += Math.Min(2, _text.Length - _position);
				continue;
			}
			if (!raw && verbatim && Current == '"' && Peek(1) == '"') {
				_position += 2;
				continue;
			}
			_position++;
		}
	}

	private bool IsStringCloser(int position, bool raw, bool verbatim) {
		if (raw)
			return position + 2 < _text.Length && _text[position] == '"' && _text[position + 1] == '"' &&
				_text[position + 2] == '"';
		if (_text[position] != '"') return false;
		return !verbatim || position + 1 >= _text.Length || _text[position + 1] != '"';
	}

	private SyntaxToken LexChar() {
		var start = _position++;
		uint value = 0;
		var hasValue = false;

		if (Current == '\0' || Current is '\r' or '\n') {
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position), "Unterminated char literal."));
		} else if (Current == '\'') {
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, _position + 1), "Empty char literal."));
		} else if (Current == '\\') {
			var escapeStart = _position++;
			if (Current == 'u' && Peek(1) == '{') {
				_position += 2; // u{
				var digitsStart = _position;
				while (Uri.IsHexDigit(Current)) _position++;
				var digits = _text[digitsStart.._position];
				if (Current != '}') {
					_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(escapeStart, _position),
						"Unicode char escape must end with '}'."));
				} else {
					_position++;
					if (digits.Length is < 1 or > 6 || !uint.TryParse(digits, NumberStyles.AllowHexSpecifier,
						CultureInfo.InvariantCulture, out value) || !Rune.IsValid((int)value))
						_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(escapeStart, _position),
							$"Invalid Unicode scalar escape '\\u{{{digits}}}'."));
					else
						hasValue = true;
				}
			} else {
				value = Current switch {
					'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0',
					'\\' => '\\', '\'' => '\'', '"' => '"',
					_ => Current,
				};
				if (Current is not ('n' or 'r' or 't' or '0' or '\\' or '\'' or '"'))
					_diagnostics.Add(new Diagnostic(new TextSpan(escapeStart, Math.Min(2, _text.Length - escapeStart)),
						$"Unknown char escape sequence \\{Current}."));
				if (Current != '\0') {
					_position++;
					hasValue = true;
				}
			}
		} else {
			try {
				var rune = Rune.GetRuneAt(_text, _position);
				value = checked((uint)rune.Value);
				_position += rune.Utf16SequenceLength;
				hasValue = true;
			} catch (ArgumentException) {
				_diagnostics.Add(new Diagnostic(new TextSpan(_position, 1), "Invalid Unicode scalar in char literal."));
				_position++;
			}
		}

		if (Current != '\'') {
			var contentEnd = _position;
			while (Current != '\0' && Current is not ('\r' or '\n' or '\'')) _position++;
			_diagnostics.Add(new Diagnostic(TextSpan.FromBounds(start, Math.Max(contentEnd, _position)),
				"Char literal must contain exactly one Unicode scalar value."));
		}
		if (Current == '\'') _position++;

		return new SyntaxToken(
			SyntaxKind.CharToken,
			TextSpan.FromBounds(start, _position),
			_source,
			hasValue ? value : 0u);
	}

	private bool MatchAtCurrent(string value) {
		if (_position + value.Length > _text.Length) return false;
		return _text.AsSpan(_position, value.Length).SequenceEqual(value.AsSpan());
	}

	private SyntaxToken LexTypedChar(string suffix) {
		var start = _position;
		_position += suffix.Length;
		var character = LexChar();
		var scalar = character.Value is uint u ? (ulong)u : 0UL;
		return new SyntaxToken(
			SyntaxKind.NumberToken,
			TextSpan.FromBounds(start, character.Span.End),
			scalar.ToString(CultureInfo.InvariantCulture) + suffix,
			scalar);
	}

	private SyntaxToken LexBadToken() {
		var start = _position++;
		var text = _text[start.._position];
		_diagnostics.Add(new Diagnostic(new TextSpan(start, 1), $"Unexpected character '{text}'."));
		return new SyntaxToken(SyntaxKind.BadToken, new TextSpan(start, 1), _source);
	}

	private bool Match(string value) {
		if (_position + value.Length > _text.Length) return false;
		return _text.AsSpan(_position, value.Length).SequenceEqual(value.AsSpan());
	}

	private static bool IsIdentifierStart(char c) => c == '_' || char.IsLetter(c);
	private static bool IsIdentifierPart(char c) => c == '_' || char.IsLetterOrDigit(c);
	private static bool IsDigitForBase(char c, int numberBase) => numberBase switch {
		2 => c is '0' or '1',
		8 => c is >= '0' and <= '7',
		10 => char.IsDigit(c),
		16 => Uri.IsHexDigit(c),
		_ => false,
	};
}
