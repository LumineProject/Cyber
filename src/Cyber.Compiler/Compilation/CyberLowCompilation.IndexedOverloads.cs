using Cyber.Compiler.Syntax;
using Cyber.Compiler.Lowering;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private sealed partial class FunctionEmitter {
		private static ExpressionSyntax UnwrapOverloadParentheses(ExpressionSyntax expression) {
			while (expression is ParenthesizedExpressionSyntax parenthesized)
				expression = parenthesized.Expression;
			return expression;
		}

		// This path is intentionally limited to ordinary, non-generic, by-value
		// calls. Borrowed/moved arguments and candidate-dependent contextual
		// expressions remain on the existing overload-resolution path.
		private ExpressionValue[]? BindIndexedOverloadArguments(
			IReadOnlyList<FunctionSymbol> candidates,
			IReadOnlyList<ExpressionSyntax> arguments) {
			if (!arguments.Any(argument => UnwrapOverloadParentheses(argument) is IndexExpressionSyntax))
				return null;

			var matching = candidates.Where(candidate =>
				candidate.ParameterSemanticTypes.Length == arguments.Count).ToArray();
			if (matching.Length < 2 || matching.Any(candidate => candidate.ReceiverType is not null
					|| candidate.ParameterPassingModes.Any(mode => mode is not null))
				|| arguments.Any(argument => argument is PassingArgumentExpressionSyntax))
				return null;

			var contexts = new ResolvedType?[arguments.Count];
			for (var i = 0; i < arguments.Count; i++) {
				var expression = UnwrapOverloadParentheses(arguments[i]);
				if (expression is IndexExpressionSyntax)
					continue; // normal index lowering determines the value type

				// An explicitly typed literal can be lowered independently of
				// the candidate. Keep syntax-based literal scoring afterwards.
				if (expression is LiteralExpressionSyntax { Value: ulong or double } literal
					&& NumericSuffixType(literal.Text) is not null)
					continue;

				// All candidates must agree on any remaining argument context.
				// Do not prematurely lower contextual literals or expressions
				// when the overload itself is needed to choose their types.
				var expected = matching[0].ParameterSemanticTypes[i];
				if (matching.Any(candidate => candidate.ParameterSemanticTypes[i] != expected))
					return null;
				contexts[i] = expected;
			}

			var bound = new ExpressionValue[arguments.Count];
			for (var i = 0; i < arguments.Count; i++) {
				var expected = contexts[i];
				var value = CompileExpression(arguments[i], expected?.LowType,
					expected?.Union, expected?.Key, expected);
				// A local's ValueId can be a mutable register. Snapshot the
				// value before evaluating later arguments that could change it.
				if (value.Type != CyberLowType.Void) {
					var snapshot = Allocate(value.Type);
					Emit(CyberLowInstruction.Move(snapshot, value.ValueId));
					value = value with { ValueId = snapshot };
				}
				bound[i] = value;
			}
			return bound;
		}
	}
}
