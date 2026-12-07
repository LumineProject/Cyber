using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	// A bounded interpreter for source-level pure functions used by `const`.
	// Deliberately never executes host functions, native imports, asm, allocation,
	// pointer operations, arbitrary properties or user-defined operators.
	private const int ConstEvalMaximumCallDepth = 32;
	private const int ConstEvalMaximumSteps = 10000;
	private readonly Stack<Dictionary<string, CompileTimeConstantValue>> _constEvalScopes = new();
	private readonly Stack<HashSet<string>> _constEvalReadonlyScopes = new();
	private readonly Stack<ResolvedType> _constEvalReturnTypes = new();
	private int _constEvalCallDepth;
	private int _constEvalRemainingSteps;

	private bool SpendConstEvalStep(string filePath, TextSpan span) {
		if (--_constEvalRemainingSteps >= 0) return true;
		ConstantError(filePath, span,
			$"Compile-time evaluation exceeded {ConstEvalMaximumSteps} steps; possible infinite loop or excessive work.");
		return false;
	}

	private CompileTimeConstantValue? EvaluateConstantCall(
		string filePath, CallExpressionSyntax call, ResolvedType? expected, string? ownerType) {
		if (call.Target is not NameExpressionSyntax name || call.TypeArguments is { Count: > 0 })
			return ConstantError(filePath, call.Span,
				"Compile-time function calls require an unqualified, non-generic pure function name.");

		// Use the declaration AST rather than _functions: constants are evaluated
		// before ordinary function binding, and forward references must work.
		var candidates = _graph.Files
			.SelectMany(file => file.SyntaxTree.Root.Members
				.OfType<FunctionDeclarationSyntax>()
				.Where(fn => fn.Name == name.Name && fn.Parameters.Count == call.Arguments.Count)
				.Select(fn => (Path: file.Path, Declaration: fn)))
			.ToArray();
		if (candidates.Length != 1)
			return ConstantError(filePath, call.Span,
				candidates.Length == 0 ? $"No compile-time function '{name.Name}' with {call.Arguments.Count} argument(s) exists."
					: $"Compile-time call '{name.Name}' is ambiguous; overload resolution is not supported by the constant interpreter.");

		var (targetPath, declaration) = candidates[0];
		if (!declaration.Modifiers.Any(modifier => modifier.Kind == SyntaxKind.PureKeyword)
			|| declaration.TypeParameters.Count != 0
			|| declaration.ThrowsType is not null || declaration.IsThrowable
			|| declaration.Parameters.Any(p => p.PassingMode is not null)
			|| declaration.ExpressionBody is null && declaration.Body is null)
			return ConstantError(filePath, call.Span,
				$"Compile-time call '{name.Name}' requires a non-generic, non-throwing pure fn with by-value parameters and a body.");
		if (_constEvalCallDepth >= ConstEvalMaximumCallDepth)
			return ConstantError(filePath, call.Span,
				$"Compile-time function call depth exceeded {ConstEvalMaximumCallDepth} at '{name.Name}'.");
		if (_constEvalCallDepth == 0) _constEvalRemainingSteps = ConstEvalMaximumSteps;
		if (!SpendConstEvalStep(filePath, call.Span)) return null;

		var returnType = ResolveSemanticType(targetPath, declaration.ReturnType, allowVoid: false);
		if (returnType is null || !IsCompileTimeConstantType(returnType))
			return ConstantError(filePath, call.Span,
				$"Compile-time function '{name.Name}' must return a supported scalar or string const type.");
		var values = new Dictionary<string, CompileTimeConstantValue>(StringComparer.Ordinal);
		for (var i = 0; i < call.Arguments.Count; i++) {
			var parameter = declaration.Parameters[i];
			var type = ResolveSemanticType(targetPath, parameter.Type, allowVoid: false);
			if (type is null || !IsCompileTimeConstantType(type))
				return ConstantError(filePath, parameter.Span,
					$"Parameter '{parameter.Name}' of '{name.Name}' is not supported by compile-time evaluation.");
			var value = EvaluateConstantExpression(filePath, call.Arguments[i], type, ownerType);
			if (value is null) return null;
			if (!ConstantTypesCompatible(type, value.Value.Type))
				return ConstantError(filePath, call.Arguments[i].Span,
					$"Compile-time argument for '{parameter.Name}' must have type '{type.Key}', got '{value.Value.Type.Key}'.");
			if (!values.TryAdd(parameter.Name, value.Value with { Type = type }))
				return ConstantError(filePath, parameter.Span, $"Duplicate compile-time parameter '{parameter.Name}'.");
		}

		_constEvalCallDepth++;
		_constEvalScopes.Push(values);
		_constEvalReadonlyScopes.Push(new HashSet<string>(StringComparer.Ordinal));
		_constEvalReturnTypes.Push(returnType);
		try {
			CompileTimeConstantValue? returned;
			if (declaration.ExpressionBody is not null)
				returned = EvaluateConstantExpression(targetPath, declaration.ExpressionBody, returnType);
			else if (!EvaluateConstantStatement(targetPath, declaration.Body!, out returned) || returned is null)
				return ConstantError(filePath, call.Span,
					$"Compile-time function '{name.Name}' did not return a constant value.");
			if (returned is null) return null;
			if (!ConstantTypesCompatible(returnType, returned.Value.Type))
				return ConstantError(filePath, call.Span,
					$"Compile-time function '{name.Name}' returned '{returned.Value.Type.Key}', expected '{returnType.Key}'.");
			if (expected is not null && !ConstantTypesCompatible(expected, returnType))
				return ConstantError(filePath, call.Span,
					$"Compile-time result has type '{returnType.Key}', expected '{expected.Key}'.");
			return returned.Value with { Type = returnType };
		} finally {
			_constEvalReturnTypes.Pop();
			_constEvalReadonlyScopes.Pop();
			_constEvalScopes.Pop();
			_constEvalCallDepth--;
		}
	}

	private CompileTimeConstantValue? EvaluateConstantConditional(
		string filePath, ConditionalExpressionSyntax conditional,
		ResolvedType? expected, string? ownerType) {
		var test = EvaluateConstantExpression(filePath, conditional.Condition,
			new ResolvedType(CyberLowType.Bool, "bool"), ownerType);
		if (test?.Scalar is not { Type: CyberLowType.Bool } value) return null;
		return EvaluateConstantExpression(filePath,
			value.Bits != 0 ? conditional.WhenTrue : conditional.WhenFalse, expected, ownerType);
	}

	private CompileTimeConstantValue? FindConstEvalLocal(string name) {
		foreach (var scope in _constEvalScopes)
			if (scope.TryGetValue(name, out var value)) return value;
		return null;
	}

	private bool UpdateConstEvalLocal(string name, CompileTimeConstantValue value) {
		var frames = _constEvalScopes.ToArray();
		var readOnlyFrames = _constEvalReadonlyScopes.ToArray();
		for (var i = 0; i < frames.Length; i++) {
			if (!frames[i].ContainsKey(name)) continue;
			if (readOnlyFrames[i].Contains(name)) return false;
			frames[i][name] = value;
			return true;
		}
		return false;
	}

	private bool EvaluateConstantStatement(string filePath, StatementSyntax statement,
		out CompileTimeConstantValue? returned) {
		returned = null;
		if (!SpendConstEvalStep(filePath, statement.Span)) return false;
		switch (statement) {
			case BlockStatementSyntax block:
				_constEvalScopes.Push(new Dictionary<string, CompileTimeConstantValue>(StringComparer.Ordinal));
				_constEvalReadonlyScopes.Push(new HashSet<string>(StringComparer.Ordinal));
				try {
					foreach (var child in block.Statements) {
						if (!EvaluateConstantStatement(filePath, child, out returned)) return false;
						if (returned is not null) return true;
					}
					return true;
				} finally {
					_constEvalReadonlyScopes.Pop();
					_constEvalScopes.Pop();
				}

			case ReturnStatementSyntax ret when ret.Expression is not null:
				returned = EvaluateConstantExpression(filePath, ret.Expression, _constEvalReturnTypes.Peek());
				return returned is not null;

			case VariableDeclarationStatementSyntax local when local.Initializer is not null:
			{
				var expected = local.Type is null ? null : ResolveSemanticType(filePath, local.Type, allowVoid: false);
				if (local.Type is not null && expected is null) return false;
				var value = EvaluateConstantExpression(filePath, local.Initializer, expected);
				if (value is null) return false;
				if (expected is not null && !ConstantTypesCompatible(expected, value.Value.Type)) {
					ConstantError(filePath, local.Span, $"Compile-time local '{local.Name}' type mismatch.");
					return false;
				}
				if (!_constEvalScopes.Peek().TryAdd(local.Name,
					expected is null ? value.Value : value.Value with { Type = expected })) {
					ConstantError(filePath, local.Span, $"Duplicate compile-time local '{local.Name}'.");
					return false;
				}
				if (local.BindingKind != SyntaxKind.VarKeyword)
					_constEvalReadonlyScopes.Peek().Add(local.Name);
				return true;
			}
			case ExpressionStatementSyntax expr:
				return EvaluateConstEvalUpdate(filePath, expr.Expression);

			case IfStatementSyntax conditional:
			{
				var condition = EvaluateConstantExpression(filePath, conditional.Condition,
					new ResolvedType(CyberLowType.Bool, "bool"));
				if (condition?.Scalar is not { Type: CyberLowType.Bool }) return false;
				var branch = condition.Value.Scalar.Value.Bits != 0 ? conditional.Then : conditional.Else;
				return branch is null || EvaluateConstantStatement(filePath, branch, out returned);
			}
			case WhileStatementSyntax whileStatement:
			{
				while (true) {
					if (!SpendConstEvalStep(filePath, whileStatement.Span)) return false;
					var condition = EvaluateConstantExpression(filePath, whileStatement.Condition,
						new ResolvedType(CyberLowType.Bool, "bool"));
					if (condition?.Scalar is not { Type: CyberLowType.Bool }) return false;
					if (condition.Value.Scalar.Value.Bits == 0) return true;
					if (!EvaluateConstantStatement(filePath, whileStatement.Body, out returned)) return false;
					if (returned is not null) return true;
				}
			}
			case ForStatementSyntax forStatement:
			{
				_constEvalScopes.Push(new Dictionary<string, CompileTimeConstantValue>(StringComparer.Ordinal));
				_constEvalReadonlyScopes.Push(new HashSet<string>(StringComparer.Ordinal));
				try {
					if (forStatement.Initializer is not null && !EvaluateConstantStatement(filePath,
						forStatement.Initializer, out returned)) return false;
					while (true) {
						if (!SpendConstEvalStep(filePath, forStatement.Span)) return false;
						if (forStatement.Condition is not null) {
							var condition = EvaluateConstantExpression(filePath, forStatement.Condition,
								new ResolvedType(CyberLowType.Bool, "bool"));
							if (condition?.Scalar is not { Type: CyberLowType.Bool }) return false;
							if (condition.Value.Scalar.Value.Bits == 0) return true;
						}
						if (!EvaluateConstantStatement(filePath, forStatement.Body, out returned)) return false;
						if (returned is not null) return true;
						if (forStatement.Iterator is not null && !EvaluateConstEvalUpdate(filePath,
							forStatement.Iterator)) return false;
					}
				} finally {
					_constEvalReadonlyScopes.Pop();
					_constEvalScopes.Pop();
				}
			}
			default:
				ConstantError(filePath, statement.Span,
					$"Statement '{statement.GetType().Name}' is not permitted during compile-time function evaluation.");
				return false;
		}
	}

	private bool EvaluateConstEvalUpdate(string filePath, ExpressionSyntax expression) {
		if (expression is not AssignmentExpressionSyntax { Target: NameExpressionSyntax name } assignment) {
			ConstantError(filePath, expression.Span,
				"Compile-time statement must be a local assignment; side-effectful operations are forbidden.");
			return false;
		}
		var old = FindConstEvalLocal(name.Name);
		if (old is null) {
			ConstantError(filePath, name.Span, $"Cannot assign to non-local compile-time value '{name.Name}'.");
			return false;
		}
		CompileTimeConstantValue? next;
		if (assignment.OperatorKind == SyntaxKind.EqualsToken)
			next = EvaluateConstantExpression(filePath, assignment.Value, old.Value.Type);
		else {
			var op = assignment.OperatorKind switch {
				SyntaxKind.PlusEqualsToken => SyntaxKind.PlusToken,
				SyntaxKind.MinusEqualsToken => SyntaxKind.MinusToken,
				SyntaxKind.StarEqualsToken => SyntaxKind.StarToken,
				SyntaxKind.SlashEqualsToken => SyntaxKind.SlashToken,
				SyntaxKind.PercentEqualsToken => SyntaxKind.PercentToken,
				SyntaxKind.AmpersandEqualsToken => SyntaxKind.AmpersandToken,
				SyntaxKind.PipeEqualsToken => SyntaxKind.PipeToken,
				SyntaxKind.CaretEqualsToken => SyntaxKind.CaretToken,
				_ => SyntaxKind.BadToken
			};
			if (op == SyntaxKind.BadToken) {
				ConstantError(filePath, assignment.Span, "Unsupported compile-time compound assignment.");
				return false;
			}
			next = EvaluateConstantBinary(filePath,
				new BinaryExpressionSyntax(new NameExpressionSyntax(name.Name, name.Span), op,
					assignment.Value, assignment.Span), old.Value.Type, null);
		}
		if (next is null) return false;
		if (!ConstantTypesCompatible(old.Value.Type, next.Value.Type)) {
			ConstantError(filePath, expression.Span, $"Assignment to '{name.Name}' changed its compile-time type.");
			return false;
		}
		if (!UpdateConstEvalLocal(name.Name, next.Value with { Type = old.Value.Type })) {
			ConstantError(filePath, name.Span, $"Compile-time local '{name.Name}' is readonly.");
			return false;
		}
		return true;
	}
}

// Empty static extension not needed: conditional expressions are implemented in
// the existing partial compiler type below.
