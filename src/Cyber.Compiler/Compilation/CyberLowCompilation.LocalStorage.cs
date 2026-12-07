using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private sealed partial class FunctionEmitter {
		// A conservative name-based plan. Shadowed declarations of the same name
		// may also get a slot, but no declaration changes storage halfway through
		// lowering a CFG. Ordinary locals still use registers.
		private readonly HashSet<string> _addressTakenNames = new(StringComparer.Ordinal);

		private void CollectAddressTakenNames() {
			ScanAddressTaken(_symbol.Declaration.Body);
			ScanAddressTaken(_symbol.Declaration.ExpressionBody);
			if (_symbol.IsConstructor) {
				ScanAddressTaken(_symbol.ConstructorInitializer);
				if (_symbol.ReceiverType is { } receiver)
					foreach (var field in receiver.Fields)
						if (string.Equals(field.DeclaringType, receiver.Key, StringComparison.Ordinal))
							ScanAddressTaken(field.Initializer);
			}
		}

		private void ScanAddressTaken(AstNode? node) {
			void VisitAll(IEnumerable<AstNode> children) {
				foreach (var child in children) ScanAddressTaken(child);
			}

			switch (node) {
				case UnaryExpressionSyntax unary:
					if (unary.OperatorKind == SyntaxKind.AmpersandToken &&
						unary.Operand is NameExpressionSyntax address)
						_addressTakenNames.Add(address.Name);
					ScanAddressTaken(unary.Operand);
					break;
				case PassingArgumentExpressionSyntax passing:
					if (passing.PassingMode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword
						&& passing.Expression is NameExpressionSyntax borrowed)
						_addressTakenNames.Add(borrowed.Name);
					ScanAddressTaken(passing.Expression);
					break;
				case BlockStatementSyntax block: VisitAll(block.Statements);
				break;
				case VariableDeclarationStatementSyntax variable:
					ScanAddressTaken(variable.Type);
					ScanAddressTaken(variable.Initializer);
					break;
				case UsingVariableDeclarationStatementSyntax usingVariable: ScanAddressTaken(usingVariable.Declaration);
				break;
				case DestructuringVariableDeclarationStatementSyntax destructuring:
					ScanAddressTaken(destructuring.Pattern);
					ScanAddressTaken(destructuring.Initializer);
					break;
				case ExpressionStatementSyntax expression: ScanAddressTaken(expression.Expression);
				break;
				case ReturnStatementSyntax returned: ScanAddressTaken(returned.Expression);
				break;
				case ThrowStatementSyntax thrown: ScanAddressTaken(thrown.Expression);
				break;
				case DeleteStatementSyntax deleted: ScanAddressTaken(deleted.Expression);
				break;
				case YieldStatementSyntax yielded: ScanAddressTaken(yielded.Expression);
				break;
				case IfStatementSyntax conditional:
					ScanAddressTaken(conditional.Condition);
					ScanAddressTaken(conditional.Then);
					ScanAddressTaken(conditional.Else);
					break;
				case ConditionalStatementSyntax conditional:
					ScanAddressTaken(conditional.Condition);
					ScanAddressTaken(conditional.WhenTrue);
					ScanAddressTaken(conditional.WhenFalse);
					break;
				case WhileStatementSyntax loop:
					ScanAddressTaken(loop.Condition);
					ScanAddressTaken(loop.Body);
					break;
				case DoWhileStatementSyntax loop:
					ScanAddressTaken(loop.Body);
					ScanAddressTaken(loop.Condition);
					break;
				case ForStatementSyntax loop:
					ScanAddressTaken(loop.Initializer);
					ScanAddressTaken(loop.Condition);
					ScanAddressTaken(loop.Iterator);
					ScanAddressTaken(loop.Body);
					break;
				case ForEachStatementSyntax loop:
					ScanAddressTaken(loop.Iterable);
					ScanAddressTaken(loop.Body);
					break;
				case LoopStatementSyntax loop: ScanAddressTaken(loop.Body);
				break;
				case DeferStatementSyntax deferred: ScanAddressTaken(deferred.Body);
				break;
				case UnsafeStatementSyntax unsafeBody: ScanAddressTaken(unsafeBody.Body);
				break;
				case OverflowModeStatementSyntax overflow: ScanAddressTaken(overflow.Body);
				break;
				case AsmStatementSyntax assembly:
					ScanAddressTaken(assembly.Condition);
					VisitAll(assembly.Operands);
					break;
				case AsmOperandSyntax operand: ScanAddressTaken(operand.Expression);
				break;
				case TryStatementSyntax attempt:
					ScanAddressTaken(attempt.Body);
					VisitAll(attempt.Catches);
					ScanAddressTaken(attempt.Finally);
					break;
				case CatchClauseSyntax clause: ScanAddressTaken(clause.Body);
				break;
				case MatchStatementSyntax match:
					ScanAddressTaken(match.Expression);
					VisitAll(match.Arms);
					break;
				case MatchArmSyntax arm:
					ScanAddressTaken(arm.Pattern);
					ScanAddressTaken(arm.Guard);
					ScanAddressTaken(arm.Body);
					break;
				case MatchExpressionSyntax match:
					ScanAddressTaken(match.Expression);
					VisitAll(match.Arms);
					break;
				case MatchExpressionArmSyntax arm:
					ScanAddressTaken(arm.Pattern);
					ScanAddressTaken(arm.Guard);
					ScanAddressTaken(arm.Value);
					break;
				case LiteralMatchPatternSyntax literal: ScanAddressTaken(literal.Literal);
				break;
				case RangeMatchPatternSyntax range: ScanAddressTaken(range.Start);
				ScanAddressTaken(range.End);
				break;
				case OrMatchPatternSyntax alternatives: VisitAll(alternatives.Alternatives);
				break;
				case TupleMatchPatternSyntax tuple: VisitAll(tuple.Elements);
				break;
				case BinaryExpressionSyntax binary: ScanAddressTaken(binary.Left);
				ScanAddressTaken(binary.Right);
				break;
				case CastExpressionSyntax cast: ScanAddressTaken(cast.Expression);
				ScanAddressTaken(cast.TargetType);
				break;
				case AssignmentExpressionSyntax assignment: ScanAddressTaken(assignment.Target);
				ScanAddressTaken(assignment.Value);
				break;
				case ConditionalExpressionSyntax conditional:
					ScanAddressTaken(conditional.Condition);
					ScanAddressTaken(conditional.WhenTrue);
					ScanAddressTaken(conditional.WhenFalse);
					break;
				case ParenthesizedExpressionSyntax parenthesized: ScanAddressTaken(parenthesized.Expression);
				break;
				case OverflowModeExpressionSyntax overflow: ScanAddressTaken(overflow.Expression);
				break;
				case CallExpressionSyntax call:
					ScanAddressTaken(call.Target);
					VisitAll(call.Arguments);
					if (call.TypeArguments is not null) VisitAll(call.TypeArguments);
					break;
				case MemberAccessExpressionSyntax member: ScanAddressTaken(member.Target);
				break;
				case IndexExpressionSyntax index: ScanAddressTaken(index.Target);
				VisitAll(index.Arguments);
				break;
				case PostfixExpressionSyntax postfix: ScanAddressTaken(postfix.Operand);
				break;
				case NewExpressionSyntax created:
					ScanAddressTaken(created.Type);
					VisitAll(created.Arguments);
					VisitAll(created.Initializers);
					break;
				case ObjectInitializerMemberSyntax member: ScanAddressTaken(member.Value);
				break;
				case TupleExpressionSyntax tuple: VisitAll(tuple.Elements);
				break;
				case ArrayLiteralExpressionSyntax array: VisitAll(array.Elements);
				break;
				case InterpolatedStringExpressionSyntax interpolated:
					foreach (var part in interpolated.Parts)
						if (part is InterpolatedStringExpressionPartSyntax expressionPart) ScanAddressTaken(expressionPart.Expression);
					break;
				case ConstructorInitializerSyntax initializer: VisitAll(initializer.Arguments);
				break;
				case ArrayTypeSyntax array: ScanAddressTaken(array.ElementType);
				ScanAddressTaken(array.Length);
				break;
				case NamedTypeSyntax named: VisitAll(named.TypeArguments);
				break;
				case PointerTypeSyntax pointer: ScanAddressTaken(pointer.ElementType);
				break;
				case ReferenceTypeSyntax reference: ScanAddressTaken(reference.ElementType);
				break;
				case NullableTypeSyntax nullable: ScanAddressTaken(nullable.ElementType);
				break;
				case FunctionTypeSyntax functionType:
					VisitAll(functionType.Parameters);
					ScanAddressTaken(functionType.ReturnType);
					break;
				case FunctionPointerTypeSyntax functionPointer:
					VisitAll(functionPointer.Parameters);
					ScanAddressTaken(functionPointer.ReturnType);
					break;
				case TypeOfExpressionSyntax typeOf: ScanAddressTaken(typeOf.Type);
				break;
				// Lambda bodies are lowered in their own FunctionEmitter. Leaf
				// nodes, including names and literals, cannot take an address.
			}
		}

		private LocalSymbol CreateLocal(string name, ResolvedType type, int valueId, bool mutable,
			bool definitelyAssigned = true, bool borrowsLocalStorage = false) {
			if (!_addressTakenNames.Contains(name))
				return new LocalSymbol(name, type, valueId, mutable, definitelyAssigned: definitelyAssigned,
					borrowsLocalStorage: borrowsLocalStorage);

			// Emit allocation at the declaration (or parameter prologue), so it
			// dominates every use in that local's lexical lifetime, including
			// back edges, alternative branches, and paths bypassing a borrow.
			var size = EmitConstant(CyberLowValue.Usize((ulong)_compilation.LowTypeStorageSize(type.LowType)));
			var pointer = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.StackAlloc(pointer, size.ValueId));
			if (definitelyAssigned) Emit(CyberLowInstruction.Store(pointer, valueId));
			return new LocalSymbol(name, type, valueId, mutable, addressId: pointer,
				definitelyAssigned: definitelyAssigned, borrowsLocalStorage: borrowsLocalStorage,
				plannedStorage: true);
		}

		private int GetLocalAddress(LocalSymbol local, TextSpan span) {
			if (local.IsIndirect) return local.AddressId;
			// Fail closed rather than reintroducing a path-dependent spill if a
			// future syntax construct misses the planning pass.
			Error(span, $"Internal local storage planning failed for '{local.Name}': no addressable slot was reserved.");
			return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
		}

		private int ReadLocalStorage(LocalSymbol local) {
			if (!local.IsIndirect) return local.ValueId;
			var value = Allocate(local.Type);
			Emit(CyberLowInstruction.Load(value, local.AddressId));
			return value;
		}

		private void WriteLocalStorage(LocalSymbol local, int valueId) {
			Emit(local.IsIndirect
				? CyberLowInstruction.Store(local.AddressId, valueId)
				: CyberLowInstruction.Move(local.ValueId, valueId));
		}

		private void RegisterLocalDebugValue(LocalSymbol local, CyberLowDebugValueKind kind, TextSpan span) {
			RegisterDebugValue(local.IsIndirect ? local.AddressId : local.ValueId, local.Name,
				local.IsIndirect ? local.TypeKey + "&" : local.TypeKey, kind, span);
		}

		private void UpdateAddressDebugValue(int previousId, string name, LocalSymbol local) {
			var index = _debugValues.FindIndex(value => value.ValueId == previousId && value.Name == name);
			if (index >= 0)
				_debugValues[index] = _debugValues[index] with { ValueId = local.AddressId,
					Type = local.TypeKey + "&" };
		}
	}
}
