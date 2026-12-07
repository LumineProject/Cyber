using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

/// <summary>Native-only memory primitives. They lower directly to Low IR, never to a host import.</summary>
public sealed partial class CyberLowCompilation {
	private sealed partial class FunctionEmitter {
		private bool TryCompileNativeMemoryIntrinsicCall(CallExpressionSyntax call, out ExpressionValue result) {
			result = ExpressionValue.Void;
			var name = GetStaticCallableName(call.Target);
			if (name is null || !(name.StartsWith("Volatile.", StringComparison.Ordinal)
				|| name.StartsWith("Atomic.", StringComparison.Ordinal)))
				return false;

			var isVolatile = name.StartsWith("Volatile.", StringComparison.Ordinal);
			var method = name[(isVolatile ? "Volatile." : "Atomic.").Length..];
			if (!isVolatile && method == "fence") {
				if (call.TypeArguments is { Count: > 0 }) {
					Error(call.Span, "Atomic.fence does not accept a type argument.");
					return true;
				}
				if (!CheckNativeMemoryAccess(call)) return true;
				if (!CheckNativeMemoryArity(call, 1)) return true;
				var order = ReadConstantMemoryOrder(call.Arguments[0], "fence", allowRelaxed: false);
				if (order >= 0) Emit(CyberLowInstruction.AtomicFence(order));
				return true;
			}

			var operationNames = isVolatile
				? new[] { "load", "store" }
				: new[] { "compareExchange", "fetchAdd", "fetchSub", "fetchAnd", "fetchOr", "fetchXor", "exchange",
					"load", "store" };
			var operation = operationNames.FirstOrDefault(prefix => method.StartsWith(prefix,
				StringComparison.Ordinal));
			if (operation is null) return false;
			var suffix = method[operation.Length..];
			// The traditional loadU32/storeU32 intrinsics remain supported. P1 adds
			// first-class typed calls, e.g. Atomic.load<u32>(address, 1), as well as
			// inference from a T* when the operation name has no suffix.
			var explicitType = call.TypeArguments is { Count: > 0 };
			if (explicitType && (call.TypeArguments!.Count != 1 || suffix.Length != 0)) {
				Error(call.Span, "Native memory intrinsics accept either a concrete type suffix or one generic type argument, not both.");
				return true;
			}
			if (!CheckNativeMemoryAccess(call)) return true;
			var address = call.Arguments.Count == 0 ? ExpressionValue.Void : CompileExpression(call.Arguments[0]);
			if (call.Arguments.Count == 0 || address.Type != CyberLowType.Ptr) {
				Error(call.Span, $"{name} requires a raw pointer as its first argument.");
				return true;
			}
			ResolvedType? requested = null;
			if (explicitType)
				requested = _compilation.ResolveSemanticType(_symbol.FilePath, call.TypeArguments![0],
					allowVoid: false, _symbol.TypeSubstitutions);
			else if (suffix.Length == 0)
				requested = address.ElementType is { LowType: not CyberLowType.Void } pointee ? pointee : null;
			var type = suffix switch {
				"U8" => CyberLowType.U8,
				"U16" => CyberLowType.U16,
				"U32" => CyberLowType.U32,
				"U64" => CyberLowType.U64,
				"I8" => CyberLowType.I8,
				"I16" => CyberLowType.I16,
				"I32" => CyberLowType.I32,
				"I64" => CyberLowType.I64,
				"Usize" => CyberLowType.Usize,
				"Isize" => CyberLowType.Isize,
				"Ptr" => CyberLowType.Ptr,
				"F32" when isVolatile => CyberLowType.F32,
				"F64" when isVolatile => CyberLowType.F64,
				"" when requested is not null => requested.LowType,
				_ => CyberLowType.Void
			};
			if (type == CyberLowType.Void || (!isVolatile && type == CyberLowType.Ptr
				&& operation is not ("load" or "store" or "exchange" or "compareExchange"))
				|| (!isVolatile && (type is CyberLowType.F32 or CyberLowType.F64))) {
				Error(call.Span, $"Unsupported native memory primitive '{name}' for the requested type. Atomic<T> requires an integer or pointer scalar; Volatile<T> also supports floats.");
				return true;
			}
			if (requested is null && suffix.Length == 0) {
				Error(call.Span, $"{name} cannot infer T from an untyped void*; use {name}<T>(ptr, ...) or a typed T*.");
				return true;
			}
			// Named aggregates, managed references and array handles must not be
			// interpreted as pointer-sized atomic scalars: doing so would bypass GC
			// barriers and the declared type's physical layout.
			if (requested is { } named && (named.CAbiType is not null || named.ObjectType is not null
				|| named.IsReference || named.IsNullable || named.Union is not null
				|| named.TupleElements is not null || named.FunctionPointer is not null
				|| named.AwaitedType is not null
				|| (named.LowType == CyberLowType.Ptr && named.Key != "ptr"
					&& !named.Key.EndsWith('*')))) {
				Error(call.Span, $"Native memory operation does not support aggregate or managed type '{named.Key}'.");
				return true;
			}
			if (address.ElementType is { LowType: not CyberLowType.Void } actualElement
				&& actualElement.LowType != type)
				Error(call.Arguments[0].Span, $"{name} accesses {type}, but the pointer references {actualElement.Key}.");
			var scalarKey = requested?.Key ?? ConstantLowTypeKey(type);
			var arity = operation switch {
				"load" => isVolatile ? 1 : 2,
				"store" => isVolatile ? 2 : 3,
				"compareExchange" => call.Arguments.Count is 3 or 5 ? call.Arguments.Count : -1,
				_ => 3
			};
			if (arity < 0) {
				Error(call.Span, "Atomic.compareExchange expects (ptr, expected, desired) or (ptr, expected, desired, successOrder, failureOrder).");
				return true;
			}
			if (!CheckNativeMemoryArity(call, arity)) return true;

			if (operation == "load") {
				var order = isVolatile ? 0 : ReadConstantMemoryOrder(call.Arguments[1], "load", allowRelaxed: true);
				if (order < 0) return true;
				var destination = Allocate(type);
				Emit(isVolatile
					? CyberLowInstruction.VolatileLoad(destination, address.ValueId)
					: CyberLowInstruction.AtomicLoad(destination, address.ValueId, order));
				result = new ExpressionValue(destination, type, scalarKey);
				return true;
			}

			// All other operations have a source value as their second argument.
			var value = CompileExpression(call.Arguments[1], type);
			RequireSameType(call.Arguments[1].Span, type, value.Type);
			if (operation == "store") {
				var order = isVolatile ? 0 : ReadConstantMemoryOrder(call.Arguments[2], "store", allowRelaxed: true);
				if (order < 0) return true;
				Emit(isVolatile
					? CyberLowInstruction.VolatileStore(address.ValueId, value.ValueId)
					: CyberLowInstruction.AtomicStore(address.ValueId, value.ValueId, order));
				return true;
			}
			if (operation == "compareExchange") {
				var desired = CompileExpression(call.Arguments[2], type);
				RequireSameType(call.Arguments[2].Span, type, desired.Type);
				var successOrder = 4;
				var failureOrder = 4;
				if (arity == 5) {
					successOrder = ReadConstantMemoryOrder(call.Arguments[3], "compareExchange", allowRelaxed: true);
					failureOrder = ReadConstantMemoryOrder(call.Arguments[4], "compareExchangeFailure",
						allowRelaxed: true);
					if (successOrder < 0 || failureOrder < 0) return true;
					if (!CyberLowVerifier.IsValidCompareExchangeOrders(successOrder, failureOrder)) {
						Error(call.Span, "compareExchange failure order cannot be release/acq_rel or stronger than the success order.");
						return true;
					}
				}
				var previous = Allocate(type);
				Emit(CyberLowInstruction.AtomicCompareExchange(previous, address.ValueId, value.ValueId,
					desired.ValueId, successOrder, failureOrder));
				result = new ExpressionValue(previous, type, scalarKey);
				return true;
			}

			var rmwOrder = ReadConstantMemoryOrder(call.Arguments[2], operation, allowRelaxed: true);
			if (rmwOrder < 0) return true;
			var oldValue = Allocate(type);
			var op = operation switch {
				"exchange" => CyberLowOp.AtomicExchange,
				"fetchAdd" => CyberLowOp.AtomicFetchAdd,
				"fetchSub" => CyberLowOp.AtomicFetchSub,
				"fetchAnd" => CyberLowOp.AtomicFetchAnd,
				"fetchOr" => CyberLowOp.AtomicFetchOr,
				"fetchXor" => CyberLowOp.AtomicFetchXor,
				_ => throw new InvalidOperationException($"Unsupported atomic operation {operation}.")
			};
			Emit(CyberLowInstruction.AtomicRmw(op, oldValue, address.ValueId, value.ValueId, rmwOrder));
			result = new ExpressionValue(oldValue, type, scalarKey);
			return true;
		}

