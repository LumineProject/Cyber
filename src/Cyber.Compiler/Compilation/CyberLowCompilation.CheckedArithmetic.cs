using System.Numerics;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private sealed partial class FunctionEmitter {
		// checked and unchecked are lexical modes. A checked call checks the operations in
		// the caller; a called function has its own lexical policy (C#-style semantics).
		private bool _checkedArithmetic;

		private void WithOverflowMode(bool checkedArithmetic, Action body) {
			var previous = _checkedArithmetic;
			_checkedArithmetic = checkedArithmetic;
			try {
				body();
			} finally {
				_checkedArithmetic = previous;
			}
		}

		private ExpressionValue CompileOverflowModeExpression(
			OverflowModeExpressionSyntax mode, CyberLowType? expected,
			UnionSpecialization? union, string? key, ResolvedType? semantic) {
			ExpressionValue result = ExpressionValue.Void;
			WithOverflowMode(mode.Checked, () =>
				result = CompileExpression(mode.Expression, expected, union, key, semantic));
			return result;
		}

		private int EmitCheckedCompare(CyberLowOp op, int left, int right) {
			var dest = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(op, dest, left, right));
			return dest;
		}

		private int EmitCheckedArithmeticValue(CyberLowOp op, int left, int right, CyberLowType type) {
			var dest = Allocate(type);
			Emit(CyberLowInstruction.Binary(op, dest, left, right));
			return dest;
		}

		private void EmitTrapIf(int condition, string message) {
			var zero = EmitConstant(CyberLowValue.Bool(false));
			EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpEq, condition, zero.ValueId), message);
		}

		// Only emit the body on the true edge. Division in checked multiplication
		// must not be evaluated speculatively: the divisor may be zero.
		private void EmitCheckedWhen(int condition, Action body) {
			var branch = Emit(CyberLowInstruction.Branch(condition, 0, 0));
			var truePc = _code.Count;
			body();
			var jump = Emit(CyberLowInstruction.Jump(0));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition, truePc, join));
			Patch(jump, CyberLowInstruction.Jump(join));
		}

		private void GuardCheckedArithmetic(CyberLowOp op, int left, int right, CyberLowType type, TextSpan span) {
			if (!_checkedArithmetic || !IsInteger(type)) return;
			if (op is not (CyberLowOp.Add or CyberLowOp.Sub or CyberLowOp.Mul or CyberLowOp.Div or CyberLowOp.Rem)) return;

			var (min, max) = IntegerRange(type);
			var zero = EmitConstant(IntegerConstant(type, BigInteger.Zero)).ValueId;
			var minimum = EmitConstant(IntegerConstant(type, min)).ValueId;
			var maximum = EmitConstant(IntegerConstant(type, max)).ValueId;
			var message = $"checked arithmetic overflow in {op} ({LowTypeKey(type)}) at offset {span.Start}.";

			if (op is CyberLowOp.Div or CyberLowOp.Rem) {
				EmitTrapIf(EmitCheckedCompare(CyberLowOp.CmpEq, right, zero), message + " Division by zero.");
				if (IsSignedInteger(type)) {
					var minusOne = EmitConstant(IntegerConstant(type, -BigInteger.One)).ValueId;
					var lhsMin = EmitCheckedCompare(CyberLowOp.CmpEq, left, minimum);
					var rhsMinusOne = EmitCheckedCompare(CyberLowOp.CmpEq, right, minusOne);
					EmitTrapIf(EmitCheckedArithmeticValue(CyberLowOp.BitAnd, lhsMin, rhsMinusOne,
						CyberLowType.Bool), message);
				}
				return;
			}

			if (op == CyberLowOp.Mul) {
				if (!IsSignedInteger(type)) {
					EmitCheckedWhen(EmitCheckedCompare(CyberLowOp.CmpGt, right, zero), () => {
						var bound = EmitCheckedArithmeticValue(CyberLowOp.Div, maximum, right, type);
						EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpLe, left, bound), message);
					});
					return;
				}

				var leftPositive = EmitCheckedCompare(CyberLowOp.CmpGt, left, zero);
				var leftNegative = EmitCheckedCompare(CyberLowOp.CmpLt, left, zero);
				var rightPositive = EmitCheckedCompare(CyberLowOp.CmpGt, right, zero);
				var rightNegative = EmitCheckedCompare(CyberLowOp.CmpLt, right, zero);
				void InQuadrant(int first, int second, CyberLowOp comparison, int value, int numerator, int divisor) {
					EmitCheckedWhen(first, () => EmitCheckedWhen(second, () => {
						var bound = EmitCheckedArithmeticValue(CyberLowOp.Div, numerator, divisor, type);
						EmitTrapUnless(EmitCheckedCompare(comparison, value, bound), message);
					}));
				}
				InQuadrant(leftPositive, rightPositive, CyberLowOp.CmpLe, left, maximum, right);
				InQuadrant(leftPositive, rightNegative, CyberLowOp.CmpGe, right, minimum, left);
				InQuadrant(leftNegative, rightPositive, CyberLowOp.CmpGe, left, minimum, right);
				InQuadrant(leftNegative, rightNegative, CyberLowOp.CmpGe, left, maximum, right);
				return;
			}

			if (!IsSignedInteger(type)) {
				if (op == CyberLowOp.Add) {
					var limit = EmitCheckedArithmeticValue(CyberLowOp.Sub, maximum, right, type);
					EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpLe, left, limit), message);
				} else
					EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpGe, left, right), message);
				return;
			}

			var rhsPositive = EmitCheckedCompare(CyberLowOp.CmpGt, right, zero);
			var rhsNegative = EmitCheckedCompare(CyberLowOp.CmpLt, right, zero);
			if (op == CyberLowOp.Add) {
				var upper = EmitCheckedArithmeticValue(CyberLowOp.Sub, maximum, right, type);
				var lower = EmitCheckedArithmeticValue(CyberLowOp.Sub, minimum, right, type);
				EmitCheckedWhen(rhsPositive, () =>
					EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpLe, left, upper), message));
				EmitCheckedWhen(rhsNegative, () =>
					EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpGe, left, lower), message));
			} else {
				var upper = EmitCheckedArithmeticValue(CyberLowOp.Add, maximum, right, type);
				var lower = EmitCheckedArithmeticValue(CyberLowOp.Add, minimum, right, type);
				EmitCheckedWhen(rhsNegative, () =>
					EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpLe, left, upper), message));
				EmitCheckedWhen(rhsPositive, () =>
					EmitTrapUnless(EmitCheckedCompare(CyberLowOp.CmpGe, left, lower), message));
			}
		}

		private void GuardCheckedNegation(int operand, CyberLowType type, TextSpan span) {
			if (!_checkedArithmetic || !IsInteger(type) || !IsSignedInteger(type)) return;
			var (min, _) = IntegerRange(type);
			var minimum = EmitConstant(IntegerConstant(type, min)).ValueId;
			EmitTrapIf(EmitCheckedCompare(CyberLowOp.CmpEq, operand, minimum),
				$"checked unary negation overflow ({LowTypeKey(type)}) at offset {span.Start}.");
		}
	}
}
