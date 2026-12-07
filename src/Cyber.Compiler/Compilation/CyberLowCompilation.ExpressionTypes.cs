using Cyber.Compiler.Syntax;
using Cyber.Compiler.Lowering;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private sealed partial class FunctionEmitter {
		// Type inspection only: do not emit a receiver, load a field, or invoke a
		// getter while ranking candidates. Normal lowering retains all validation.
		private ResolvedType? TryInferOverloadMemberType(MemberAccessExpressionSyntax member) {
			if (member.NullConditional) return null;
			var target = TryInferOverloadExpressionType(member.Target);
			if (target is null) return null;
			if ((member.Member is "Length" or "length") && TryGetInlineArrayLength(target.Key, out _))
				return new ResolvedType(CyberLowType.Usize, "usize");
			if (target.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } aggregate) {
				var field = aggregate.FindField(member.Member);
				return field is not null && field.InlineArrayLength == 0 ? field.Type : null;
			}
			if (target.ObjectType is not { } objectType) return null;
			var objectField = objectType.FindField(member.Member);
			if (objectField is not null) return objectField.Readable ? objectField.Type : null;
			return _compilation.FindPropertyGetter(objectType, member.Member)?.CallReturnType;
		}

		private static bool IsContextualNumericOperand(ExpressionSyntax expression) {
			while (true) {
				if (expression is ParenthesizedExpressionSyntax parenthesized)
					expression = parenthesized.Expression;
				else if (expression is OverflowModeExpressionSyntax overflow)
					expression = overflow.Expression;
				else break;
			}
			return expression is LiteralExpressionSyntax { Value: ulong or double } literal
				&& NumericSuffixType(literal.Text) is null;
		}

		// Only infer a numeric result when a non-contextual operand fixes its
		// width. In particular, 1 + 2 and flag ? 1 : 2 remain contextual; never
		// rank them as i32 merely because that is the default literal type.
		private ResolvedType? TryInferCommonNumericType(ExpressionSyntax left, ExpressionSyntax right) {
			var leftContextual = IsContextualNumericOperand(left);
			var rightContextual = IsContextualNumericOperand(right);
			if (leftContextual && rightContextual) return null;
			var a = leftContextual ? null : TryInferOverloadExpressionType(left);
			var b = rightContextual ? null : TryInferOverloadExpressionType(right);
			if ((!leftContextual && (a is null || !IsNumeric(a.LowType)))
				|| (!rightContextual && (b is null || !IsNumeric(b.LowType)))) return null;
			if (a is not null && b is not null && a.LowType != b.LowType) return null;
			var fixedType = a ?? b;
			if (fixedType is null) return null;
			// For wrapped literals, preserve the existing contextual path rather
			// than claiming a fit that the literal scorer cannot verify.
			if (leftContextual && (UnwrapOverloadParentheses(left) is not LiteralExpressionSyntax
					|| ScoreOverloadArgument(left, fixedType, null) == int.MaxValue)) return null;
			if (rightContextual && (UnwrapOverloadParentheses(right) is not LiteralExpressionSyntax
					|| ScoreOverloadArgument(right, fixedType, null) == int.MaxValue)) return null;
			// Arithmetic results are primitives, not the operand's enum/alias.
			return new ResolvedType(fixedType.LowType, LowTypeKey(fixedType.LowType));
		}

		private ResolvedType? TryInferOverloadBinaryType(BinaryExpressionSyntax binary) {
			if (binary.OperatorKind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken)
				return new ResolvedType(CyberLowType.Bool, "bool");
			var type = TryInferCommonNumericType(binary.Left, binary.Right);
			if (type is null) return null; // user-defined operators retain their existing path
			return binary.OperatorKind switch {
				SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken or SyntaxKind.LessToken
					or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken
					=> new ResolvedType(CyberLowType.Bool, "bool"),
				SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken
					or SyntaxKind.SlashToken or SyntaxKind.PercentToken => type,
				SyntaxKind.AmpersandToken or SyntaxKind.PipeToken or SyntaxKind.CaretToken
					or SyntaxKind.LessLessToken or SyntaxKind.GreaterGreaterToken
					=> IsInteger(type.LowType) ? type : null,
				_ => null
			};
		}

		private ResolvedType? TryInferOverloadConditionalType(ConditionalExpressionSyntax conditional) {
			// Preserve the actual branch identity when both are already typed.
			// Do not guess null, union variants, lambdas or object conversions.
			var leftContextual = IsContextualNumericOperand(conditional.WhenTrue);
			var rightContextual = IsContextualNumericOperand(conditional.WhenFalse);
			if (!leftContextual && !rightContextual) {
				var a = TryInferOverloadExpressionType(conditional.WhenTrue);
				var b = TryInferOverloadExpressionType(conditional.WhenFalse);
				if (a is null || b is null || a.LowType != b.LowType
					|| !(IsNumeric(a.LowType) || a.LowType == CyberLowType.Bool)) return null;
				if (a.Key == b.Key) return a;
				var primitive = LowTypeKey(a.LowType);
				return string.Equals(a.Key, primitive, StringComparison.OrdinalIgnoreCase)
					&& string.Equals(b.Key, primitive, StringComparison.OrdinalIgnoreCase)
					? new ResolvedType(a.LowType, primitive) : null;
			}
			var fixedBranch = TryInferOverloadExpressionType(leftContextual ? conditional.WhenFalse : conditional.WhenTrue);
			if (fixedBranch is null || !string.Equals(fixedBranch.Key,
					LowTypeKey(fixedBranch.LowType), StringComparison.OrdinalIgnoreCase)) return null;
			return TryInferCommonNumericType(conditional.WhenTrue, conditional.WhenFalse);
		}
	}
}