		private bool CheckNativeMemoryAccess(CallExpressionSyntax call) {
			if (!_compilation._project.Target.IsNativeLlvm || !_compilation._project.Sandbox.AllowUnsafeMemory) {
				Error(call.Span, "Native volatile/atomic primitives require the native LLVM target and sandbox.unsafeMemory=true.");
				return false;
			}
			if (_unsafeDepth == 0) {
				Error(call.Span, "Volatile/Atomic operations must appear inside an explicit unsafe { ... } block.");
				return false;
			}
			return true;
		}

		private bool CheckNativeMemoryArity(CallExpressionSyntax call, int count) {
			if (call.Arguments.Count == count) return true;
			Error(call.Span, $"Native memory operation expects {count} argument(s), got {call.Arguments.Count}.");
			return false;
		}

		// Memory ordering is a compile-time property: never accept dynamic order expressions
		// that could silently map to an invalid LLVM ordering at runtime.
		private int ReadConstantMemoryOrder(ExpressionSyntax expression, string operation, bool allowRelaxed) {
			var evaluated = _compilation.EvaluateConstantExpression(_symbol.FilePath, expression, null);
			if (evaluated is not { Scalar: { } scalar } || scalar.Type is not (
				CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
				or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64
				or CyberLowType.Isize or CyberLowType.Usize) || scalar.Bits > 4) {
				Error(expression.Span, "Atomic memory order must be a compile-time integer: 0=relaxed, 1=acquire, 2=release, 3=acq_rel, 4=seq_cst.");
				return -1;
			}
			var order = (int)scalar.Bits;
			var valid = operation switch {
				"load" => order is 0 or 1 or 4,
				"store" => order is 0 or 2 or 4,
				"fence" => order is 1 or 2 or 3 or 4,
				"compareExchangeFailure" => order is 0 or 1 or 4,
				_ => order is >= 0 and <= 4
			};
			if (!valid || (!allowRelaxed && order == 0)) {
				Error(expression.Span, $"Memory order {order} is not valid for Atomic.{operation}.");
				return -1;
			}
			return order;
		}
	}
}
