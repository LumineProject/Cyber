using System.Globalization;
namespace Cyber.Compiler.Syntax;

public sealed class Parser {
	private readonly IReadOnlyList<SyntaxToken> _tokens;
	private readonly int _sourceLength;
	private readonly List<Diagnostic> _diagnostics = [];
	private int _position;
	private int _pendingGenericClosers;

	public Parser(string text) {
		_sourceLength = text.Length;
		var lexer = new Lexer(text);
		_tokens = lexer.Lex();
		_diagnostics.AddRange(lexer.Diagnostics);
	}

	public IReadOnlyList<SyntaxToken> Tokens => _tokens;
	public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

	// Parses a standalone expression fragment. Interpolated-string syntax uses this on
	// lexer-provided expression spans and remaps diagnostics to the original source.
	public ExpressionSyntax ParseExpressionFragment() {
		var expression = ParseExpression();
		if (Current.Kind != SyntaxKind.EndOfFileToken)
			_diagnostics.Add(new Diagnostic(Current.Span,
				$"Unexpected token {Current.Kind} after interpolation expression."));
		return expression;
	}

	// Used by configurable language bindings (for example KernelArray<T>) to turn
	// compiler-generated type text back into ordinary syntax without knowing the type.
	public TypeSyntax ParseTypeFragment() {
		var type = ParseType();
		if (Current.Kind != SyntaxKind.EndOfFileToken)
			_diagnostics.Add(new Diagnostic(Current.Span, $"Unexpected token {Current.Kind} after type expression."));
		return type;
	}
	// Recovery can insert zero-length missing tokens after the previous real token.
	// Such nodes can end before their parent's start. Keep diagnostic spans inside
	// the original source instead of throwing from TextSpan.FromBounds.
	private TextSpan RecoverySpan(int start, int end) {
		var safeStart = Math.Clamp(start, 0, _sourceLength);
		var safeEnd = Math.Clamp(end, safeStart, _sourceLength);
		return TextSpan.FromBounds(safeStart, safeEnd);
	}

	private SyntaxToken Current => Peek(0);
	private SyntaxToken Peek(int offset) {
		var index = _position + offset;
		return index >= _tokens.Count ? _tokens[^1] : _tokens[index];
	}

	private SyntaxToken NextToken() {
		var current = Current;
		if (_position < _tokens.Count - 1) _position++;
		return current;
	}

	private SyntaxToken Match(SyntaxKind kind) {
		if (Current.Kind == kind) return NextToken();
		_diagnostics.Add(new Diagnostic(Current.Span, $"Expected {kind}, found {Current.Kind}."));
		return new SyntaxToken(kind, new TextSpan(Current.Position, 0), string.Empty, IsMissing: true);
	}

	// Cyber is used for direct C/C++/system API bindings, where external field and
	// parameter names are not under our control and may collide with Cyber keywords
	// (`type`, `set`, `event`, ...). In grammar positions that unambiguously require a
	// name, keywords are therefore contextual identifiers. `@name` is the universal
	// escape hatch and also works in expression positions where a raw keyword would
	// otherwise have syntactic meaning. The semantic name never contains the '@'.
	private static bool IsNameToken(SyntaxKind kind) =>
		kind == SyntaxKind.IdentifierToken || SyntaxFacts.IsKeyword(kind);

	private bool IsNameStart(int offset = 0) {
		var kind = Peek(offset).Kind;
		return kind == SyntaxKind.AtToken
			? IsNameToken(Peek(offset + 1).Kind)
			: IsNameToken(kind);
	}

	private bool IsNameFollowedBy(SyntaxKind following, int offset = 0) {
		if (Peek(offset).Kind == SyntaxKind.AtToken)
			return IsNameToken(Peek(offset + 1).Kind) && Peek(offset + 2).Kind == following;
		return IsNameToken(Peek(offset).Kind) && Peek(offset + 1).Kind == following;
	}

	private SyntaxToken MatchName() {
		if (Current.Kind == SyntaxKind.AtToken) {
			var at = NextToken();
			if (!IsNameToken(Current.Kind)) {
				_diagnostics.Add(new Diagnostic(Current.Span, $"Expected identifier after '@', found {Current.Kind}."));
				return new SyntaxToken(SyntaxKind.IdentifierToken, new TextSpan(at.Position, 1), string.Empty,
					IsMissing: true);
			}

			var escaped = NextToken();
			return new SyntaxToken(
				SyntaxKind.IdentifierToken,
				RecoverySpan(at.Position, escaped.Span.End),
				escaped.Text,
				escaped.Value);
		}

		if (IsNameToken(Current.Kind)) {
			var token = NextToken();
			return token.Kind == SyntaxKind.IdentifierToken
				? token
				: new SyntaxToken(SyntaxKind.IdentifierToken, token.Span, token.Text, token.Value);
		}

		_diagnostics.Add(new Diagnostic(Current.Span, $"Expected identifier, found {Current.Kind}."));
		return new SyntaxToken(SyntaxKind.IdentifierToken, new TextSpan(Current.Position, 0), string.Empty,
			IsMissing: true);
	}

	public CompilationUnitSyntax ParseCompilationUnit() {
		var members = new List<MemberSyntax>();
		var start = Current.Position;
		while (Current.Kind != SyntaxKind.EndOfFileToken) {
			var old = _position;
			members.Add(ParseMember(topLevel: true));
			if (_position == old) {
				_diagnostics.Add(new Diagnostic(Current.Span, $"Parser made no progress at {Current.Kind}."));
				NextToken();
			}
		}
		var eof = Match(SyntaxKind.EndOfFileToken);
		return new CompilationUnitSyntax(members, eof, _diagnostics.ToArray(), RecoverySpan(start, eof.Span.End));
	}

	private MemberSyntax ParseMember(bool topLevel) {
		var start = Current.Position;
		var attributes = ParseAttributes();
		var modifiers = ParseModifiers();

		if (Current.Kind == SyntaxKind.WhenKeyword && attributes.Count == 0 && modifiers.Count == 0)
			return ParseConditionalMember(start, topLevel);

		if (Current.Kind == SyntaxKind.ImportKeyword && topLevel)
			return ParseImport(start);

		if (Current.Kind == SyntaxKind.TypeKeyword && topLevel)
			return ParseTypeAlias(start, attributes, modifiers);

		if (Current.Kind == SyntaxKind.FnKeyword)
			return ParseFunction(start, attributes, modifiers);

		if (Current.Kind == SyntaxKind.ImplKeyword)
			return ParseImpl(start, attributes, modifiers);

		if (Current.Kind == SyntaxKind.DelegateKeyword)
			return ParseDelegate(start, attributes, modifiers);

		if (!topLevel && Current.Kind == SyntaxKind.PropKeyword)
			return ParseProperty(start, attributes, modifiers);

		if (!topLevel && Current.Kind == SyntaxKind.OperKeyword)
			return ParseOperator(start, attributes, modifiers);

		if (!topLevel && Current.Kind == SyntaxKind.EventKeyword)
			return ParseEvent(start, attributes, modifiers);

		if (Current.Kind is SyntaxKind.StructKeyword or SyntaxKind.UnionKeyword or SyntaxKind.ClassKeyword or SyntaxKind.InterfaceKeyword or SyntaxKind.EnumKeyword ||
			(Current.Kind == SyntaxKind.RefKeyword && (Peek(1).Kind is SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword
				|| (Peek(1).Kind == SyntaxKind.ReadonlyKeyword && Peek(2).Kind == SyntaxKind.StructKeyword))))
			return ParseTypeDeclaration(start, attributes, modifiers);

		if (Current.Kind is SyntaxKind.VarKeyword or SyntaxKind.LetKeyword or SyntaxKind.ConstKeyword)
			return ParseField(start, attributes, modifiers);

		if (!topLevel && Current.Kind == SyntaxKind.NewKeyword)
			return ParseConstructor(start, modifiers);

		if (!topLevel && Current.Kind == SyntaxKind.FinallyKeyword) {
			NextToken();
			var body = ParseBlock();
			return new FinallyDeclarationSyntax(body, RecoverySpan(start, body.Span.End));
		}

		if (topLevel && attributes.Count == 0 && modifiers.Count == 0) {
			var statement = ParseStatement();
			return new GlobalStatementSyntax(statement, statement.Span);
		}

		var bad = NextToken();
		var message = $"Unexpected token {bad.Kind} in declaration.";
		_diagnostics.Add(new Diagnostic(bad.Span, message));
		return new ErrorMemberSyntax(message, RecoverySpan(start, bad.Span.End));
	}

	private List<AttributeSyntax> ParseAttributes() {
		var result = new List<AttributeSyntax>();
		while (Current.Kind == SyntaxKind.OpenBracketToken) {
			var start = NextToken().Position;
			var name = ParseQualifiedName();
			var args = new List<ExpressionSyntax>();
			if (Current.Kind == SyntaxKind.OpenParenToken)
				args.AddRange(ParseArgumentList());
			var close = Match(SyntaxKind.CloseBracketToken);
			result.Add(new AttributeSyntax(name, args, RecoverySpan(start, close.Span.End)));
		}
		return result;
	}

	private List<ModifierSyntax> ParseModifiers() {
		var result = new List<ModifierSyntax>();
		while (IsModifier(Current.Kind)) {
			var token = NextToken();
			result.Add(new ModifierSyntax(token.Kind, token.Text, token.Span));
		}
		return result;
	}

	private static bool IsModifier(SyntaxKind kind) => kind is
		SyntaxKind.PubKeyword or SyntaxKind.PrivKeyword or SyntaxKind.ProtKeyword or SyntaxKind.InternKeyword or
		SyntaxKind.ExportKeyword or SyntaxKind.VirtualKeyword or SyntaxKind.OverrideKeyword or SyntaxKind.AbstractKeyword or
		SyntaxKind.SealedKeyword or SyntaxKind.StaticKeyword or SyntaxKind.UnsafeKeyword or SyntaxKind.AsyncKeyword or
		SyntaxKind.PureKeyword or SyntaxKind.ExternKeyword or SyntaxKind.ReadonlyKeyword;

