using System.Numerics;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private int _constantUncheckedDepth;
	private int _constantCheckedDepth;

	private CompileTimeConstantValue? EvaluateOverflowModeConstant(
		string filePath, OverflowModeExpressionSyntax mode, ResolvedType? expected, string? ownerType) {
		if (mode.Checked && expected is not null && IsConstantIntegerType(expected.LowType)
			&& TryExactConstantInteger(mode.Expression, out var result)) {
			var (min, max) = CompileTimeIntegerRange(expected.LowType);
			if (result < min || result > max)
				return ConstantError(filePath, mode.Span,
					$"checked compile-time arithmetic overflow: {result} cannot fit {expected.Key} [{min}, {max}].");
		}
		if (mode.Checked) _constantCheckedDepth++;
		else _constantUncheckedDepth++;
		try {
			return EvaluateConstantExpression(filePath, mode.Expression, expected, ownerType);
		} finally {
			if (mode.Checked) _constantCheckedDepth--;
			else _constantUncheckedDepth--;
		}
	}

	private bool RejectCheckedConstantBinary(string filePath, BinaryExpressionSyntax expression,
		CyberLowValue left, CyberLowValue right) {
		if (_constantCheckedDepth == 0 || !IsConstantIntegerType(left.Type)) return false;
		if (expression.OperatorKind is not (SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken))
			return false;
		var a = IsConstantSignedIntegerType(left.Type)
			? new BigInteger(ConstantAsSigned(left)) : new BigInteger(left.Bits);
		var b = IsConstantSignedIntegerType(right.Type)
			? new BigInteger(ConstantAsSigned(right)) : new BigInteger(right.Bits);
		var value = expression.OperatorKind switch {
			SyntaxKind.PlusToken => a + b,
			SyntaxKind.MinusToken => a - b,
			_ => a * b
		};
		var (minimum, maximum) = CompileTimeIntegerRange(left.Type);
		if (value >= minimum && value <= maximum) return false;
		ConstantError(filePath, expression.Span,
			$"checked compile-time arithmetic overflow: {value} cannot fit {left.Type} [{minimum}, {maximum}].");
		return true;
	}

	private void WarnConstantOverflow(string filePath, BinaryExpressionSyntax expression, ResolvedType? expected) {
		if (_constantUncheckedDepth != 0 || _constantCheckedDepth != 0 || expected is null ||
			!IsConstantIntegerType(expected.LowType)
			|| expression.OperatorKind is not (SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken)
			|| !TryExactConstantInteger(expression, out var result)) return;
		var (min, max) = CompileTimeIntegerRange(expected.LowType);
		if (result < min || result > max)
			Add(filePath, expression.Span,
				$"Possible compile-time integer overflow: {result} does not fit {expected.Key} [{min}, {max}]. Use checked(...) to reject the overflow or unchecked(...) to explicitly wrap.",
				CyberDiagnosticSeverity.Warning, "CY2201");
	}

	private static bool TryExactConstantInteger(ExpressionSyntax expression, out BigInteger value) {
		switch (expression) {
			case ParenthesizedExpressionSyntax paren:
				return TryExactConstantInteger(paren.Expression, out value);
			case OverflowModeExpressionSyntax mode:
				return TryExactConstantInteger(mode.Expression, out value);
			case LiteralExpressionSyntax { Value: ulong integer }:
				value = integer;
				return true;
			case UnaryExpressionSyntax unary when unary.OperatorKind is SyntaxKind.MinusToken or SyntaxKind.PlusToken:
				if (TryExactConstantInteger(unary.Operand, out var operand)) {
					value = unary.OperatorKind == SyntaxKind.MinusToken ? -operand : operand;
					return true;
				}
				break;
			case BinaryExpressionSyntax binary when binary.OperatorKind is SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.StarToken:
				if (TryExactConstantInteger(binary.Left, out var left)
					&& TryExactConstantInteger(binary.Right, out var right)) {
					value = binary.OperatorKind switch {
						SyntaxKind.PlusToken => left + right,
						SyntaxKind.MinusToken => left - right,
						_ => left * right
					};
					return true;
				}
				break;
		}
		value = default;
		return false;
	}
}
