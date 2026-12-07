using System.Globalization;
using System.Numerics;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	/// <summary>
	/// Conservative, call-site-sensitive interval diagnostics. This pass has no effect
	/// on runtime semantics and never assumes that overflow is impossible after a
	/// wraparound, an unknown call or a join of incompatible paths.
	/// </summary>
	private void AnalyzeNumericRanges() => new NumericFlowAnalyzer(this).Run();

	private sealed class NumericFlowAnalyzer {
		private readonly CyberLowCompilation _owner;
		private readonly Dictionary<string, List<FunctionSymbol>> _byName = new(StringComparer.Ordinal);
		private readonly HashSet<int> _active = [];
		private readonly HashSet<int> _recursive = [];
		private readonly Dictionary<int, HashSet<string>> _contexts = [];
		private readonly HashSet<(string File, int Start, int Length)> _reported = [];
		private const int MaximumContexts = 32;
		private enum ArithmeticPolicy : byte { Default, Checked, Unchecked }

		private readonly record struct Interval(BigInteger Min, BigInteger Max) {
			public static Interval Union(Interval a, Interval b) =>
				new(BigInteger.Min(a.Min, b.Min), BigInteger.Max(a.Max, b.Max));
			public override string ToString() => Min == Max
				? Min.ToString(CultureInfo.InvariantCulture)
				: FormattableString.Invariant($"[{Min}, {Max}]");
		}

		private readonly record struct NumberValue(CyberLowType? Type, Interval? Interval) {
			public static NumberValue Unknown => new(null, null);
		}

		private sealed class State {
			public Dictionary<string, NumberValue> Locals { get; } = new(StringComparer.Ordinal);
			public bool Terminated { get; set; }
			public bool Reachable { get; set; } = true;
			public State Clone() {
				var clone = new State { Terminated = Terminated, Reachable = Reachable };
				foreach (var (name, value) in Locals) clone.Locals[name] = value;
				return clone;
			}
		}

		public NumericFlowAnalyzer(CyberLowCompilation owner) => _owner = owner;

		public void Run() {
			var functions = _owner._functions.Where(f => f.Precompiled is null
				&& (f.Declaration.Body is not null || f.Declaration.ExpressionBody is not null)
				&& f.ReceiverType is null
				&& f.ParameterSemanticTypes.Length == f.Declaration.Parameters.Count
				&& _owner.IsUserProjectSource(f.FilePath)).ToArray();
			foreach (var function in functions) {
				if (!_byName.TryGetValue(function.SourceName, out var entries))
					_byName[function.SourceName] = entries = [];
				entries.Add(function);
			}

			var called = new HashSet<int>();
			foreach (var function in functions) {
				void RecordCall(string name, int arity) {
					// Only overloads of the called arity have known call sites.
					// Other overloads still need their full-domain diagnostics.
					if (_byName.TryGetValue(name, out var candidates))
						foreach (var candidate in candidates)
							if (candidate.Declaration.Parameters.Count == arity)
								called.Add(candidate.Index);
				}
				if (function.Declaration.Body is { } body) FindDirectCalls(body, RecordCall);
				if (function.Declaration.ExpressionBody is { } expression) FindDirectCalls(expression, RecordCall);
			}

			// A function invoked only from known call sites inherits their argument
			// intervals. Uncalled/exported entry points must be safe for arbitrary
			// representable arguments. A public function is always such an entry.
			foreach (var function in functions) {
				var isPublic = function.Declaration.Modifiers.Any(m =>
					m.Kind is SyntaxKind.PubKeyword or SyntaxKind.ExportKeyword);
				// Overloading alone does not make every overload a public entry.
				// Ambiguous calls are visited conservatively inside Evaluate(call).
				if (function.SourceName == "main" || !called.Contains(function.Index) || isPublic)
					VisitFunction(function, null);
			}
			// Recursion invalidates call-site-only range proofs; visit recursive
			// functions once more with full parameter domains.
			foreach (var index in _recursive.ToArray()) {
				var function = functions.FirstOrDefault(candidate => candidate.Index == index);
				if (function is not null) VisitFunction(function, null);
			}
		}

		private static void FindDirectCalls(StatementSyntax statement, Action<string, int> record) {
			switch (statement) {
				case BlockStatementSyntax block:
					foreach (var item in block.Statements) FindDirectCalls(item, record);
					break;
				case VariableDeclarationStatementSyntax variable when variable.Initializer is not null:
					FindDirectCalls(variable.Initializer, record);
					break;
				case ExpressionStatementSyntax expression: FindDirectCalls(expression.Expression, record);
				break;
				case ReturnStatementSyntax { Expression: not null } returned: FindDirectCalls(returned.Expression, record);
				break;
				case IfStatementSyntax conditional:
					FindDirectCalls(conditional.Condition, record);
					FindDirectCalls(conditional.Then, record);
					if (conditional.Else is not null) FindDirectCalls(conditional.Else, record);
					break;
				case OverflowModeStatementSyntax mode: FindDirectCalls(mode.Body, record);
				break;
				case WhileStatementSyntax whileLoop:
					FindDirectCalls(whileLoop.Condition, record);
					FindDirectCalls(whileLoop.Body, record);
					break;
				case ForStatementSyntax forLoop:
					if (forLoop.Initializer is not null) FindDirectCalls(forLoop.Initializer, record);
					if (forLoop.Condition is not null) FindDirectCalls(forLoop.Condition, record);
					if (forLoop.Iterator is not null) FindDirectCalls(forLoop.Iterator, record);
					FindDirectCalls(forLoop.Body, record);
					break;
				case DoWhileStatementSyntax doLoop:
					FindDirectCalls(doLoop.Body, record);
					FindDirectCalls(doLoop.Condition, record);
					break;
				case LoopStatementSyntax foreverLoop: FindDirectCalls(foreverLoop.Body, record);
				break;
				case UnsafeStatementSyntax unsafeBody: FindDirectCalls(unsafeBody.Body, record);
				break;
			}
		}

		private static void FindDirectCalls(ExpressionSyntax expression, Action<string, int> record) {
			switch (expression) {
				case CallExpressionSyntax call:
					if (call.Target is NameExpressionSyntax name) record(name.Name, call.Arguments.Count);
					foreach (var arg in call.Arguments) FindDirectCalls(arg, record);
					break;
				case AssignmentExpressionSyntax assignment:
					FindDirectCalls(assignment.Value, record);
					break;
				case BinaryExpressionSyntax binary:
					FindDirectCalls(binary.Left, record);
					FindDirectCalls(binary.Right, record);
					break;
				case UnaryExpressionSyntax unary: FindDirectCalls(unary.Operand, record);
				break;
				case ParenthesizedExpressionSyntax paren: FindDirectCalls(paren.Expression, record);
				break;
				// Calls wrapped in an explicit cast are still known call sites.
				// Otherwise the callee is incorrectly analyzed with full-range
				// parameters, generating false-positive CY2201 warnings.
				case CastExpressionSyntax cast: FindDirectCalls(cast.Expression, record);
				break;
				case OverflowModeExpressionSyntax mode: FindDirectCalls(mode.Expression, record);
				break;
				case ConditionalExpressionSyntax conditional:
					FindDirectCalls(conditional.Condition, record);
					FindDirectCalls(conditional.WhenTrue, record);
					FindDirectCalls(conditional.WhenFalse, record);
					break;
				case ArrayLiteralExpressionSyntax array:
					foreach (var element in array.Elements) FindDirectCalls(element, record);
					break;
			}
		}

		private void VisitFunction(FunctionSymbol function, Interval?[]? arguments) {
			if (_active.Contains(function.Index)) {
				_recursive.Add(function.Index);
				return;
			}
			var parameterTypes = function.ParameterSemanticTypes;
			var effective = new Interval?[parameterTypes.Length];
			for (var i = 0; i < effective.Length; i++)
				effective[i] = arguments is not null && i < arguments.Length ? arguments[i] : null;
			var contextKey = string.Join(";", effective.Select((range, i) =>
				range?.ToString() ?? $"*{parameterTypes[i].LowType}"));
			if (!_contexts.TryGetValue(function.Index, out var seen))
				_contexts[function.Index] = seen = new HashSet<string>(StringComparer.Ordinal);
			if (seen.Contains(contextKey)) return;
			if (seen.Count >= MaximumContexts) {
				// Bounded specialization must fail conservatively, not silently
				// skip the 33rd (possibly overflowing) call context.
				contextKey = "*all";
				if (seen.Contains(contextKey)) return;
				for (var i = 0; i < effective.Length; i++) effective[i] = null;
			}
			seen.Add(contextKey);
			_active.Add(function.Index);
			try {
				var state = new State();
				for (var i = 0; i < function.Declaration.Parameters.Count; i++) {
					var param = function.Declaration.Parameters[i];
					var type = parameterTypes[i].LowType;
					state.Locals[param.Name] = new NumberValue(type,
						IsInteger(type) ? effective[i] ?? Full(type) : null);
				}
				if (function.Declaration.Body is { } block)
					Visit(function, block, state, ArithmeticPolicy.Default);
				else if (function.Declaration.ExpressionBody is { } expression)
					Evaluate(function, expression, state, function.LogicalReturnType.LowType, ArithmeticPolicy.Default);
			} finally { _active.Remove(function.Index); }
		}

		private void Visit(FunctionSymbol function, StatementSyntax statement, State state, ArithmeticPolicy policy) {
			if (state.Terminated || !state.Reachable) return;
			switch (statement) {
				case BlockStatementSyntax block:
				{
					var before = new HashSet<string>(state.Locals.Keys, StringComparer.Ordinal);
					foreach (var item in block.Statements) Visit(function, item, state, policy);
					foreach (var name in state.Locals.Keys.Where(name => !before.Contains(name)).ToArray())
						state.Locals.Remove(name);
					break;
				}
				case OverflowModeStatementSyntax mode: Visit(function, mode.Body, state,
					mode.Checked ? ArithmeticPolicy.Checked : ArithmeticPolicy.Unchecked);
				break;
				case VariableDeclarationStatementSyntax variable:
				{
					var type = ResolveLocalType(function, variable.Type);
					var value = variable.Initializer is not null
						? Evaluate(function, variable.Initializer, state, type, policy)
						: new NumberValue(type, type is not null && IsInteger(type.Value) ? Full(type.Value) : null);
					type ??= value.Type;
					state.Locals[variable.Name] = new NumberValue(type,
						type is not null && IsInteger(type.Value) ? ClipOrFull(value.Interval, type.Value) : null);
					break;
				}
				case ExpressionStatementSyntax expression:
					Evaluate(function, expression.Expression, state, null, policy);
					break;
				case ReturnStatementSyntax returned:
					if (returned.Expression is not null)
						Evaluate(function, returned.Expression, state, function.LogicalReturnType.LowType, policy);
					state.Terminated = true;
					break;
				case IfStatementSyntax conditional:
				{
					Evaluate(function, conditional.Condition, state, CyberLowType.Bool, policy);
					var yes = state.Clone();
					var no = state.Clone();
					Refine(yes, conditional.Condition, true);
					Refine(no, conditional.Condition, false);
					Visit(function, conditional.Then, yes, policy);
					if (conditional.Else is not null) Visit(function, conditional.Else, no, policy);
					MergeInto(state, yes, no);
					break;
				}
				case WhileStatementSyntax whileLoop:
				{
					Evaluate(function, whileLoop.Condition, state, CyberLowType.Bool, policy);
					// Loop-carried values can change on arbitrarily many iterations.
					// Widen before inspecting body, never infer safety from iteration 1.
					var body = state.Clone();
					WidenPotentialLoopVariables(body, whileLoop.Body);
					Refine(body, whileLoop.Condition, true);
					Visit(function, whileLoop.Body, body, policy);
					MergeInto(state, state.Clone(), body);
					break;
				}
				case ForStatementSyntax forLoop:
				{
					if (forLoop.Initializer is not null) Visit(function, forLoop.Initializer, state, policy);
					if (forLoop.Condition is not null) Evaluate(function, forLoop.Condition, state,
						CyberLowType.Bool, policy);
					var body = state.Clone();
					WidenPotentialLoopVariables(body, forLoop.Body);
					if (forLoop.Iterator is not null) WidenPotentialLoopVariables(body, forLoop.Iterator);
					if (forLoop.Condition is not null) Refine(body, forLoop.Condition, true);
					Visit(function, forLoop.Body, body, policy);
					if (forLoop.Iterator is not null) Evaluate(function, forLoop.Iterator, body, null, policy);
					MergeInto(state, state.Clone(), body);
					break;
				}
				case DoWhileStatementSyntax doLoop:
				{
					var body = state.Clone();
					WidenPotentialLoopVariables(body, doLoop.Body);
					Visit(function, doLoop.Body, body, policy);
					Evaluate(function, doLoop.Condition, body, CyberLowType.Bool, policy);
					MergeInto(state, state.Clone(), body);
					break;
				}
				case LoopStatementSyntax foreverLoop:
				{
					var body = state.Clone();
					WidenPotentialLoopVariables(body, foreverLoop.Body);
					Visit(function, foreverLoop.Body, body, policy);
					MergeInto(state, state.Clone(), body);
					break;
				}
				case UnsafeStatementSyntax unsafeBody:
					foreach (var name in state.Locals.Keys.ToArray()) {
						var value = state.Locals[name];
						if (value.Type is { } integer && IsInteger(integer))
							state.Locals[name] = new NumberValue(integer, Full(integer));
					}
					Visit(function, unsafeBody.Body, state, policy);
					break;
			}
		}

		private void WidenPotentialLoopVariables(State state, StatementSyntax body) {
			switch (body) {
				case BlockStatementSyntax block:
					foreach (var item in block.Statements) WidenPotentialLoopVariables(state, item);
					break;
				case ExpressionStatementSyntax expression: WidenPotentialLoopVariables(state, expression.Expression);
				break;
				case IfStatementSyntax branch:
					WidenPotentialLoopVariables(state, branch.Then);
					if (branch.Else is not null) WidenPotentialLoopVariables(state, branch.Else);
					break;
				case OverflowModeStatementSyntax mode: WidenPotentialLoopVariables(state, mode.Body);
				break;
			}
		}

		private void WidenPotentialLoopVariables(State state, ExpressionSyntax expression) {
			switch (expression) {
				case AssignmentExpressionSyntax { Target: NameExpressionSyntax assignedName }:
					if (state.Locals.TryGetValue(assignedName.Name, out var value) && value.Type is { } type &&
						IsInteger(type))
						state.Locals[assignedName.Name] = new NumberValue(type, Full(type));
					break;
				case PostfixExpressionSyntax { Operand: NameExpressionSyntax postfixName }:
					if (state.Locals.TryGetValue(postfixName.Name, out var postValue) &&
						postValue.Type is { } postType && IsInteger(postType))
						state.Locals[postfixName.Name] = new NumberValue(postType, Full(postType));
					break;
			}
		}

		private NumberValue Evaluate(FunctionSymbol function, ExpressionSyntax expression,
			State state, CyberLowType? expected, ArithmeticPolicy policy) {
			switch (expression) {
				case ParenthesizedExpressionSyntax paren: return Evaluate(function, paren.Expression, state,
					expected, policy);
				case OverflowModeExpressionSyntax mode: return Evaluate(function, mode.Expression, state, expected,
					mode.Checked ? ArithmeticPolicy.Checked : ArithmeticPolicy.Unchecked);
				case LiteralExpressionSyntax { Value: ulong integer } literal:
				{
					var type = ConstantNumericSuffixType(literal.Text) ?? (expected is { } e &&
						IsInteger(e) ? e : DefaultIntegerLiteralType(integer));
					return new NumberValue(type, IsInteger(type) ? new Interval(integer, integer) : null);
				}
				case LiteralExpressionSyntax { Value: double } floatingLiteral:
					return new NumberValue(ConstantNumericSuffixType(floatingLiteral.Text) ??
						(expected is CyberLowType.F32 or CyberLowType.F64 ? expected : CyberLowType.F64), null);
				case NameExpressionSyntax globalName:
					if (state.Locals.TryGetValue(globalName.Name, out var local)) return local;
					if (_owner.TryGetRuntimeGlobal(globalName.Name, function.FilePath, out var global))
						return new NumberValue(global.Type.LowType,
							IsInteger(global.Type.LowType) ? Full(global.Type.LowType) : null);
					return NumberValue.Unknown;
				case UnaryExpressionSyntax { OperatorKind: SyntaxKind.MinusToken } unary:
				{
					if (unary.Operand is LiteralExpressionSyntax { Value: ulong magnitude })
						return new NumberValue(expected ?? DefaultNegativeIntegerLiteralType(magnitude),
							new Interval(-new BigInteger(magnitude), -new BigInteger(magnitude)));
					var value = Evaluate(function, unary.Operand, state, expected, policy);
					if (value.Type is not { } type || !IsInteger(type)) return value;
					var range = value.Interval ?? Full(type);
					var result = new Interval(-range.Max, -range.Min);
					return Check(function, unary.Span, type, result, policy, "negation");
				}
				case BinaryExpressionSyntax binary:
				{
					var leftType = expected;
					if (leftType is null && binary.Left is LiteralExpressionSyntax { Value: ulong or double })
						leftType = ProbeType(binary.Right, state);
					var left = Evaluate(function, binary.Left, state, leftType, policy);
					var right = Evaluate(function, binary.Right, state, left.Type, policy);
					if (left.Type is not { } type || !IsInteger(type))
						return new NumberValue(left.Type, null);
					var a = left.Interval ?? Full(type);
					var b = right.Interval ?? Full(type);
					Interval? result = binary.OperatorKind switch {
						SyntaxKind.PlusToken => new Interval(a.Min + b.Min, a.Max + b.Max),
						SyntaxKind.MinusToken => new Interval(a.Min - b.Max, a.Max - b.Min),
						SyntaxKind.StarToken => Product(a, b),
						SyntaxKind.PercentToken when b.Min > 0 => new Interval(
							-BigInteger.Min(BigInteger.Abs(b.Max) - BigInteger.One, BigInteger.Max(BigInteger.Abs(a.Min), BigInteger.Abs(a.Max))),
							BigInteger.Min(b.Max - BigInteger.One, BigInteger.Max(BigInteger.Abs(a.Min), BigInteger.Abs(a.Max)))),
						SyntaxKind.AmpersandToken when b.Min == b.Max && b.Min >= 0 => new Interval(0, b.Max),
						_ => null
					};
					if (result is not null && binary.OperatorKind is SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken)
						return Check(function, binary.Span, type, result.Value, policy, binary.OperatorKind.ToString());
					if (binary.OperatorKind is SyntaxKind.SlashToken or SyntaxKind.PercentToken
						&& IsSigned(type) && a.Min <= Full(type).Min && a.Max >= Full(type).Min
						&& b.Min <= -BigInteger.One && b.Max >= -BigInteger.One)
						Report(function, binary.Span, policy,
							$"Integer division/remainder may overflow on MIN / -1 ({type}).");
					return new NumberValue(type, result is null ? Full(type) : ClipOrFull(result, type));
				}
				case AssignmentExpressionSyntax assignment:
				{
					if (assignment.Target is not NameExpressionSyntax assignedName ||
						!state.Locals.TryGetValue(assignedName.Name, out var assignedLocal)) {
						if (assignment.Target is NameExpressionSyntax assignedGlobalName
							&& _owner.TryGetRuntimeGlobal(assignedGlobalName.Name, function.FilePath, out var assignedGlobal)
							&& IsInteger(assignedGlobal.Type.LowType)) {
							var assignedGlobalType = assignedGlobal.Type.LowType;
							var assignedGlobalIncoming = Evaluate(function, assignment.Value, state, assignedGlobalType,
								policy).Interval ?? Full(assignedGlobalType);
							var assignedGlobalEntire = Full(assignedGlobalType);
							var combined = assignment.OperatorKind switch {
								SyntaxKind.PlusEqualsToken => new Interval(assignedGlobalEntire.Min + assignedGlobalIncoming.Min, assignedGlobalEntire.Max + assignedGlobalIncoming.Max),
								SyntaxKind.MinusEqualsToken => new Interval(assignedGlobalEntire.Min - assignedGlobalIncoming.Max, assignedGlobalEntire.Max - assignedGlobalIncoming.Min),
								SyntaxKind.StarEqualsToken => Product(assignedGlobalEntire, assignedGlobalIncoming),
								_ => assignedGlobalEntire
							};
							if (assignment.OperatorKind is SyntaxKind.PlusEqualsToken or SyntaxKind.MinusEqualsToken or SyntaxKind.StarEqualsToken)
								return Check(function, assignment.Span, assignedGlobalType, combined, policy,
									"global " + assignment.OperatorKind);
							return new NumberValue(assignedGlobalType, combined);
						}
						Evaluate(function, assignment.Value, state, expected, policy);
						return NumberValue.Unknown;
					}
					var right = Evaluate(function, assignment.Value, state, assignedLocal.Type, policy);
					if (assignedLocal.Type is not { } type || !IsInteger(type)) return right;
					var previous = assignedLocal.Interval ?? Full(type);
					var incoming = right.Interval ?? Full(type);
					var result = assignment.OperatorKind switch {
						SyntaxKind.EqualsToken => incoming,
						SyntaxKind.PlusEqualsToken => new Interval(previous.Min + incoming.Min,
							previous.Max + incoming.Max),
						SyntaxKind.MinusEqualsToken => new Interval(previous.Min - incoming.Max,
							previous.Max - incoming.Min),
						SyntaxKind.StarEqualsToken => Product(previous, incoming),
						_ => Full(type)
					};
					var check = assignment.OperatorKind is SyntaxKind.PlusEqualsToken or SyntaxKind.MinusEqualsToken or SyntaxKind.StarEqualsToken
						? Check(function, assignment.Span, type, result, policy, assignment.OperatorKind.ToString())
						: new NumberValue(type, ClipOrFull(result, type));
					state.Locals[assignedName.Name] = check;
					return check;
				}
				case PostfixExpressionSyntax postfix when postfix.Operand is NameExpressionSyntax postfixName
					&& postfix.OperatorKind is SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken:
				{
					if (!state.Locals.TryGetValue(postfixName.Name, out var current) || current.Type is not { } type ||
						!IsInteger(type))
						return NumberValue.Unknown;
					var before = current.Interval ?? Full(type);
					var after = postfix.OperatorKind == SyntaxKind.PlusPlusToken
						? new Interval(before.Min + 1, before.Max + 1)
						: new Interval(before.Min - 1, before.Max - 1);
					state.Locals[postfixName.Name] = Check(function, postfix.Span, type, after, policy,
						postfix.OperatorKind.ToString());
					return current;
				}
				case ConditionalExpressionSyntax conditional:
				{
					Evaluate(function, conditional.Condition, state, CyberLowType.Bool, policy);
					var yes = state.Clone();
					var no = state.Clone();
					Refine(yes, conditional.Condition, true);
					Refine(no, conditional.Condition, false);
					var positive = yes.Reachable
						? Evaluate(function, conditional.WhenTrue, yes, expected, policy) : NumberValue.Unknown;
					var negative = no.Reachable
						? Evaluate(function, conditional.WhenFalse, no, expected, policy) : NumberValue.Unknown;
					MergeInto(state, yes, no);
					return new NumberValue(positive.Type ?? negative.Type,
						positive.Interval is { } a && negative.Interval is { } b ? Interval.Union(a, b) : null);
				}
				case PassingArgumentExpressionSyntax passing:
				{
					var before = Evaluate(function, passing.Expression, state, expected, policy);
					if (passing.PassingMode is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword
						&& passing.Expression is NameExpressionSyntax borrowed
						&& state.Locals.TryGetValue(borrowed.Name, out var borrowedValue)
						&& borrowedValue.Type is { } borrowedType && IsInteger(borrowedType))
						state.Locals[borrowed.Name] = new NumberValue(borrowedType, Full(borrowedType));
					return before;
				}
				case CallExpressionSyntax call:
				{
					var candidate = call.Target is NameExpressionSyntax calledName &&
						_byName.TryGetValue(calledName.Name, out var functions)
						? functions.Where(f => f.Declaration.Parameters.Count == call.Arguments.Count).Take(2).ToArray()
						: Array.Empty<FunctionSymbol>();
					var target = candidate.Length == 1 ? candidate[0] : null;
					var inputs = new Interval?[call.Arguments.Count];
					for (var i = 0; i < call.Arguments.Count; i++) {
						CyberLowType? expectedParameter = target is null
							? null : target.ParameterSemanticTypes[i].LowType;
						inputs[i] = Evaluate(function, call.Arguments[i], state, expectedParameter, policy).Interval;
					}
					if (target is not null) VisitFunction(target, inputs);
					else if (candidate.Length > 1)
						foreach (var ambiguous in candidate) VisitFunction(ambiguous, null);
					return new NumberValue(target?.LogicalReturnType.LowType, null);
				}
				case CastExpressionSyntax cast:
				{
					var resolved = _owner.ResolveSemanticType(function.FilePath, cast.TargetType,
						allowVoid: false, function.TypeSubstitutions);
					var source = Evaluate(function, cast.Expression, state, null, policy);
					return resolved is not null && IsInteger(resolved.LowType)
						? new NumberValue(resolved.LowType, ClipOrFull(source.Interval, resolved.LowType))
						: new NumberValue(resolved?.LowType, null);
				}
				case ArrayLiteralExpressionSyntax array:
					foreach (var element in array.Elements) Evaluate(function, element, state, null, policy);
					return NumberValue.Unknown;
				default: return NumberValue.Unknown;
			}
		}

		private NumberValue Check(FunctionSymbol function, TextSpan span, CyberLowType type,
			Interval result, ArithmeticPolicy policy, string operation) {
			var representable = Full(type);
			if (result.Min < representable.Min || result.Max > representable.Max) {
				Report(function, span, policy,
					$"Possible integer overflow in {operation} for {type}: inferred {result}, representable {representable}. Use checked {{ ... }} to trap or unchecked {{ ... }} to suppress this warning and allow wraparound.");
				// A wrapping result cannot retain its mathematical interval. Even
				// checked code has an unknown result if the operation may trap.
				return new NumberValue(type, representable);
			}
			return new NumberValue(type, result);
		}

		private void Report(FunctionSymbol function, TextSpan span, ArithmeticPolicy policy, string message) {
			// Potential traps in explicit checked code merit a warning too. Only
			// explicit unchecked scopes silence interval diagnostics.
			if (policy == ArithmeticPolicy.Unchecked) return;
			if (_reported.Add((function.FilePath, span.Start, span.Length)))
				_owner.Add(function.FilePath, span, message, CyberDiagnosticSeverity.Warning, "CY2201");
		}

		private static Interval Product(Interval a, Interval b) {
			var combinations = new[] { a.Min * b.Min, a.Min * b.Max, a.Max * b.Min, a.Max * b.Max };
			return new Interval(combinations.Min(), combinations.Max());
		}

		private Interval? ClipOrFull(Interval? interval, CyberLowType type) {
			if (!IsInteger(type)) return null;
			var full = Full(type);
			return interval is { } range && range.Min >= full.Min && range.Max <= full.Max ? range : full;
		}

		private static CyberLowType? ProbeType(ExpressionSyntax expression, State state) => expression switch {
			NameExpressionSyntax name when state.Locals.TryGetValue(name.Name, out var value) => value.Type,
			ParenthesizedExpressionSyntax paren => ProbeType(paren.Expression, state),
			OverflowModeExpressionSyntax mode => ProbeType(mode.Expression, state),
			_ => null
		};

		private CyberLowType? ResolveLocalType(FunctionSymbol function, TypeSyntax? syntax) =>
			syntax is null ? null : _owner.ResolveSemanticType(function.FilePath, syntax,
				allowVoid: false, function.TypeSubstitutions)?.LowType;

		private static bool IsInteger(CyberLowType type) => type is CyberLowType.I8 or CyberLowType.I16
			or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize
			or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or CyberLowType.Usize;
		private static bool IsSigned(CyberLowType type) => type is CyberLowType.I8 or CyberLowType.I16
			or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;

		private Interval Full(CyberLowType type) {
			var bits = type switch {
				CyberLowType.I8 or CyberLowType.U8 => 8,
				CyberLowType.I16 or CyberLowType.U16 => 16,
				CyberLowType.I32 or CyberLowType.U32 => 32,
				CyberLowType.I64 or CyberLowType.U64 => 64,
				CyberLowType.Isize or CyberLowType.Usize => _owner.TargetPointerSizeBytes() * 8,
				_ => 64
			};
			var limit = BigInteger.One << (IsSigned(type) ? bits - 1 : bits);
			return IsSigned(type) ? new Interval(-limit, limit - 1) : new Interval(0, limit - 1);
		}

		private void MergeInto(State target, State yes, State no) {
			target.Terminated = (yes.Terminated || !yes.Reachable) && (no.Terminated || !no.Reachable);
			target.Reachable = yes.Reachable || no.Reachable;
			var active = (yes.Terminated || !yes.Reachable) ? no
				: (no.Terminated || !no.Reachable) ? yes : null;
			foreach (var name in target.Locals.Keys.ToArray()) {
				var left = yes.Locals.GetValueOrDefault(name);
				var right = no.Locals.GetValueOrDefault(name);
				if (active is not null) {
					target.Locals[name] = active.Locals.GetValueOrDefault(name);
					continue;
				}
				var type = left.Type ?? right.Type;
				target.Locals[name] = new NumberValue(type,
					left.Interval is { } a && right.Interval is { } b ? Interval.Union(a, b)
					: type is { } t && IsInteger(t) ? Full(t) : null);
			}
		}

		private void Refine(State state, ExpressionSyntax condition, bool truth) {
			if (condition is ParenthesizedExpressionSyntax paren) {
				Refine(state, paren.Expression, truth);
				return;
			}
			if (condition is not BinaryExpressionSyntax binary) return;
			if (binary.OperatorKind == SyntaxKind.AmpersandAmpersandToken && truth ||
				binary.OperatorKind == SyntaxKind.PipePipeToken && !truth) {
				Refine(state, binary.Left, truth);
				Refine(state, binary.Right, truth);
				return;
			}
			SyntaxKind op;
			BigInteger constant;
			string name;
			if (binary.Left is NameExpressionSyntax left && LiteralValue(binary.Right) is { } rightValue) {
				name = left.Name;
				constant = rightValue;
				op = binary.OperatorKind;
			} else if (binary.Right is NameExpressionSyntax right && LiteralValue(binary.Left) is { } leftValue) {
				name = right.Name;
				constant = leftValue;
				op = binary.OperatorKind switch {
					SyntaxKind.LessToken => SyntaxKind.GreaterToken,
					SyntaxKind.LessEqualsToken => SyntaxKind.GreaterEqualsToken,
					SyntaxKind.GreaterToken => SyntaxKind.LessToken,
					SyntaxKind.GreaterEqualsToken => SyntaxKind.LessEqualsToken,
					_ => binary.OperatorKind
				};
			} else return;
			if (!state.Locals.TryGetValue(name, out var local) || local.Type is not { } type ||
				!IsInteger(type)) return;
			if (!truth)
				op = op switch {
					SyntaxKind.LessToken => SyntaxKind.GreaterEqualsToken,
					SyntaxKind.LessEqualsToken => SyntaxKind.GreaterToken,
					SyntaxKind.GreaterToken => SyntaxKind.LessEqualsToken,
					SyntaxKind.GreaterEqualsToken => SyntaxKind.LessToken,
					SyntaxKind.EqualsEqualsToken => SyntaxKind.BangEqualsToken,
					SyntaxKind.BangEqualsToken => SyntaxKind.EqualsEqualsToken,
					_ => op
				};
			var current = local.Interval ?? Full(type);
			var min = current.Min;
			var max = current.Max;
			switch (op) {
				case SyntaxKind.GreaterToken: min = BigInteger.Max(min, constant + 1);
				break;
				case SyntaxKind.GreaterEqualsToken: min = BigInteger.Max(min, constant);
				break;
				case SyntaxKind.LessToken: max = BigInteger.Min(max, constant - 1);
				break;
				case SyntaxKind.LessEqualsToken: max = BigInteger.Min(max, constant);
				break;
				case SyntaxKind.EqualsEqualsToken: min = BigInteger.Max(min, constant);
				max = BigInteger.Min(max, constant);
				break;
			}
			if (min <= max) state.Locals[name] = new NumberValue(type, new Interval(min, max));
			else state.Reachable = false;
		}

		private static BigInteger? LiteralValue(ExpressionSyntax expression) => expression switch {
			LiteralExpressionSyntax { Value: ulong value } => new BigInteger(value),
			UnaryExpressionSyntax { OperatorKind: SyntaxKind.MinusToken,
				Operand: LiteralExpressionSyntax { Value: ulong value } } => -new BigInteger(value),
			ParenthesizedExpressionSyntax paren => LiteralValue(paren.Expression),
			_ => null
		};
	}
}