	private ImportSyntax ParseImport(int start) {
		Match(SyntaxKind.ImportKeyword);
		var names = new List<string>();
		string? path = null;
		string? alias = null;

		if (Current.Kind == SyntaxKind.StringToken) {
			path = Convert.ToString(NextToken().Value, CultureInfo.InvariantCulture);
			if (Current.Kind == SyntaxKind.AsKeyword) {
				NextToken();
				alias = MatchName().Text;
			}
		} else if (Current.Kind == SyntaxKind.OpenBraceToken) {
			NextToken();
			while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
				names.Add(MatchName().Text);
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
			}
			Match(SyntaxKind.CloseBraceToken);
			Match(SyntaxKind.FromKeyword);
			var pathToken = Match(SyntaxKind.StringToken);
			path = Convert.ToString(pathToken.Value, CultureInfo.InvariantCulture);
		} else {
			_diagnostics.Add(new Diagnostic(Current.Span, "Expected import path or { name list }."));
		}

		ExpressionSyntax? condition = null;
		if (Current.Kind == SyntaxKind.WhenKeyword) {
			NextToken();
			condition = ParseExpression();
		}

		var semi = Match(SyntaxKind.SemicolonToken);
		return new ImportSyntax(path, names, alias, condition, RecoverySpan(start, semi.Span.End));
	}

	private TypeAliasDeclarationSyntax ParseTypeAlias(int start, List<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.TypeKeyword);
		if (attributes.Count != 0)
			_diagnostics.Add(new Diagnostic(attributes[0].Span, "Type aliases do not accept attributes."));
		var name = MatchName().Text;
		Match(SyntaxKind.EqualsToken);
		var target = ParseType();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new TypeAliasDeclarationSyntax(modifiers, name, target, RecoverySpan(start, semi.Span.End));
	}

	private ConditionalMemberSyntax ParseConditionalMember(int start, bool topLevel) {
		Match(SyntaxKind.WhenKeyword);
		Match(SyntaxKind.OpenParenToken);
		var condition = ParseExpression();
		Match(SyntaxKind.CloseParenToken);

		var whenTrue = ParseMemberBlock(topLevel);
		var whenFalse = new List<MemberSyntax>();
		var end = whenTrue.End;

		if (Current.Kind == SyntaxKind.ElseKeyword) {
			NextToken();
			if (Current.Kind == SyntaxKind.WhenKeyword) {
				var nestedStart = Current.Position;
				whenFalse.Add(ParseConditionalMember(nestedStart, topLevel));
				end = whenFalse[^1].Span.End;
			} else {
				var falseBlock = ParseMemberBlock(topLevel);
				whenFalse.AddRange(falseBlock.Members);
				end = falseBlock.End;
			}
		}

		return new ConditionalMemberSyntax(condition, whenTrue.Members, whenFalse, RecoverySpan(start, end));
	}

	private (IReadOnlyList<MemberSyntax> Members, int End) ParseMemberBlock(bool topLevel) {
		Match(SyntaxKind.OpenBraceToken);
		var members = new List<MemberSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			var old = _position;
			members.Add(ParseMember(topLevel));
			if (_position == old) {
				_diagnostics.Add(new Diagnostic(Current.Span,
					$"Parser made no progress in compile-time member block at {Current.Kind}."));
				NextToken();
			}
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		return (members, close.Span.End);
	}

	private FunctionDeclarationSyntax ParseFunction(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.FnKeyword);
		var name = MatchName().Text;
		var typeParameters = ParseTypeParameterNames();
		Match(SyntaxKind.OpenParenToken);
		var parameters = new List<ParameterSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
			parameters.Add(ParseParameter());
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseParenToken);
		// Ordinary function declarations default to void when the return annotation is omitted:
		//     fn log(message: string) { ... }
		// remains exactly equivalent to:
		//     fn log(message: string) -> void { ... }
		// Function/function-pointer *types* keep an explicit -> T because the return type is part
		// of the type grammar rather than a declaration convenience.
		TypeSyntax returnType;
		if (Current.Kind == SyntaxKind.ArrowToken) {
			NextToken();
			returnType = ParseType();
		} else {
			returnType = new NamedTypeSyntax("void", [], new TextSpan(Current.Position, 0));
		}
		TypeSyntax? throwsType = null;
		var isThrowable = false;
		if (Current.Kind == SyntaxKind.ThrowsKeyword) {
			NextToken();
			throwsType = ParseType();
		} else if (Current.Kind == SyntaxKind.ThrowableKeyword) {
			NextToken();
			isThrowable = true;
		}

		var constraints = ParseGenericConstraints();

		BlockStatementSyntax? body = null;
		ExpressionSyntax? expressionBody = null;
		int end;
		if (Current.Kind == SyntaxKind.FatArrowToken) {
			NextToken();
			expressionBody = ParseExpression();
			end = Match(SyntaxKind.SemicolonToken).Span.End;
		} else if (Current.Kind == SyntaxKind.SemicolonToken) {
			end = NextToken().Span.End;
		} else {
			body = ParseBlock();
			end = body.Span.End;
		}

		return new FunctionDeclarationSyntax(attributes, modifiers, name, typeParameters, parameters, constraints,
			returnType, throwsType, isThrowable, body, expressionBody, RecoverySpan(start, end));
	}

	private ParameterSyntax ParseParameter() {
		var start = Current.Position;
		SyntaxKind? passing = null;
		if (Current.Kind is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.MoveKeyword)
			passing = NextToken().Kind;
		var name = MatchName().Text;
		Match(SyntaxKind.ColonToken);
		var type = ParseType();
		return new ParameterSyntax(name, type, passing, RecoverySpan(start, type.Span.End));
	}

	private TypeDeclarationSyntax ParseTypeDeclaration(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		TypeDeclarationKind kind;
		if (Current.Kind == SyntaxKind.RefKeyword) {
			NextToken();
			if (Current.Kind == SyntaxKind.ClassKeyword) {
				NextToken();
				kind = TypeDeclarationKind.RefClass;
			} else {
				// `ref readonly struct` is represented as RefStruct + readonly modifier so the
				// existing ABI/type-kind machinery remains compatible with serialized CYLIBs.
				// Semantic phases can inspect the modifier to enforce read-only instance state.
				if (Current.Kind == SyntaxKind.ReadonlyKeyword) {
					var token = NextToken();
					if (!modifiers.Any(m => m.Kind == SyntaxKind.ReadonlyKeyword))
						modifiers = modifiers.Concat([new ModifierSyntax(token.Kind, token.Text,
							token.Span)]).ToArray();
				}
				Match(SyntaxKind.StructKeyword);
				kind = TypeDeclarationKind.RefStruct;
			}
		} else kind = NextToken().Kind switch {
			SyntaxKind.StructKeyword => TypeDeclarationKind.Struct,
			SyntaxKind.UnionKeyword => TypeDeclarationKind.Union,
			SyntaxKind.ClassKeyword => TypeDeclarationKind.Class,
			SyntaxKind.InterfaceKeyword => TypeDeclarationKind.Interface,
			SyntaxKind.EnumKeyword => TypeDeclarationKind.Enum,
			_ => throw new InvalidOperationException(),
		};

		var name = MatchName().Text;
		var typeParameters = ParseTypeParameterNames();
		var bases = new List<TypeSyntax>();
		if (Current.Kind == SyntaxKind.ColonToken) {
			NextToken();
			do {
				bases.Add(ParseType());
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
			} while (true);
		}

		var constraints = ParseGenericConstraints();
		Match(SyntaxKind.OpenBraceToken);
		var members = new List<MemberSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			var old = _position;
			if (kind == TypeDeclarationKind.Enum)
				members.Add(ParseEnumVariant());
			else
				members.Add(ParseMember(topLevel: false));
			if (_position == old) NextToken();
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		return new TypeDeclarationSyntax(kind, attributes, modifiers, name, typeParameters, bases, constraints, members,
			RecoverySpan(start, close.Span.End));
	}

	private EnumVariantDeclarationSyntax ParseEnumVariant() {
		var startToken = MatchName();
		var fields = new List<EnumVariantFieldSyntax>();
		if (Current.Kind == SyntaxKind.OpenParenToken) {
			NextToken();
			while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
				var fieldStart = Current.Position;
				var fieldName = MatchName();
				Match(SyntaxKind.ColonToken);
				var fieldType = ParseType();
				fields.Add(new EnumVariantFieldSyntax(fieldName.Text, fieldType, RecoverySpan(fieldStart,
					fieldType.Span.End)));
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
			}
			Match(SyntaxKind.CloseParenToken);
		}

		ExpressionSyntax? explicitValue = null;
		if (Current.Kind == SyntaxKind.EqualsToken) {
			NextToken();
			explicitValue = ParseExpression();
		}

		var end = PreviousEnd();
		if (Current.Kind is SyntaxKind.CommaToken or SyntaxKind.SemicolonToken) {
			end = NextToken().Span.End;
		} else if (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			_diagnostics.Add(new Diagnostic(Current.Span, "Expected ',' or ';' between enum variants."));
		}

		return new EnumVariantDeclarationSyntax(startToken.Text, fields, explicitValue,
			RecoverySpan(startToken.Position, end));
	}

	private FieldDeclarationSyntax ParseField(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		var binding = NextToken().Kind;
		var name = MatchName().Text;
		TypeSyntax? type = null;
		if (Current.Kind == SyntaxKind.ColonToken) {
			NextToken();
			type = ParseType();
		}
		ExpressionSyntax? init = null;
		if (Current.Kind == SyntaxKind.EqualsToken) {
			NextToken();
			init = ParseExpression();
		}
		var semi = Match(SyntaxKind.SemicolonToken);
		return new FieldDeclarationSyntax(attributes, modifiers, binding, name, type, init, RecoverySpan(start,
			semi.Span.End));
	}

	private ConstructorDeclarationSyntax ParseConstructor(int start, IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.NewKeyword);
		Match(SyntaxKind.OpenParenToken);
		var parameters = new List<ParameterSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
			parameters.Add(ParseParameter());
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseParenToken);
		ConstructorInitializerSyntax? initializer = null;
		if (Current.Kind == SyntaxKind.ColonToken) {
			var initializerStart = NextToken().Position;
			var target = MatchName();
			if (target.Text is not ("base" or "this"))
				_diagnostics.Add(new Diagnostic(target.Span, "Constructor initializer must target 'base' or 'this'."));
			IReadOnlyList<ExpressionSyntax> arguments = Current.Kind == SyntaxKind.OpenParenToken
				? ParseArgumentList()
				: Array.Empty<ExpressionSyntax>();
			initializer = new ConstructorInitializerSyntax(
				target.Text,
				arguments,
				RecoverySpan(initializerStart, PreviousEnd()));
		}
		TypeSyntax? throwsType = null;
		var isThrowable = false;
		if (Current.Kind == SyntaxKind.ThrowsKeyword) {
			NextToken();
			throwsType = ParseType();
		} else if (Current.Kind == SyntaxKind.ThrowableKeyword) {
			NextToken();
			isThrowable = true;
		}
		var body = ParseBlock();
		return new ConstructorDeclarationSyntax(modifiers, parameters, initializer, throwsType, isThrowable, body,
			RecoverySpan(start, body.Span.End));
	}

	private List<string> ParseTypeParameterNames() {
		var result = new List<string>();
		if (Current.Kind != SyntaxKind.LessToken) return result;
		NextToken();
		while (Current.Kind is not (SyntaxKind.GreaterToken or SyntaxKind.EndOfFileToken)) {
			result.Add(MatchName().Text);
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.GreaterToken);
		return result;
	}

	private List<GenericConstraintSyntax> ParseGenericConstraints() {
		var result = new List<GenericConstraintSyntax>();
		while (Current.Kind == SyntaxKind.WhereKeyword) {
			var start = NextToken().Position;
			var parameter = MatchName();
			Match(SyntaxKind.ColonToken);
			var constraints = new List<TypeSyntax>();
			while (Current.Kind is not (SyntaxKind.OpenBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.FatArrowToken or SyntaxKind.EndOfFileToken or SyntaxKind.WhereKeyword)) {
				constraints.Add(ParseType());
				if (Current.Kind == SyntaxKind.PlusToken) {
					NextToken();
					continue;
				}
				break;
			}
			if (constraints.Count == 0)
				_diagnostics.Add(new Diagnostic(parameter.Span,
					$"Generic constraint for '{parameter.Text}' requires at least one type."));
			var end = constraints.Count == 0 ? parameter.Span.End : constraints[^1].Span.End;
			result.Add(new GenericConstraintSyntax(parameter.Text, constraints, RecoverySpan(start, end)));
		}
		return result;
	}

	private ImplDeclarationSyntax ParseImpl(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.ImplKeyword);
		var target = ParseType();
		TypeSyntax? interfaceType = null;
		if (Current.Kind == SyntaxKind.ColonToken) {
			NextToken();
			interfaceType = ParseType();
		}
		var constraints = ParseGenericConstraints();
		Match(SyntaxKind.OpenBraceToken);
		var members = new List<MemberSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			var old = _position;
			members.Add(ParseMember(topLevel: false));
			if (_position == old) {
				_diagnostics.Add(new Diagnostic(Current.Span, "Parser made no progress inside impl block."));
				NextToken();
			}
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		return new ImplDeclarationSyntax(attributes, modifiers, target, interfaceType, constraints, members,
			RecoverySpan(start, close.Span.End));
	}

	private PropertyDeclarationSyntax ParseProperty(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.PropKeyword);
		var name = MatchName();
		Match(SyntaxKind.ColonToken);
		var type = ParseType();
		BlockStatementSyntax? getter = null;
		BlockStatementSyntax? setter = null;
		ExpressionSyntax? expressionBody = null;
		var autoGetter = false;
		var autoSetter = false;
		int end;

		if (Current.Kind == SyntaxKind.FatArrowToken) {
			NextToken();
			expressionBody = ParseExpression();
			end = Match(SyntaxKind.SemicolonToken).Span.End;
		} else {
			Match(SyntaxKind.OpenBraceToken);
			while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
				var accessor = Current.Kind;
				if (accessor is not (SyntaxKind.GetKeyword or SyntaxKind.SetKeyword)) {
					_diagnostics.Add(new Diagnostic(Current.Span, "Property body accepts only get/set accessors."));
					NextToken();
					continue;
				}
				NextToken();
				if (Current.Kind == SyntaxKind.SemicolonToken) {
					NextToken();
					if (accessor == SyntaxKind.GetKeyword) autoGetter = true;
					else autoSetter = true;
					continue;
				}
				var body = ParseBlock();
				if (accessor == SyntaxKind.GetKeyword) {
					if (getter is not null || autoGetter) _diagnostics.Add(new Diagnostic(body.Span,
						"Duplicate property getter."));
					getter = body;
				} else {
					if (setter is not null || autoSetter) _diagnostics.Add(new Diagnostic(body.Span,
						"Duplicate property setter."));
					setter = body;
				}
			}
			end = Match(SyntaxKind.CloseBraceToken).Span.End;
		}

		if (getter is null && setter is null && expressionBody is null && !autoGetter && !autoSetter)
			_diagnostics.Add(new Diagnostic(name.Span, $"Property '{name.Text}' requires at least one accessor."));
		return new PropertyDeclarationSyntax(attributes, modifiers, name.Text, type, getter, setter, expressionBody,
			autoGetter, autoSetter, RecoverySpan(start, end));
	}

	private OperatorDeclarationSyntax ParseOperator(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.OperKeyword);
		string operatorText;
		if (Current.Kind == SyntaxKind.OpenBracketToken && Peek(1).Kind == SyntaxKind.CloseBracketToken) {
			NextToken();
			NextToken();
			operatorText = "[]";
		} else if (IsOperatorDeclarationToken(Current.Kind)) {
			operatorText = NextToken().Text;
		} else {
			_diagnostics.Add(new Diagnostic(Current.Span, "Expected overloadable operator after 'oper'."));
			operatorText = NextToken().Text;
		}

		Match(SyntaxKind.OpenParenToken);
		var parameters = new List<ParameterSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
			parameters.Add(ParseParameter());
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseParenToken);
		Match(SyntaxKind.ArrowToken);
		var returnType = ParseType();
		BlockStatementSyntax? body = null;
		ExpressionSyntax? expressionBody = null;
		int end;
		if (Current.Kind == SyntaxKind.FatArrowToken) {
			NextToken();
			expressionBody = ParseExpression();
			end = Match(SyntaxKind.SemicolonToken).Span.End;
		} else {
			body = ParseBlock();
			end = body.Span.End;
		}
		return new OperatorDeclarationSyntax(attributes, modifiers, operatorText, parameters, returnType, body,
			expressionBody, RecoverySpan(start, end));
	}

	private DelegateDeclarationSyntax ParseDelegate(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.DelegateKeyword);
		var name = MatchName();
		var typeParameters = ParseTypeParameterNames();
		Match(SyntaxKind.OpenParenToken);
		var parameters = new List<ParameterSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
			parameters.Add(ParseParameter());
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseParenToken);
		Match(SyntaxKind.ArrowToken);
		var returnType = ParseType();
		var constraints = ParseGenericConstraints();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new DelegateDeclarationSyntax(attributes, modifiers, name.Text, typeParameters, parameters, constraints,
			returnType, RecoverySpan(start, semi.Span.End));
	}

	private EventDeclarationSyntax ParseEvent(int start, IReadOnlyList<AttributeSyntax> attributes,
		IReadOnlyList<ModifierSyntax> modifiers) {
		Match(SyntaxKind.EventKeyword);
		var name = MatchName();
		Match(SyntaxKind.ColonToken);
		var type = ParseType();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new EventDeclarationSyntax(attributes, modifiers, name.Text, type, RecoverySpan(start, semi.Span.End));
	}

	private static bool IsOperatorDeclarationToken(SyntaxKind kind) => kind is
		SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken or
		SyntaxKind.AmpersandToken or SyntaxKind.PipeToken or SyntaxKind.CaretToken or SyntaxKind.BangToken or SyntaxKind.TildeToken or
		SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken or SyntaxKind.LessToken or SyntaxKind.LessEqualsToken or
		SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken or SyntaxKind.LessLessToken or SyntaxKind.GreaterGreaterToken;

	private TypeSyntax ParseType(bool inCastExpression = false) {
		var start = Current.Position;
		var isReadonly = false;
		if (Current.Kind == SyntaxKind.ReadonlyKeyword) {
			isReadonly = true;
			NextToken();
		}

		TypeSyntax type;
		if (Current.Kind == SyntaxKind.FnKeyword) {
			NextToken();
			var isFunctionPointer = Current.Kind == SyntaxKind.StarToken;
			if (isFunctionPointer) NextToken();
			Match(SyntaxKind.OpenParenToken);
			var parameters = new List<TypeSyntax>();
			var parameterNames = new List<string?>();
			while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
				string? parameterName = null;
				// Function types may document ABI parameters using declaration-like syntax:
				//   fn*(pUserData: void*?, size: usize) -> void*?
				// Parameter names are descriptive only and never participate in function-pointer
				// type identity, overload selection, or the native ABI.
				if (IsNameFollowedBy(SyntaxKind.ColonToken)) {
					parameterName = MatchName().Text;
					Match(SyntaxKind.ColonToken);
				}

				parameters.Add(ParseType());
				parameterNames.Add(parameterName);
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
			}
			Match(SyntaxKind.CloseParenToken);
			Match(SyntaxKind.ArrowToken);
			var ret = ParseType();
			var names = parameterNames.Any(name => name is not null) ? parameterNames : null;
			type = isFunctionPointer
				? new FunctionPointerTypeSyntax(parameters, ret, RecoverySpan(start, ret.Span.End), names)
				: new FunctionTypeSyntax(parameters, ret, RecoverySpan(start, ret.Span.End), names);
		} else {
			var name = ParseQualifiedName();
			var args = new List<TypeSyntax>();
			if (Current.Kind == SyntaxKind.LessToken) {
				NextToken();
				while (!IsGenericTypeClose() && Current.Kind != SyntaxKind.EndOfFileToken) {
					args.Add(ParseType());
					if (Current.Kind != SyntaxKind.CommaToken) break;
					NextToken();
				}
				ConsumeGenericTypeClose();
			}
			// A missing type name may consume no token; PreviousEnd() then points
			// to the token preceding the missing name. Preserve a zero-length
			// error node rather than throwing while recovering malformed code.
			type = new NamedTypeSyntax(name, args, RecoverySpan(start, Math.Max(start, PreviousEnd())));
		}

		while (true) {
			// In a cast, `value as u64 * 8u64` is a multiplication, while
			// `value as u8*` remains a pointer cast. Type declarations have no
			// such ambiguity and always consume `*` as a pointer suffix.
			if (Current.Kind == SyntaxKind.StarToken &&
				!(inCastExpression && IsCastMultiplicationOperand(Peek(1).Kind))) {
				var end = NextToken().Span.End;
				type = new PointerTypeSyntax(type, RecoverySpan(start, end));
			} else if (Current.Kind == SyntaxKind.QuestionToken) {
				var end = NextToken().Span.End;
				type = new NullableTypeSyntax(type, RecoverySpan(start, end));
			} else if (Current.Kind == SyntaxKind.AmpersandToken) {
				var end = NextToken().Span.End;
				type = new ReferenceTypeSyntax(type, isReadonly, RecoverySpan(start, end));
				isReadonly = false;
			} else if (Current.Kind == SyntaxKind.OpenBracketToken) {
				NextToken();
				ExpressionSyntax? length = null;
				if (Current.Kind != SyntaxKind.CloseBracketToken)
					length = ParseExpression();
				var close = Match(SyntaxKind.CloseBracketToken);
				type = new ArrayTypeSyntax(type, length, RecoverySpan(start, close.Span.End));
			} else break;
		}
		return type;
	}

	// An unparenthesized primary expression immediately after `*` indicates
	// multiplication in an `as Type` expression. This is intentionally
	// context-sensitive: `u8*` and `u8**` in casts (and pointer declarations)
	// remain supported, including `pointer as u8* * count`.
	// For truly ambiguous pointer arithmetic, use `(pointer as u8*) + offset`.
	private static bool IsCastMultiplicationOperand(SyntaxKind next) => next is
		SyntaxKind.IdentifierToken or SyntaxKind.NumberToken or
		SyntaxKind.StringToken or SyntaxKind.CStringToken or SyntaxKind.CharToken or
		SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword or SyntaxKind.NullKeyword or
		SyntaxKind.OpenParenToken or SyntaxKind.AtToken or SyntaxKind.NewKeyword or
		SyntaxKind.TypeofKeyword or SyntaxKind.MatchKeyword or SyntaxKind.FnKeyword;

	private StatementSyntax ParseStatement() {
		return Current.Kind switch {
			SyntaxKind.OpenBraceToken => ParseBlock(),
			SyntaxKind.VarKeyword or SyntaxKind.LetKeyword or SyntaxKind.ConstKeyword => ParseVariableStatement(),
			SyntaxKind.UsingKeyword => ParseUsingVariableStatement(),
			SyntaxKind.ReturnKeyword => ParseReturnStatement(),
			SyntaxKind.ThrowKeyword => ParseThrowStatement(),
			SyntaxKind.BreakKeyword => ParseSimpleStatement<BreakStatementSyntax>(SyntaxKind.BreakKeyword,
				span => new BreakStatementSyntax(span)),
			SyntaxKind.ContinueKeyword => ParseSimpleStatement<ContinueStatementSyntax>(SyntaxKind.ContinueKeyword,
				span => new ContinueStatementSyntax(span)),
			SyntaxKind.IfKeyword => ParseIfStatement(),
			SyntaxKind.WhenKeyword => ParseConditionalStatement(),
			SyntaxKind.WhileKeyword => ParseWhileStatement(),
			SyntaxKind.DoKeyword => ParseDoWhileStatement(),
			SyntaxKind.ForKeyword => ParseForStatement(),
			SyntaxKind.LoopKeyword => ParseLoopStatement(),
			SyntaxKind.TryKeyword => ParseTryStatement(),
			SyntaxKind.MatchKeyword => ParseMatchStatement(),
			SyntaxKind.DeferKeyword => ParseDeferStatement(),
			SyntaxKind.UnsafeKeyword => ParseUnsafeStatement(),
			SyntaxKind.CheckedKeyword or SyntaxKind.UncheckedKeyword =>
				Peek(1).Kind == SyntaxKind.OpenBraceToken ? ParseOverflowModeStatement() : ParseExpressionStatement(),
			SyntaxKind.AsmKeyword => ParseAsmStatement(),
			SyntaxKind.DeleteKeyword => ParseDeleteStatement(),
			SyntaxKind.YieldKeyword => ParseYieldStatement(),
			_ => ParseExpressionStatement(),
		};
	}

	private BlockStatementSyntax ParseBlock() {
		var open = Match(SyntaxKind.OpenBraceToken);
		var statements = new List<StatementSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			var old = _position;
			statements.Add(ParseStatement());
			if (_position == old) NextToken();
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		return new BlockStatementSyntax(statements, RecoverySpan(open.Position, close.Span.End));
	}

	private StatementSyntax ParseVariableStatement() {
		var binding = NextToken();
		if (Current.Kind == SyntaxKind.OpenParenToken) {
			var pattern = ParseMatchPattern(allowBindings: true);
			Match(SyntaxKind.EqualsToken);
			var initializer = ParseExpression();
			var semi = Match(SyntaxKind.SemicolonToken);
			return new DestructuringVariableDeclarationStatementSyntax(binding.Kind, pattern, initializer,
				RecoverySpan(binding.Position, semi.Span.End));
		}

		var name = MatchName().Text;
		TypeSyntax? type = null;
		if (Current.Kind == SyntaxKind.ColonToken) {
			NextToken();
			type = ParseType();
		}
		ExpressionSyntax? init = null;
		if (Current.Kind == SyntaxKind.EqualsToken) {
			NextToken();
			init = ParseExpression();
		}
		var end = Match(SyntaxKind.SemicolonToken);
		return new VariableDeclarationStatementSyntax(binding.Kind, name, type, init, RecoverySpan(binding.Position,
			end.Span.End));
	}

	private UsingVariableDeclarationStatementSyntax ParseUsingVariableStatement() {
		var start = Match(SyntaxKind.UsingKeyword).Position;
		if (Current.Kind is not (SyntaxKind.VarKeyword or SyntaxKind.LetKeyword)) {
			_diagnostics.Add(new Diagnostic(Current.Span,
				"using currently requires 'var' or 'let': using var resource = ...;"));
			var fallback = new VariableDeclarationStatementSyntax(
				SyntaxKind.VarKeyword,
				"__invalid_using",
				null,
				null,
				Current.Span);
			while (Current.Kind is not (SyntaxKind.SemicolonToken or SyntaxKind.EndOfFileToken))
				NextToken();
			var end = Match(SyntaxKind.SemicolonToken);
			return new UsingVariableDeclarationStatementSyntax(fallback, RecoverySpan(start, end.Span.End));
		}

		var declaration = ParseVariableStatement();
		if (declaration is not VariableDeclarationStatementSyntax variable) {
			_diagnostics.Add(new Diagnostic(declaration.Span, "using does not support destructuring declarations."));
			var fallback = new VariableDeclarationStatementSyntax(
				SyntaxKind.VarKeyword,
				"__invalid_using",
				null,
				null,
				declaration.Span);
			return new UsingVariableDeclarationStatementSyntax(fallback, RecoverySpan(start, declaration.Span.End));
		}

		if (variable.Initializer is null)
			_diagnostics.Add(new Diagnostic(variable.Span, "using resource declaration requires an initializer."));

		return new UsingVariableDeclarationStatementSyntax(variable, RecoverySpan(start, variable.Span.End));
	}

	private ReturnStatementSyntax ParseReturnStatement() {
		var start = NextToken().Position;
		ExpressionSyntax? expr = Current.Kind == SyntaxKind.SemicolonToken ? null : ParseExpression();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new ReturnStatementSyntax(expr, RecoverySpan(start, semi.Span.End));
	}

	private ThrowStatementSyntax ParseThrowStatement() {
		var start = Match(SyntaxKind.ThrowKeyword).Position;
		var expression = ParseExpression();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new ThrowStatementSyntax(expression, RecoverySpan(start, semi.Span.End));
	}

	private T ParseSimpleStatement<T>(SyntaxKind keyword, Func<TextSpan, T> factory) where T : StatementSyntax {
		var start = Match(keyword).Position;
		var semi = Match(SyntaxKind.SemicolonToken);
		return factory(RecoverySpan(start, semi.Span.End));
	}

	private IfStatementSyntax ParseIfStatement() {
		var start = NextToken().Position;
		Match(SyntaxKind.OpenParenToken);
		var condition = ParseExpression();
		Match(SyntaxKind.CloseParenToken);
		var then = ParseStatement();
		StatementSyntax? @else = null;
		if (Current.Kind == SyntaxKind.ElseKeyword) {
			NextToken();
			@else = ParseStatement();
		}
		return new IfStatementSyntax(condition, then, @else, RecoverySpan(start, (@else ?? then).Span.End));
	}

	private ConditionalStatementSyntax ParseConditionalStatement() {
		var start = Match(SyntaxKind.WhenKeyword).Position;
		Match(SyntaxKind.OpenParenToken);
		var condition = ParseExpression();
		Match(SyntaxKind.CloseParenToken);

		var whenTrue = ParseStatement();
		StatementSyntax? whenFalse = null;
		if (Current.Kind == SyntaxKind.ElseKeyword) {
			NextToken();
			// ParseStatement() understands WhenKeyword, so `else when (...)` naturally
			// forms a nested ConditionalStatementSyntax and needs no special token hack.
			whenFalse = ParseStatement();
		}

		return new ConditionalStatementSyntax(
			condition,
			whenTrue,
			whenFalse,
			RecoverySpan(start, (whenFalse ?? whenTrue).Span.End));
	}

	private WhileStatementSyntax ParseWhileStatement() {
		var start = NextToken().Position;
		Match(SyntaxKind.OpenParenToken);
		var condition = ParseExpression();
		Match(SyntaxKind.CloseParenToken);
		var body = ParseStatement();
		return new WhileStatementSyntax(condition, body, RecoverySpan(start, body.Span.End));
	}

	private DoWhileStatementSyntax ParseDoWhileStatement() {
		var start = Match(SyntaxKind.DoKeyword).Position;
		var body = ParseStatement();
		Match(SyntaxKind.WhileKeyword);
		Match(SyntaxKind.OpenParenToken);
		var condition = ParseExpression();
		Match(SyntaxKind.CloseParenToken);
		var semi = Match(SyntaxKind.SemicolonToken);
		return new DoWhileStatementSyntax(body, condition, RecoverySpan(start, semi.Span.End));
	}

	private StatementSyntax ParseForStatement() {
		var start = Match(SyntaxKind.ForKeyword).Position;
		Match(SyntaxKind.OpenParenToken);

		// Range/iterator form: for (i in 0..10) or for (var i in 0..10).
		var hasBindingKeyword = Current.Kind is SyntaxKind.VarKeyword or SyntaxKind.LetKeyword;
		var foreachOffset = hasBindingKeyword ? 1 : 0;
		if (IsNameFollowedBy(SyntaxKind.InKeyword, foreachOffset)) {
			SyntaxKind? bindingKind = null;
			if (hasBindingKeyword) bindingKind = NextToken().Kind;
			var name = MatchName();
			Match(SyntaxKind.InKeyword);
			var iterable = ParseExpression();
			Match(SyntaxKind.CloseParenToken);
			var body = ParseStatement();
			return new ForEachStatementSyntax(bindingKind, name.Text, iterable, body, RecoverySpan(start,
				body.Span.End));
		}

		StatementSyntax? initializer = null;
		if (Current.Kind == SyntaxKind.SemicolonToken) {
			NextToken();
		} else if (Current.Kind is SyntaxKind.VarKeyword or SyntaxKind.LetKeyword or SyntaxKind.ConstKeyword) {
			initializer = ParseVariableStatement();
		} else {
			var initExpression = ParseExpression();
			var semi = Match(SyntaxKind.SemicolonToken);
			initializer = new ExpressionStatementSyntax(initExpression, RecoverySpan(initExpression.Span.Start,
				semi.Span.End));
		}

		ExpressionSyntax? condition = null;
		if (Current.Kind != SyntaxKind.SemicolonToken)
			condition = ParseExpression();
		Match(SyntaxKind.SemicolonToken);

		ExpressionSyntax? iterator = null;
		if (Current.Kind != SyntaxKind.CloseParenToken)
			iterator = ParseExpression();
		Match(SyntaxKind.CloseParenToken);

		var loopBody = ParseStatement();
		return new ForStatementSyntax(initializer, condition, iterator, loopBody, RecoverySpan(start,
			loopBody.Span.End));
	}

	private LoopStatementSyntax ParseLoopStatement() {
		var start = NextToken().Position;
		var body = ParseStatement();
		return new LoopStatementSyntax(body, RecoverySpan(start, body.Span.End));
	}

	private TryStatementSyntax ParseTryStatement() {
		var start = Match(SyntaxKind.TryKeyword).Position;
		var body = ParseBlock();
		var catches = new List<CatchClauseSyntax>();
		while (Current.Kind == SyntaxKind.CatchKeyword) {
			var catchStart = NextToken().Position;
			Match(SyntaxKind.OpenParenToken);
			var name = MatchName();
			Match(SyntaxKind.ColonToken);
			var type = ParseType();
			Match(SyntaxKind.CloseParenToken);
			var catchBody = ParseBlock();
			catches.Add(new CatchClauseSyntax(name.Text, type, catchBody, RecoverySpan(catchStart,
				catchBody.Span.End)));
		}

		BlockStatementSyntax? finallyBody = null;
		if (Current.Kind == SyntaxKind.FinallyKeyword) {
			NextToken();
			finallyBody = ParseBlock();
		}

		if (catches.Count == 0 && finallyBody is null)
			_diagnostics.Add(new Diagnostic(body.Span, "try requires at least one catch or finally clause."));

		var end = finallyBody?.Span.End ?? (catches.Count != 0 ? catches[^1].Span.End : body.Span.End);
		return new TryStatementSyntax(body, catches, finallyBody, RecoverySpan(start, end));
	}

	private MatchStatementSyntax ParseMatchStatement() {
		var start = Match(SyntaxKind.MatchKeyword).Position;
		Match(SyntaxKind.OpenParenToken);
		var expression = ParseExpression();
		Match(SyntaxKind.CloseParenToken);
		Match(SyntaxKind.OpenBraceToken);
		var arms = new List<MatchArmSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			var armStart = Current.Position;
			var pattern = ParseMatchPattern();
			ExpressionSyntax? guard = null;
			if (Current.Kind == SyntaxKind.WhenKeyword) {
				NextToken();
				guard = ParseExpression();
			}
			Match(SyntaxKind.FatArrowToken);
			var armBody = Current.Kind == SyntaxKind.OpenBraceToken ? ParseBlock() : ParseStatement();
			arms.Add(new MatchArmSyntax(pattern, guard, armBody, RecoverySpan(armStart, armBody.Span.End)));
			if (Current.Kind == SyntaxKind.CommaToken) {
				NextToken();
			} else if (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
				_diagnostics.Add(new Diagnostic(Current.Span, "Expected ',' between match arms."));
			}
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		return new MatchStatementSyntax(expression, arms, RecoverySpan(start, close.Span.End));
	}

	private MatchPatternSyntax ParseMatchPattern(bool allowBindings = false) {
		var alternatives = new List<MatchPatternSyntax> { ParseSingleMatchPattern(allowBindings) };
		while (Current.Kind == SyntaxKind.PipeToken) {
			NextToken();
			alternatives.Add(ParseSingleMatchPattern(allowBindings));
		}
		return alternatives.Count == 1
			? alternatives[0]
			: new OrMatchPatternSyntax(alternatives, RecoverySpan(alternatives[0].Span.Start,
				alternatives[^1].Span.End));
	}

	private MatchPatternSyntax ParseSingleMatchPattern(bool allowBindings) {
		var start = Current.Position;
		if (Current.Kind == SyntaxKind.IdentifierToken && Current.Text == "_") {
			var token = NextToken();
			return new WildcardMatchPatternSyntax(token.Span);
		}

		if (Current.Kind == SyntaxKind.OpenParenToken) {
			var open = NextToken();
			var elements = new List<MatchPatternSyntax>();
			while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
				elements.Add(ParseMatchPattern(allowBindings: true));
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
			}
			var close = Match(SyntaxKind.CloseParenToken);
			return new TupleMatchPatternSyntax(elements, RecoverySpan(open.Position, close.Span.End));
		}

		if (Current.Kind is SyntaxKind.NumberToken or SyntaxKind.StringToken or SyntaxKind.CharToken or SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword or SyntaxKind.NullKeyword) {
			var literal = ParsePrimaryExpression();
			if (Current.Kind is SyntaxKind.DotDotToken or SyntaxKind.DotDotEqualsToken) {
				var inclusive = NextToken().Kind == SyntaxKind.DotDotEqualsToken;
				var rangeEnd = ParsePrimaryExpression();
				return new RangeMatchPatternSyntax(literal, rangeEnd, inclusive, RecoverySpan(start,
					rangeEnd.Span.End));
			}
			return new LiteralMatchPatternSyntax(literal, literal.Span);
		}

		var dotted = Current.Kind == SyntaxKind.DotToken;
		if (dotted) NextToken();
		var name = MatchName();
		if (!dotted && allowBindings && Current.Kind != SyntaxKind.OpenParenToken)
			return new BindingMatchPatternSyntax(name.Text, name.Span);

		var bindings = new List<string>();
		var end = name.Span.End;
		if (Current.Kind == SyntaxKind.OpenParenToken) {
			NextToken();
			while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
				if (IsNameStart())
					bindings.Add(MatchName().Text);
				else {
					_diagnostics.Add(new Diagnostic(Current.Span,
						"Enum payload pattern currently binds identifiers (including escaped/contextual names) or '_' only."));
					NextToken();
				}
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
			}
			end = Match(SyntaxKind.CloseParenToken).Span.End;
		}
		return new EnumVariantMatchPatternSyntax(name.Text, bindings, RecoverySpan(start, end));
	}

	private DeferStatementSyntax ParseDeferStatement() {
		var start = NextToken().Position;
		var body = ParseBlock();
		return new DeferStatementSyntax(body, RecoverySpan(start, body.Span.End));
	}

	private UnsafeStatementSyntax ParseUnsafeStatement() {
		var start = Match(SyntaxKind.UnsafeKeyword).Position;
		var body = ParseBlock();
		return new UnsafeStatementSyntax(body, RecoverySpan(start, body.Span.End));
	}

	private OverflowModeStatementSyntax ParseOverflowModeStatement() {
		var keyword = NextToken();
		var body = ParseBlock();
		return new OverflowModeStatementSyntax(keyword.Kind == SyntaxKind.CheckedKeyword,
			body, RecoverySpan(keyword.Position, body.Span.End));
	}

	private AsmStatementSyntax ParseAsmStatement() {
		var start = Match(SyntaxKind.AsmKeyword).Position;
		ExpressionSyntax? condition = null;
		var architectures = new List<string>();
		string? cpu = null;
		string? minimumCpu = null;
		var syntax = "default";
		var requiredFeatures = new List<string>();
		var options = new List<string>();

		if (Current.Kind == SyntaxKind.OpenParenToken) {
			NextToken();
			while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
				var keyToken = Current;
				if (IsAsmNameToken(Current.Kind))
					NextToken();
				else {
					_diagnostics.Add(new Diagnostic(Current.Span, "Expected asm option name."));
					NextToken();
				}
				var key = keyToken.Text;
				Match(SyntaxKind.ColonToken);
				switch (key) {
					case "when":
						condition = ParseExpression();
						break;
					case "arch":
						architectures.AddRange(ParseAsmNameList());
						break;
					case "cpu":
						cpu = ParseAsmName();
						break;
					case "min_cpu":
					case "minCpu":
						minimumCpu = ParseAsmName();
						break;
					case "syntax":
						syntax = ParseAsmName();
						break;
					case "requires":
						requiredFeatures.AddRange(ParseAsmNameList());
						break;
					case "options":
						options.AddRange(ParseAsmNameList());
						break;
					default:
						_diagnostics.Add(new Diagnostic(keyToken.Span,
							$"Unknown asm option '{key}'. Supported options are when, arch, cpu, min_cpu, syntax, requires and options."));
						SkipAsmOptionValue();
						break;
				}

				if (Current.Kind == SyntaxKind.CommaToken) {
					NextToken();
					continue;
				}
				break;
			}
			Match(SyntaxKind.CloseParenToken);
		}

		Match(SyntaxKind.OpenBraceToken);
		var templates = new List<string>();
		var operands = new List<AsmOperandSyntax>();
		var clobbers = new List<string>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			if (Current.Kind == SyntaxKind.StringToken) {
				var text = NextToken();
				templates.Add(text.Value as string ?? text.Text.Trim('"'));
				Match(SyntaxKind.SemicolonToken);
				continue;
			}

			var isInput = Current.Kind == SyntaxKind.InKeyword;
			var isOutput = Current.Kind == SyntaxKind.OutKeyword;
			var isInOut = Current.Kind == SyntaxKind.IdentifierToken && string.Equals(Current.Text, "inout",
				StringComparison.Ordinal);
			if (isInput || isOutput || isInOut) {
				var operandStart = NextToken().Position;
				var direction = isInput ? AsmOperandDirection.In : isOutput ? AsmOperandDirection.Out : AsmOperandDirection.InOut;
				Match(SyntaxKind.OpenParenToken);
				var constraint = ParseAsmConstraint();
				Match(SyntaxKind.CloseParenToken);

				string placeholder;
				ExpressionSyntax expression;
				if (direction == AsmOperandDirection.In && Current.Kind == SyntaxKind.IdentifierToken &&
					Peek(1).Kind == SyntaxKind.EqualsToken) {
					placeholder = NextToken().Text;
					NextToken();
					expression = ParseExpression();
				} else {
					expression = ParseExpression();
					placeholder = expression is NameExpressionSyntax name ? name.Name : string.Empty;
					if (direction != AsmOperandDirection.In && expression is not NameExpressionSyntax)
						_diagnostics.Add(new Diagnostic(expression.Span,
							"asm out/inout operand must target a local variable name."));
					if (placeholder.Length == 0)
						_diagnostics.Add(new Diagnostic(expression.Span,
							"asm input expression requires an explicit placeholder: in(reg) name = expression;"));
				}

				var semi = Match(SyntaxKind.SemicolonToken);
				operands.Add(new AsmOperandSyntax(direction, constraint, placeholder, expression,
					RecoverySpan(operandStart, semi.Span.End)));
				continue;
			}

			if (Current.Kind == SyntaxKind.IdentifierToken && string.Equals(Current.Text, "clobber",
				StringComparison.Ordinal)) {
				NextToken();
				Match(SyntaxKind.OpenParenToken);
				clobbers.Add(ParseAsmName());
				while (Current.Kind == SyntaxKind.CommaToken) {
					NextToken();
					clobbers.Add(ParseAsmName());
				}
				Match(SyntaxKind.CloseParenToken);
				Match(SyntaxKind.SemicolonToken);
				continue;
			}

			_diagnostics.Add(new Diagnostic(Current.Span,
				"Expected asm template string, in/out/inout operand, or clobber(...)."));
			while (Current.Kind is not (SyntaxKind.SemicolonToken or SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
				NextToken();
			if (Current.Kind == SyntaxKind.SemicolonToken) NextToken();
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		if (templates.Count == 0)
			_diagnostics.Add(new Diagnostic(new TextSpan(start, Math.Max(1, close.Span.End - start)),
				"asm block requires at least one instruction/template string."));

		return new AsmStatementSyntax(
			condition,
			architectures,
			cpu,
			minimumCpu,
			syntax,
			requiredFeatures,
			options,
			templates,
			operands,
			clobbers,
			RecoverySpan(start, close.Span.End));
	}

	private IReadOnlyList<string> ParseAsmNameList() {
		if (Current.Kind != SyntaxKind.OpenBracketToken)
			return new[] { ParseAsmName() };

		NextToken();
		var values = new List<string>();
		while (Current.Kind is not (SyntaxKind.CloseBracketToken or SyntaxKind.EndOfFileToken)) {
			values.Add(ParseAsmName());
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseBracketToken);
		return values;
	}

	private string ParseAsmName() {
		if (Current.Kind == SyntaxKind.DotToken) {
			NextToken();
			if (IsAsmNameToken(Current.Kind)) return NextToken().Text;
			_diagnostics.Add(new Diagnostic(Current.Span, "Expected asm name after '.'."));
			return NextToken().Text;
		}
		if (IsAsmNameToken(Current.Kind))
			return NextToken().Text;
		if (Current.Kind == SyntaxKind.StringToken) {
			var token = NextToken();
			return token.Value as string ?? token.Text.Trim('"');
		}

		_diagnostics.Add(new Diagnostic(Current.Span, "Expected asm name (.x64/name) or string literal."));
		return NextToken().Text;
	}

	private static bool IsAsmNameToken(SyntaxKind kind) =>
		kind == SyntaxKind.IdentifierToken || SyntaxFacts.IsKeyword(kind);

	private string ParseAsmConstraint() {
		var name = ParseAsmName();
		return string.IsNullOrWhiteSpace(name) ? "reg" : name;
	}

	private void SkipAsmOptionValue() {
		if (Current.Kind == SyntaxKind.OpenBracketToken) {
			var depth = 0;
			do {
				if (Current.Kind == SyntaxKind.OpenBracketToken) depth++;
				else if (Current.Kind == SyntaxKind.CloseBracketToken) depth--;
				NextToken();
			} while (Current.Kind != SyntaxKind.EndOfFileToken && depth > 0);
			return;
		}

		if (Current.Kind != SyntaxKind.EndOfFileToken)
			NextToken();
	}

	private DeleteStatementSyntax ParseDeleteStatement() {
		var start = NextToken().Position;
		var expr = ParseExpression();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new DeleteStatementSyntax(expr, RecoverySpan(start, semi.Span.End));
	}

	private YieldStatementSyntax ParseYieldStatement() {
		var start = Match(SyntaxKind.YieldKeyword).Position;
		ExpressionSyntax? expression = Current.Kind == SyntaxKind.SemicolonToken ? null : ParseExpression();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new YieldStatementSyntax(expression, RecoverySpan(start, semi.Span.End));
	}

	private ExpressionStatementSyntax ParseExpressionStatement() {
		var expr = ParseExpression();
		var semi = Match(SyntaxKind.SemicolonToken);
		return new ExpressionStatementSyntax(expr, RecoverySpan(expr.Span.Start, semi.Span.End));
	}

	public ExpressionSyntax ParseExpression(int parentPrecedence = 0) {
		var unaryPrecedence = GetUnaryPrecedence(Current.Kind);
		ExpressionSyntax left;
		if (unaryPrecedence != 0 && unaryPrecedence >= parentPrecedence) {
			var op = NextToken();
			var operand = ParseExpression(unaryPrecedence);
			left = new UnaryExpressionSyntax(op.Kind, operand, RecoverySpan(op.Position, operand.Span.End));
		} else if (TryParsePrefixCast(parentPrecedence, out var prefixCast)) {
			// (Type)value is an alternative spelling of value as Type. Both lower
			// through CastExpressionSyntax, retaining the same unsafe/numeric rules.
			left = prefixCast;
		} else {
			left = ParsePrimaryExpression();
		}

		left = ParsePostfix(left);

		while (true) {
			if (Current.Kind == SyntaxKind.QuestionToken && parentPrecedence <= 1) {
				NextToken();
				var whenTrue = ParseExpression();
				Match(SyntaxKind.ColonToken);
				var whenFalse = ParseExpression(1);
				left = new ConditionalExpressionSyntax(left, whenTrue, whenFalse, RecoverySpan(left.Span.Start,
					whenFalse.Span.End));
				continue;
			}

			if (IsAssignment(Current.Kind) && parentPrecedence <= 1) {
				var op = NextToken();
				var right = ParseExpression(1);
				left = new AssignmentExpressionSyntax(left, op.Kind, right, RecoverySpan(left.Span.Start,
					right.Span.End));
				continue;
			}

			// `as` binds more tightly than arithmetic (and other binary operators).
			// Thus `x + y as i32` means `x + (y as i32)`, not `(x + y) as i32`.
			// An explicit `(x + y) as i32` still casts the whole result.
			// Parse the target with the type grammar for pointer/generic types.
			const int castPrecedence = 13;
			if (Current.Kind == SyntaxKind.AsKeyword && castPrecedence > parentPrecedence) {
				NextToken();
				var checkedCast = false;
				var explicitLossy = false;
				if (Current.Kind == SyntaxKind.BangToken) {
					NextToken();
					checkedCast = true;
				} else if (Current.Kind == SyntaxKind.TildeToken) {
					// `as~ T` is an explicitly lossy/truncating conversion. It has the
					// same machine conversion as `as T`, but suppresses lossy-cast
					// diagnostics because the information loss is intentional.
					NextToken();
					explicitLossy = true;
				}

				var targetType = ParseType(inCastExpression: true);
				left = new CastExpressionSyntax(
					left,
					targetType,
					checkedCast,
					explicitLossy,
					RecoverySpan(left.Span.Start, targetType.Span.End));
				continue;
			}

			var precedence = GetBinaryPrecedence(Current.Kind);
			if (precedence == 0 || precedence <= parentPrecedence) break;
			var operatorToken = NextToken();
			var rightExpr = ParseExpression(precedence);
			left = new BinaryExpressionSyntax(left, operatorToken.Kind, rightExpr, RecoverySpan(left.Span.Start,
				rightExpr.Span.End));
		}

		return left;
	}

	/// <summary>
	/// Parse C#/C-style (Type)value without reinterpreting ordinary grouping.
	/// The parser tentatively parses the complete Cyber type grammar and rolls back
	/// when the following token cannot begin an operand. In the ambiguous cases
	/// (name) * value and (name)(args), keep the usual expression interpretation.
	/// </summary>
	private bool TryParsePrefixCast(int parentPrecedence, out ExpressionSyntax cast) {
		cast = null!;
		if (Current.Kind != SyntaxKind.OpenParenToken || parentPrecedence > 13)
			return false;

		var position = _position;
		var pendingClosers = _pendingGenericClosers;
		var diagnosticCount = _diagnostics.Count;
		var start = Current.Position;
		NextToken();
		var type = ParseType();
		var validType = _diagnostics.Count == diagnosticCount
			&& Current.Kind == SyntaxKind.CloseParenToken;
		if (validType) {
			NextToken();
			var next = Current.Kind;
			var canStartOperand = next is
				SyntaxKind.IdentifierToken or SyntaxKind.AtToken or SyntaxKind.NumberToken or
				SyntaxKind.StringToken or SyntaxKind.CStringToken or SyntaxKind.CharToken or
				SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword or SyntaxKind.NullKeyword or
				SyntaxKind.NewKeyword or SyntaxKind.FnKeyword or SyntaxKind.TypeofKeyword or
				SyntaxKind.MatchKeyword or SyntaxKind.BangToken or SyntaxKind.TildeToken;

			// (T)(expression) is ambiguous with invocation of a parenthesized
			// identifier. A primitive or a qualified/pointer type is unambiguous.
			var definiteType = type is not NamedTypeSyntax name
				|| name.TypeArguments.Count > 0
				|| name.Name.Contains('.')
				|| name.Name.Length > 0 && char.IsUpper(name.Name[0])
				|| name.Name is "bool" or "char" or "char8" or "i8" or "i16" or "i32" or "i64" or
					"i128" or "u8" or "u16" or "u32" or "u64" or "u128" or "isize" or "usize" or
					"f16" or "f32" or "f64" or "f128" or "void";
			if (definiteType && next == SyntaxKind.OpenParenToken)
				canStartOperand = true;
			if (definiteType && next is SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken or SyntaxKind.AmpersandToken)
				canStartOperand = true;

			if (canStartOperand) {
				// Bind to the immediate unary/postfix operand, not to a larger
				// arithmetic expression: (i32)value + 1, (i32)-value, etc.
				var expression = ParseExpression(13);
				cast = new CastExpressionSyntax(expression, type, false, false,
					RecoverySpan(start, expression.Span.End));
				return true;
			}
		}
		_position = position;
		_pendingGenericClosers = pendingClosers;
		if (_diagnostics.Count > diagnosticCount)
			_diagnostics.RemoveRange(diagnosticCount, _diagnostics.Count - diagnosticCount);
		return false;
	}

	private ExpressionSyntax ParsePrimaryExpression() {
		var token = Current;
		switch (token.Kind) {
			case SyntaxKind.CheckedKeyword:
			case SyntaxKind.UncheckedKeyword:
			{
				var keyword = NextToken();
				Match(SyntaxKind.OpenParenToken);
				var inner = ParseExpression();
				var close = Match(SyntaxKind.CloseParenToken);
				return new OverflowModeExpressionSyntax(keyword.Kind == SyntaxKind.CheckedKeyword,
					inner, RecoverySpan(keyword.Position, close.Span.End));
			}
			case SyntaxKind.OpenBracketToken:
			{
				var start = NextToken().Position;
				var elements = new List<ExpressionSyntax>();
				while (Current.Kind is not (SyntaxKind.CloseBracketToken or SyntaxKind.EndOfFileToken)) {
					elements.Add(ParseExpression());
					if (Current.Kind != SyntaxKind.CommaToken) break;
					NextToken();
					if (Current.Kind == SyntaxKind.CloseBracketToken) break;
				}
				var close = Match(SyntaxKind.CloseBracketToken);
				return new ArrayLiteralExpressionSyntax(elements, RecoverySpan(start, close.Span.End));
			}
			case SyntaxKind.OpenParenToken:
			{
				NextToken();
				var first = ParseExpression();
				if (Current.Kind == SyntaxKind.CommaToken) {
					var elements = new List<ExpressionSyntax> { first };
					while (Current.Kind == SyntaxKind.CommaToken) {
						NextToken();
						if (Current.Kind == SyntaxKind.CloseParenToken) break;
						elements.Add(ParseExpression());
					}
					var tupleClose = Match(SyntaxKind.CloseParenToken);
					return new TupleExpressionSyntax(elements, RecoverySpan(token.Position, tupleClose.Span.End));
				}
				var close = Match(SyntaxKind.CloseParenToken);
				return new ParenthesizedExpressionSyntax(first, RecoverySpan(token.Position, close.Span.End));
			}
			case SyntaxKind.TrueKeyword:
				NextToken();
				return new LiteralExpressionSyntax(true, token.Text, token.Span);
			case SyntaxKind.FalseKeyword:
				NextToken();
				return new LiteralExpressionSyntax(false, token.Text, token.Span);
			case SyntaxKind.NullKeyword:
				NextToken();
				return new LiteralExpressionSyntax(null, token.Text, token.Span);
			case SyntaxKind.StringToken:
				NextToken();
				return token.Value is InterpolatedStringTokenValue interpolated
					? ParseInterpolatedString(token, interpolated)
					: new LiteralExpressionSyntax(token.Value, token.Text, token.Span);
			case SyntaxKind.NumberToken:
			case SyntaxKind.CharToken:
				NextToken();
				return new LiteralExpressionSyntax(token.Value, token.Text, token.Span);
			case SyntaxKind.CStringToken:
				NextToken();
				return new CStringLiteralExpressionSyntax(Convert.ToString(token.Value,
					CultureInfo.InvariantCulture) ?? string.Empty, token.Text, token.Span);
			case SyntaxKind.NewKeyword:
				return ParseNewExpression();
			case SyntaxKind.FnKeyword:
				return ParseLambdaExpression();
			case SyntaxKind.TypeofKeyword:
				return ParseTypeOfExpression();
			case SyntaxKind.MatchKeyword:
				return ParseMatchExpression();
			case SyntaxKind.DotToken:
				NextToken();
				var contextualName = MatchName();
				return new ContextualNameExpressionSyntax(contextualName.Text, RecoverySpan(token.Position,
					contextualName.Span.End));
			case SyntaxKind.AtToken:
			{
				var escaped = MatchName();
				return new NameExpressionSyntax(escaped.Text, escaped.Span);
			}
			case SyntaxKind.IdentifierToken:
				NextToken();
				return new NameExpressionSyntax(token.Text, token.Span);
			default:
				// In an expression slot, a keyword that has no stronger expression meaning
				// is a contextual identifier. Statement-leading keywords are still handled
				// by ParseStatement before reaching here; ambiguous references can always use @name.
				if (IsNameToken(token.Kind)) {
					NextToken();
					return new NameExpressionSyntax(token.Text, token.Span);
				}
				NextToken();
				var message = $"Expected expression, found {token.Kind}.";
				_diagnostics.Add(new Diagnostic(token.Span, message));
				return new ErrorExpressionSyntax(message, token.Span);
		}
	}

	private InterpolatedStringExpressionSyntax ParseInterpolatedString(SyntaxToken token,
		InterpolatedStringTokenValue interpolated) {
		var parts = new List<InterpolatedStringPartSyntax>(interpolated.Parts.Count);
		foreach (var part in interpolated.Parts) {
			switch (part) {
				case InterpolatedStringTextTokenPart text:
					parts.Add(new InterpolatedStringTextPartSyntax(text.Text, text.Span));
					break;
				case InterpolatedStringExpressionTokenPart expressionPart:
				{
					if (string.IsNullOrWhiteSpace(expressionPart.Text)) {
						_diagnostics.Add(new Diagnostic(expressionPart.Span,
							"Interpolation expression cannot be empty."));
						parts.Add(new InterpolatedStringTextPartSyntax(string.Empty, expressionPart.Span));
						break;
					}
					var parser = new Parser(expressionPart.Text);
					var expression = parser.ParseExpressionFragment();
					foreach (var diagnostic in parser.Diagnostics) {
						var start = Math.Clamp(expressionPart.Span.Start + diagnostic.Span.Start,
							expressionPart.Span.Start, expressionPart.Span.End);
						var end = Math.Clamp(start + diagnostic.Span.Length, start, expressionPart.Span.End);
						_diagnostics.Add(new Diagnostic(RecoverySpan(start, end), diagnostic.Message));
					}
					parts.Add(new InterpolatedStringExpressionPartSyntax(expression, expressionPart.Span));
					break;
				}
			}
		}
		return new InterpolatedStringExpressionSyntax(parts, token.Span);
	}

	private LambdaExpressionSyntax ParseLambdaExpression() {
		var start = Match(SyntaxKind.FnKeyword).Position;
		Match(SyntaxKind.OpenParenToken);
		var parameters = new List<LambdaParameterSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
			var parameterStart = Current.Position;
			var name = MatchName();
			TypeSyntax? type = null;
			if (Current.Kind == SyntaxKind.ColonToken) {
				NextToken();
				type = ParseType();
			}
			parameters.Add(new LambdaParameterSyntax(name.Text, type, RecoverySpan(parameterStart,
				type?.Span.End ?? name.Span.End)));
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseParenToken);
		ExpressionSyntax? expressionBody = null;
		BlockStatementSyntax? blockBody = null;
		int end;
		if (Current.Kind == SyntaxKind.FatArrowToken) {
			NextToken();
			expressionBody = ParseExpression();
			end = expressionBody.Span.End;
		} else {
			blockBody = ParseBlock();
			end = blockBody.Span.End;
		}
		return new LambdaExpressionSyntax(parameters, expressionBody, blockBody, RecoverySpan(start, end));
	}

	private TypeOfExpressionSyntax ParseTypeOfExpression() {
		var start = Match(SyntaxKind.TypeofKeyword).Position;
		Match(SyntaxKind.OpenParenToken);
		var type = ParseType();
		var close = Match(SyntaxKind.CloseParenToken);
		return new TypeOfExpressionSyntax(type, RecoverySpan(start, close.Span.End));
	}

	private MatchExpressionSyntax ParseMatchExpression() {
		var start = Match(SyntaxKind.MatchKeyword).Position;
		Match(SyntaxKind.OpenParenToken);
		var expression = ParseExpression();
		Match(SyntaxKind.CloseParenToken);
		Match(SyntaxKind.OpenBraceToken);
		var arms = new List<MatchExpressionArmSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			var armStart = Current.Position;
			var pattern = ParseMatchPattern();
			ExpressionSyntax? guard = null;
			if (Current.Kind == SyntaxKind.WhenKeyword) {
				NextToken();
				guard = ParseExpression();
			}
			Match(SyntaxKind.FatArrowToken);
			var value = ParseExpression();
			arms.Add(new MatchExpressionArmSyntax(pattern, guard, value, RecoverySpan(armStart, value.Span.End)));
			if (Current.Kind == SyntaxKind.CommaToken) NextToken();
			else if (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken))
				_diagnostics.Add(new Diagnostic(Current.Span, "Expected ',' between match-expression arms."));
		}
		var close = Match(SyntaxKind.CloseBraceToken);
		return new MatchExpressionSyntax(expression, arms, RecoverySpan(start, close.Span.End));
	}

	private ExpressionSyntax ParsePostfix(ExpressionSyntax expression) {
		while (true) {
			if (Current.Kind == SyntaxKind.LessToken
				&& expression is NameExpressionSyntax or MemberAccessExpressionSyntax
				&& TryParseGenericCallTypeArguments(out var typeArguments)) {
				var args = ParseArgumentList();
				expression = new CallExpressionSyntax(
					expression,
					args,
					RecoverySpan(expression.Span.Start, PreviousEnd()),
					typeArguments);
			} else if (Current.Kind == SyntaxKind.OpenParenToken) {
				var args = ParseArgumentList();
				expression = new CallExpressionSyntax(expression, args, RecoverySpan(expression.Span.Start,
					PreviousEnd()));
			} else if (Current.Kind is SyntaxKind.DotToken or SyntaxKind.QuestionDotToken) {
				var op = NextToken();
				var member = MatchName();
				expression = new MemberAccessExpressionSyntax(expression, member.Text,
					op.Kind == SyntaxKind.QuestionDotToken, RecoverySpan(expression.Span.Start, member.Span.End));
			} else if (Current.Kind == SyntaxKind.OpenBracketToken) {
				NextToken();
				var args = new List<ExpressionSyntax>();
				while (Current.Kind is not (SyntaxKind.CloseBracketToken or SyntaxKind.EndOfFileToken)) {
					args.Add(ParseExpression());
					if (Current.Kind != SyntaxKind.CommaToken) break;
					NextToken();
				}
				var close = Match(SyntaxKind.CloseBracketToken);
				expression = new IndexExpressionSyntax(expression, args, RecoverySpan(expression.Span.Start,
					close.Span.End));
			} else if (Current.Kind is SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken or SyntaxKind.BangToken) {
				var op = NextToken();
				expression = new PostfixExpressionSyntax(expression, op.Kind, RecoverySpan(expression.Span.Start,
					op.Span.End));
			} else break;
		}
		return expression;
	}

	private bool TryParseGenericCallTypeArguments(out IReadOnlyList<TypeSyntax> arguments) {
		arguments = Array.Empty<TypeSyntax>();
		if (Current.Kind != SyntaxKind.LessToken) return false;

		var savedPosition = _position;
		var savedPendingClosers = _pendingGenericClosers;
		var savedDiagnosticCount = _diagnostics.Count;
		var parsed = new List<TypeSyntax>();
		try {
			NextToken();
			if (IsGenericTypeClose() || Current.Kind == SyntaxKind.EndOfFileToken)
				return Rollback();

			while (true) {
				parsed.Add(ParseType());
				if (Current.Kind != SyntaxKind.CommaToken) break;
				NextToken();
				if (IsGenericTypeClose() || Current.Kind == SyntaxKind.EndOfFileToken)
					return Rollback();
			}

			if (!IsGenericTypeClose()) return Rollback();
			ConsumeGenericTypeClose();
			if (Current.Kind != SyntaxKind.OpenParenToken) return Rollback();
			arguments = parsed;
			return true;
		} catch {
			return Rollback();
		}

		bool Rollback() {
			_position = savedPosition;
			_pendingGenericClosers = savedPendingClosers;
			if (_diagnostics.Count > savedDiagnosticCount)
				_diagnostics.RemoveRange(savedDiagnosticCount, _diagnostics.Count - savedDiagnosticCount);
			return false;
		}
	}

	private NewExpressionSyntax ParseNewExpression() {
		var start = Match(SyntaxKind.NewKeyword).Position;
		var type = ParseType();
		IReadOnlyList<ExpressionSyntax> args = Current.Kind == SyntaxKind.OpenParenToken
			? ParseArgumentList()
			: Array.Empty<ExpressionSyntax>();
		IReadOnlyList<ObjectInitializerMemberSyntax> initializers = Current.Kind == SyntaxKind.OpenBraceToken
			? ParseObjectInitializer()
			: Array.Empty<ObjectInitializerMemberSyntax>();
		return new NewExpressionSyntax(type, args, initializers, RecoverySpan(start, PreviousEnd()));
	}

	private List<ObjectInitializerMemberSyntax> ParseObjectInitializer() {
		Match(SyntaxKind.OpenBraceToken);
		var members = new List<ObjectInitializerMemberSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseBraceToken or SyntaxKind.EndOfFileToken)) {
			// Both `field = value` and `field: value` are accepted. The optional
			// leading dot is useful for a consistent Cyber contextual-member style
			// (`.field = value`) but is never part of the actual field name.
			var start = Current.Position;
			if (Current.Kind == SyntaxKind.DotToken)
				NextToken();
			var name = MatchName();
			if (Current.Kind is SyntaxKind.EqualsToken or SyntaxKind.ColonToken)
				NextToken();
			else
				_diagnostics.Add(new Diagnostic(Current.Span,
					$"Expected '=' or ':' after object initializer field '{name.Text}', found {Current.Kind}."));
			var value = ParseExpression();
			members.Add(new ObjectInitializerMemberSyntax(
				name.Text,
				value,
				RecoverySpan(start, value.Span.End)));

			// Cyber accepts the C#-style comma separator and also ';' so native/ABI
			// aggregate initialization can be written naturally next to ordinary Cyber
			// field-assignment code. A trailing separator is valid.
			if (Current.Kind is SyntaxKind.CommaToken or SyntaxKind.SemicolonToken) {
				NextToken();
				continue;
			}

			if (Current.Kind != SyntaxKind.CloseBraceToken) {
				_diagnostics.Add(new Diagnostic(Current.Span,
					$"Expected CommaToken, SemicolonToken or CloseBraceToken after object initializer member, found {Current.Kind}."));
				// Recovery: do not consume a likely next contextual/escaped member name here.
				// The outer parser can make progress through MatchName() on the next loop.
				if (!IsNameStart())
					NextToken();
			}
		}
		Match(SyntaxKind.CloseBraceToken);
		return members;
	}

	private List<ExpressionSyntax> ParseArgumentList() {
		Match(SyntaxKind.OpenParenToken);
		var args = new List<ExpressionSyntax>();
		while (Current.Kind is not (SyntaxKind.CloseParenToken or SyntaxKind.EndOfFileToken)) {
			if (Current.Kind is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.MoveKeyword) {
				var mode = NextToken();
				var expression = ParseExpression();
				args.Add(new PassingArgumentExpressionSyntax(mode.Kind, expression, RecoverySpan(mode.Position,
					expression.Span.End)));
			} else {
				args.Add(ParseExpression());
			}
			if (Current.Kind != SyntaxKind.CommaToken) break;
			NextToken();
		}
		Match(SyntaxKind.CloseParenToken);
		return args;
	}

	private string ParseQualifiedName() {
		var parts = new List<string> { MatchName().Text };
		while (Current.Kind == SyntaxKind.DotToken) {
			NextToken();
			parts.Add(MatchName().Text);
		}
		return string.Join('.', parts);
	}

	private bool IsGenericTypeClose() =>
		_pendingGenericClosers > 0 || Current.Kind is SyntaxKind.GreaterToken or SyntaxKind.GreaterGreaterToken;

	private void ConsumeGenericTypeClose() {
		if (_pendingGenericClosers > 0) {
			_pendingGenericClosers--;
			return;
		}

		if (Current.Kind == SyntaxKind.GreaterToken) {
			NextToken();
			return;
		}

		if (Current.Kind == SyntaxKind.GreaterGreaterToken) {
			NextToken();
			_pendingGenericClosers = 1;
			return;
		}

		Match(SyntaxKind.GreaterToken);
	}

	private int PreviousEnd() => _position == 0 ? Current.Position : _tokens[Math.Min(_position - 1,
		_tokens.Count - 1)].Span.End;

	private static bool IsAssignment(SyntaxKind kind) => kind is SyntaxKind.EqualsToken or SyntaxKind.PlusEqualsToken or
		SyntaxKind.MinusEqualsToken or SyntaxKind.StarEqualsToken or SyntaxKind.SlashEqualsToken or SyntaxKind.PercentEqualsToken or
		SyntaxKind.AmpersandEqualsToken or SyntaxKind.PipeEqualsToken or SyntaxKind.CaretEqualsToken or
		SyntaxKind.LessLessEqualsToken or SyntaxKind.GreaterGreaterEqualsToken;

	private static int GetUnaryPrecedence(SyntaxKind kind) => kind is
		SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.BangToken or SyntaxKind.TildeToken or
		SyntaxKind.StarToken or SyntaxKind.AmpersandToken or SyntaxKind.AwaitKeyword ? 13 : 0;

	private static int GetBinaryPrecedence(SyntaxKind kind) => kind switch {
		SyntaxKind.StarToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken => 12,
		SyntaxKind.PlusToken or SyntaxKind.MinusToken => 11,
		SyntaxKind.LessLessToken or SyntaxKind.GreaterGreaterToken => 10,
		SyntaxKind.LessToken or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken or SyntaxKind.IsKeyword => 9,
		SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken => 8,
		SyntaxKind.AmpersandToken => 7,
		SyntaxKind.CaretToken => 6,
		SyntaxKind.PipeToken => 5,
		SyntaxKind.AmpersandAmpersandToken => 4,
		SyntaxKind.PipePipeToken => 3,
		SyntaxKind.QuestionQuestionToken => 2,
		SyntaxKind.DotDotToken or SyntaxKind.DotDotEqualsToken => 2,
		_ => 0,
	};
}
