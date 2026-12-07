using System.Globalization;

namespace Cyber.Compiler.Lowering;

/// <summary>
/// Backend-independent structural/type verifier for Cyber Low IR. A backend may
/// assume these invariants and focus on target lowering rather than source-language rules.
/// </summary>
public static class CyberLowVerifier {
	// C11/C++11 order constraints: failure is load-only and no stronger than success.
	public static bool IsValidCompareExchangeOrders(int success, int failure) =>
		(success is >= 0 and <= 4) && (failure is 0 or 1 or 4) &&
		(success switch {
			0 => failure == 0,
			1 => failure is 0 or 1,
			2 => failure == 0,
			3 => failure is 0 or 1,
			4 => failure is 0 or 1 or 4,
			_ => false
		});

	public static (int Success, int Failure) DecodeCompareExchangeOrders(CyberLowInstruction instruction) =>
		instruction.E == 0 && instruction.F == 0
			? (4, 4)  // Pre-existing five-operand Low IR CAS is seq_cst/seq_cst.
			: (instruction.E - 1, instruction.F - 1);

	private static void VerifyPlacement(CyberNativePlacement? placement, string symbol, bool allowThreadLocal) {
		if (placement is null) return;
		if (placement.Alignment is < 0 or > 1048576 ||
			(placement.Alignment != 0 && (placement.Alignment & (placement.Alignment - 1)) != 0))
			throw new InvalidOperationException($"Low IR '{symbol}' has invalid native alignment.");
		if (placement.Section is { } section &&
			(string.IsNullOrWhiteSpace(section) || section.Length > 255 || section.Any(char.IsControl)))
			throw new InvalidOperationException($"Low IR '{symbol}' has invalid section name.");
		if (placement.ThreadLocal && !allowThreadLocal)
			throw new InvalidOperationException($"Low IR function '{symbol}' cannot be thread-local.");
	}

	public static void Verify(CyberLowModule module) {
		ArgumentNullException.ThrowIfNull(module);
		for (var i = 0; i < module.Constants.Length; i++) {
			if (module.Constants[i].Type == CyberLowType.Void)
				throw new InvalidOperationException($"Low IR constant {i} cannot be void.");
		}

		var globalNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var global in module.Globals) {
			if (string.IsNullOrWhiteSpace(global.Name) || !globalNames.Add(global.Name))
				throw new InvalidOperationException($"Low IR contains an invalid or duplicate global name '{global.Name}'.");
			if (global.StorageBytes < 0 || global.StorageBytes > 64 * 1024 * 1024)
				throw new InvalidOperationException($"Low IR global '{global.Name}' has an invalid storage size.");
			if (global.StorageAlignment < 0 || global.StorageAlignment > 1048576 ||
				(global.StorageAlignment != 0 && (global.StorageAlignment & (global.StorageAlignment - 1)) != 0))
				throw new InvalidOperationException($"Low IR global '{global.Name}' has an invalid storage alignment.");
			if (global.StorageBytes == 0) {
				if (global.InitialValue.Type is CyberLowType.Void or CyberLowType.Ptr ||
					global.InitialBytes is { Length: > 0 })
					throw new InvalidOperationException($"Low IR scalar global '{global.Name}' has invalid initializer/storage.");
			} else if (global.InitialValue.Type != CyberLowType.Ptr ||
					 (global.InitialBytes is { } initial && initial.Length != global.StorageBytes))
				throw new InvalidOperationException($"Low IR aggregate global '{global.Name}' requires pointer-marked storage and exactly sized initialization bytes.");
			VerifyPlacement(global.NativePlacement, global.Name, allowThreadLocal: true);
		}

		for (var i = 0; i < module.Functions.Length; i++)
			VerifyFunction(module, i, module.Functions[i]);

		if (module.EntryFunction != CyberLowModule.NoEntryPoint &&
			(uint)module.EntryFunction >= (uint)module.Functions.Length)
			throw new InvalidOperationException($"Low IR entry function {module.EntryFunction} is out of range.");

		var typeIds = new HashSet<ulong>();
		foreach (var type in module.TypeMetadata) {
			if (type.Id == 0 || !typeIds.Add(type.Id))
				throw new InvalidOperationException($"Low IR reflection type '{type.Name}' has an invalid/duplicate id 0x{type.Id:x16}.");
			if (string.IsNullOrWhiteSpace(type.Name) || type.Size < 0)
				throw new InvalidOperationException("Low IR reflection type metadata contains an invalid name/size.");
			var memberIds = new HashSet<ulong>();
			foreach (var member in type.Members)
				if (member.Id == 0 || !memberIds.Add(member.Id))
					throw new InvalidOperationException($"Low IR reflection type '{type.Name}' has an invalid/duplicate member id 0x{member.Id:x16}.");
		}
	}

	private static void VerifyFunction(CyberLowModule module, int functionIndex, CyberLowFunction function) {
		if (string.IsNullOrWhiteSpace(function.Name))
			throw new InvalidOperationException($"Low IR function {functionIndex} has an empty name.");
		VerifyPlacement(function.NativePlacement, function.Name, allowThreadLocal: false);

		if (function.ValueTypes.Length < function.ParameterTypes.Length)
			throw new InvalidOperationException($"Low IR function '{function.Name}' has fewer values than parameters.");

		for (var i = 0; i < function.ParameterTypes.Length; i++) {
			if (function.ParameterTypes[i] == CyberLowType.Void)
				throw new InvalidOperationException($"Low IR function '{function.Name}' parameter {i} is void.");
			if (function.ValueTypes[i] != function.ParameterTypes[i])
				throw new InvalidOperationException($"Low IR function '{function.Name}' parameter/value type mismatch at {i}.");
		}

		for (var pc = 0; pc < function.Code.Length; pc++)
			VerifyInstruction(module, function, pc, function.Code[pc]);

		VerifyDataFlow(function);
	}

	private static void VerifyInstruction(CyberLowModule module, CyberLowFunction function, int pc,
		CyberLowInstruction i) {
		CyberLowType Value(int id) {
			if ((uint)id >= (uint)function.ValueTypes.Length)
				throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} references invalid value {id}.");
			var type = function.ValueTypes[id];
			if (type == CyberLowType.Void)
				throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} references void value {id}.");
			return type;
		}

		void Same(int a, int b) {
			var ta = Value(a);
			var tb = Value(b);
			if (ta != tb)
				throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} type mismatch: value {a}={ta}, value {b}={tb}.");
		}

		void Target(int target) {
			if ((uint)target >= (uint)function.Code.Length)
				throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} has invalid branch target {target}.");
		}

		switch (i.Op) {
			case CyberLowOp.Nop:
				break;

			case CyberLowOp.Const:
				if ((uint)i.B >= (uint)module.Constants.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} references invalid constant {i.B}.");
				if (Value(i.A) != module.Constants[i.B].Type)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} constant destination type mismatch.");
				break;

			case CyberLowOp.GlobalAddress:
				if (Value(i.A) != CyberLowType.Ptr || (uint)i.B >= (uint)module.Globals.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} has invalid global address {i.B}.");
				break;

			case CyberLowOp.Move:
				Same(i.A, i.B);
				break;

			case CyberLowOp.Add:
			case CyberLowOp.Sub:
			case CyberLowOp.Mul:
			case CyberLowOp.Div:
			case CyberLowOp.Rem:
			{
				Same(i.A, i.B);
				Same(i.B, i.C);
				var type = Value(i.A);
				if (!IsNumeric(type))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} {i.Op} requires an integer or floating-point type, got {type}.");
				break;
			}

			case CyberLowOp.BitAnd:
			case CyberLowOp.BitOr:
			case CyberLowOp.BitXor:
			{
				Same(i.A, i.B);
				Same(i.B, i.C);
				var type = Value(i.A);
				if (!IsInteger(type) && type != CyberLowType.Bool)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} {i.Op} requires an integer/bool type, got {type}.");
				break;
			}

			case CyberLowOp.Shl:
			case CyberLowOp.Shr:
				Same(i.A, i.B);
				Same(i.B, i.C);
				if (!IsInteger(Value(i.A)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} {i.Op} requires integer operands.");
				break;

			case CyberLowOp.Neg:
				Same(i.A, i.B);
				if (!IsSignedInteger(Value(i.A)) && !IsFloat(Value(i.A)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} negation requires a signed integer or floating-point type.");
				break;

			case CyberLowOp.CmpEq:
			case CyberLowOp.CmpNe:
			{
				if (Value(i.A) != CyberLowType.Bool)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} comparison destination must be bool.");
				Same(i.B, i.C);
				var type = Value(i.B);
				if (!IsNumeric(type) && type is not (CyberLowType.Bool or CyberLowType.Ptr))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} equality comparison cannot operate on {type}.");
				break;
			}

			case CyberLowOp.CmpLt:
			case CyberLowOp.CmpLe:
			case CyberLowOp.CmpGt:
			case CyberLowOp.CmpGe:
				if (Value(i.A) != CyberLowType.Bool)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} comparison destination must be bool.");
				Same(i.B, i.C);
				if (!IsNumeric(Value(i.B)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} ordered comparison requires numeric operands.");
				break;

			case CyberLowOp.Convert:
			{
				var destination = Value(i.A);
				var source = Value(i.B);
				if (!CanConvert(source, destination))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} cannot convert {source} to {destination}.");
				break;
			}

			case CyberLowOp.Jump:
				Target(i.A);
				break;

			case CyberLowOp.Branch:
				if (Value(i.A) != CyberLowType.Bool)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} branch condition must be bool.");
				Target(i.B);
				Target(i.C);
				break;

			case CyberLowOp.Call:
			{
				if ((uint)i.B >= (uint)module.Functions.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} references invalid function {i.B}.");
				var callee = module.Functions[i.B];
				if (i.D != callee.ParameterTypes.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} call argument count mismatch.");
				if (i.C < 0 || i.C + i.D > function.ValueTypes.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} call argument range is invalid.");
				for (var n = 0; n < i.D; n++) {
					if (Value(i.C + n) != callee.ParameterTypes[n])
						throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} argument {n} type mismatch.");
				}
				if (callee.ReturnType == CyberLowType.Void) {
					if (i.A != -1)
						throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} void call must have destination -1.");
				} else if (Value(i.A) != callee.ReturnType) {
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} call destination type mismatch.");
				}
				break;
			}

			case CyberLowOp.CallHost:
			{
				if ((uint)i.B >= (uint)module.HostImports.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} references invalid host import {i.B}.");
				var import = module.HostImports[i.B];
				if (i.D != import.ParameterTypes.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} host call argument count mismatch.");
				if (i.C < 0 || i.C + i.D > function.ValueTypes.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} host call argument range is invalid.");
				for (var n = 0; n < i.D; n++) {
					if (Value(i.C + n) != import.ParameterTypes[n])
						throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} host argument {n} type mismatch.");
				}
				if (import.ReturnType == CyberLowType.Void) {
					if (i.A != -1)
						throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} void host call must have destination -1.");
				} else if (Value(i.A) != import.ReturnType) {
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} host call destination type mismatch.");
				}
				break;
			}

			case CyberLowOp.CallIndirect:
			{
				if (Value(i.B) != CyberLowType.Ptr)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} indirect call target must be ptr.");
				if (i.D < 0 || i.C < 0 || i.C + i.D > function.ValueTypes.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} indirect call argument range is invalid.");
				for (var n = 0; n < i.D; n++) Value(i.C + n);
				if (i.A >= 0) Value(i.A);
				break;
			}

			case CyberLowOp.FunctionAddress:
				if (Value(i.A) != CyberLowType.Ptr)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} function-address destination must be ptr.");
				if ((uint)i.B >= (uint)module.Functions.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} function-address references invalid function {i.B}.");
				break;

			case CyberLowOp.Return:
				if (function.ReturnType == CyberLowType.Void) {
					if (i.A != -1)
						throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} void return must use -1.");
				} else if (Value(i.A) != function.ReturnType) {
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} return type mismatch.");
				}
				break;

			case CyberLowOp.Alloc:
			case CyberLowOp.ManagedAlloc:
			case CyberLowOp.StackAlloc:
				if (Value(i.A) != CyberLowType.Ptr || !IsInteger(Value(i.B)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid {i.Op} operands.");
				break;

			case CyberLowOp.Free:
				if (Value(i.A) != CyberLowType.Ptr)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} free requires ptr.");
				break;

			case CyberLowOp.PtrAdd:
				if (Value(i.A) != CyberLowType.Ptr || Value(i.B) != CyberLowType.Ptr || !IsInteger(Value(i.C)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid ptradd operands.");
				break;

			case CyberLowOp.Load:
				Value(i.A);
				if (Value(i.B) != CyberLowType.Ptr)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} load address must be ptr.");
				break;

			case CyberLowOp.VolatileLoad:
			case CyberLowOp.AtomicLoad:
				if (Value(i.B) != CyberLowType.Ptr || !IsMemoryScalar(Value(i.A)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid {i.Op} operands.");
				if (i.Op == CyberLowOp.AtomicLoad && (!IsAtomicInteger(Value(i.A)) || i.D is not (0 or 1 or 4)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid atomic load type/order.");
				break;

			case CyberLowOp.VolatileStore:
			case CyberLowOp.AtomicStore:
				if (Value(i.A) != CyberLowType.Ptr || !IsMemoryScalar(Value(i.B)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid {i.Op} operands.");
				if (i.Op == CyberLowOp.AtomicStore && (!IsAtomicInteger(Value(i.B)) || i.D is not (0 or 2 or 4)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid atomic store type/order.");
				break;

			case CyberLowOp.AtomicExchange:
			case CyberLowOp.AtomicFetchAdd:
			case CyberLowOp.AtomicFetchSub:
			case CyberLowOp.AtomicFetchAnd:
			case CyberLowOp.AtomicFetchOr:
			case CyberLowOp.AtomicFetchXor:
				if (Value(i.B) != CyberLowType.Ptr || !IsAtomicInteger(Value(i.A)) || Value(i.A) != Value(i.C) ||
					i.D is < 0 or > 4
					|| (i.Op != CyberLowOp.AtomicExchange && Value(i.A) == CyberLowType.Ptr))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid {i.Op} type/order.");
				break;

			case CyberLowOp.AtomicCompareExchange:
				if (Value(i.B) != CyberLowType.Ptr || !IsAtomicInteger(Value(i.A)) || Value(i.A) != Value(i.C) ||
					Value(i.C) != Value(i.D)
					|| !IsValidCompareExchangeOrders(DecodeCompareExchangeOrders(i).Success, DecodeCompareExchangeOrders(i).Failure))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid atomic compare-exchange operands/order.");
				break;

			case CyberLowOp.AtomicFence:
				if (i.D is < 1 or > 4)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} fence requires acquire/release/acq_rel/seq_cst.");
				break;

			case CyberLowOp.Store:
				if (Value(i.A) != CyberLowType.Ptr)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} store address must be ptr.");
				Value(i.B);
				break;

			case CyberLowOp.MemCopy:
				if (Value(i.A) != CyberLowType.Ptr || Value(i.B) != CyberLowType.Ptr || !IsInteger(Value(i.C)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid memcopy operands.");
				break;

			case CyberLowOp.MemSet:
				if (Value(i.A) != CyberLowType.Ptr || !IsInteger(Value(i.B)) || !IsInteger(Value(i.C)))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} invalid memset operands.");
				break;

			case CyberLowOp.StringLiteral:
				if (Value(i.A) != CyberLowType.Ptr || (uint)i.B >= (uint)module.Strings.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} string literal operands are invalid.");
				break;

			case CyberLowOp.CStringLiteral:
				if (Value(i.A) != CyberLowType.Ptr || (uint)i.B >= (uint)module.Strings.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} C string literal operands are invalid.");
				break;

			case CyberLowOp.Trap:
				if ((uint)i.A >= (uint)module.Strings.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} trap string {i.A} is invalid.");
				break;

			case CyberLowOp.InlineAsm:
			{
				if ((uint)i.A >= (uint)function.InlineAssembly.Length)
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} references invalid inline asm descriptor {i.A}.");
				var asm = function.InlineAssembly[i.A];
				if (string.IsNullOrWhiteSpace(asm.Template))
					throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} inline asm template is empty.");
				foreach (var operand in asm.Operands) {
					if (operand.Direction is CyberLowAsmOperandDirection.In or CyberLowAsmOperandDirection.InOut) {
						if (operand.InputValueId < 0 || Value(operand.InputValueId) != operand.Type)
							throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} inline asm input '{operand.Placeholder}' has an invalid value/type.");
					}
					if (operand.Direction is CyberLowAsmOperandDirection.Out or CyberLowAsmOperandDirection.InOut) {
						if (operand.OutputValueId < 0 || Value(operand.OutputValueId) != operand.Type)
							throw new InvalidOperationException($"Low IR {function.Name}:pc{pc} inline asm output '{operand.Placeholder}' has an invalid value/type.");
					}
				}
				break;
			}

			default:
				throw new InvalidOperationException($"Unknown Low IR opcode {i.Op}.");
		}
	}

	private static void VerifyDataFlow(CyberLowFunction function) {
		if (function.Code.Length == 0) return;
		var cfg = CyberLowControlFlowGraph.Build(function);
		var valueCount = function.ValueTypes.Length;
		var initiallyAssigned = new bool[valueCount];
		for (var i = 0; i < function.ParameterTypes.Length; i++) initiallyAssigned[i] = true;

		var blockDefinitions = new bool[cfg.Blocks.Length][];
		for (var block = 0; block < cfg.Blocks.Length; block++) {
			blockDefinitions[block] = new bool[valueCount];
			for (var pc = cfg.Blocks[block].Start; pc < cfg.Blocks[block].EndExclusive; pc++)
				foreach (var destination in Destinations(function, function.Code[pc]))
					if (destination >= 0) blockDefinitions[block][destination] = true;
		}

		var input = new bool[cfg.Blocks.Length][];
		var output = new bool[cfg.Blocks.Length][];
		for (var block = 0; block < cfg.Blocks.Length; block++) {
			input[block] = new bool[valueCount];
			output[block] = new bool[valueCount];
			if (!cfg.Reachable[block]) continue;
			if (block == 0)
				Array.Copy(initiallyAssigned, input[block], valueCount);
			else
				Array.Fill(input[block], true); // top element for intersection-based definite assignment.
			Array.Copy(input[block], output[block], valueCount);
			OrInto(output[block], blockDefinitions[block]);
		}

		var changed = true;
		while (changed) {
			changed = false;
			for (var block = 0; block < cfg.Blocks.Length; block++) {
				if (!cfg.Reachable[block]) continue;
				var nextIn = new bool[valueCount];
				if (block == 0) {
					Array.Copy(initiallyAssigned, nextIn, valueCount);
				} else {
					var predecessors = cfg.Blocks[block].Predecessors.Where(p => cfg.Reachable[p]).ToArray();
					if (predecessors.Length == 0) {
						Array.Copy(initiallyAssigned, nextIn, valueCount);
					} else {
						Array.Copy(output[predecessors[0]], nextIn, valueCount);
						for (var n = 1; n < predecessors.Length; n++)
							AndInto(nextIn, output[predecessors[n]]);
					}
				}

				var nextOut = (bool[])nextIn.Clone();
				OrInto(nextOut, blockDefinitions[block]);
				if (!nextIn.AsSpan().SequenceEqual(input[block]) || !nextOut.AsSpan().SequenceEqual(output[block])) {
					input[block] = nextIn;
					output[block] = nextOut;
					changed = true;
				}
			}
		}

		for (var block = 0; block < cfg.Blocks.Length; block++) {
			if (!cfg.Reachable[block]) continue;
			var assigned = (bool[])input[block].Clone();
			for (var pc = cfg.Blocks[block].Start; pc < cfg.Blocks[block].EndExclusive; pc++) {
				var instruction = function.Code[pc];
				foreach (var use in Uses(function, instruction))
					if (use >= 0 && !assigned[use])
						throw new InvalidOperationException(DescribeUndefinedValue(
							function, cfg, pc, block, use, output));
				foreach (var destination in Destinations(function, instruction))
					if (destination >= 0) assigned[destination] = true;
			}
		}

		static void OrInto(bool[] target, bool[] source) {
			for (var i = 0; i < target.Length; i++) target[i] |= source[i];
		}
		static void AndInto(bool[] target, bool[] source) {
			for (var i = 0; i < target.Length; i++) target[i] &= source[i];
		}
	}

	// Keep the verifier strict: diagnosing an undefined register must never repair it
	// with an invented zero or silently discard the failing control-flow edge.
	// Diagnostic details make it possible to fix the lowering path at its origin.
	private static string DescribeUndefinedValue(
		CyberLowFunction function, CyberLowControlFlowGraph cfg,
		int pc, int blockIndex, int valueId, bool[][] exitDefinitions) {
		var block = cfg.Blocks[blockIndex];
		var instruction = function.Code[pc];
		var message = new System.Text.StringBuilder();
		message.Append(CultureInfo.InvariantCulture,
			$"Low IR {function.Name}:pc{pc} uses value {valueId} ({function.ValueTypes[valueId]}) before it is definitely defined on every incoming path.");
		message.Append(CultureInfo.InvariantCulture,
			$" Instruction: {instruction}; block B{blockIndex} [pc{block.Start}..pc{block.EndExclusive - 1}].");
		var predecessors = block.Predecessors.Where(index => cfg.Reachable[index]).ToArray();
		message.Append(" Reachable predecessors: ");
		message.Append(predecessors.Length == 0 ? "<entry>" :
			string.Join(", ", predecessors.Select(index =>
				$"B{index}={(exitDefinitions[index][valueId] ? "defined" : "UNDEFINED")}")));
		message.Append('.');

		var definitions = Enumerable.Range(0, function.Code.Length)
			.Where(index => Destinations(function, function.Code[index]).Contains(valueId))
			.ToArray();
		message.Append(" Definition sites: ");
		message.Append(definitions.Length == 0
			? (valueId < function.ParameterTypes.Length ? "parameter" : "none")
			: string.Join("; ", definitions.Take(12).Select(index =>
				$"pc{index}/B{cfg.BlockByInstruction[index]}: {function.Code[index]}")));
		if (definitions.Length > 12) message.Append(CultureInfo.InvariantCulture, $"; ... ({definitions.Length} total)");
		message.Append('.');

		message.Append(" Nearby IR: ");
		var from = Math.Max(block.Start, pc - 6);
		var to = Math.Min(block.EndExclusive, pc + 3);
		for (var index = from; index < to; index++)
			message.Append(CultureInfo.InvariantCulture, $"pc{index}: {function.Code[index]}{(index == pc ? " [FAILED]" : "")}; ");

		var source = function.DebugInfo;
		if (source is not null) {
			var sequence = source.SequencePoints.LastOrDefault(point => point.Pc <= pc);
			if (sequence is not null)
				message.Append(CultureInfo.InvariantCulture, $" Source: {source.SourcePath}, span {sequence.SourceStart}..{sequence.SourceStart + sequence.SourceLength}.");
		}
		return message.ToString();
	}

	private static IEnumerable<int> Destinations(CyberLowFunction function, CyberLowInstruction instruction) {
		switch (instruction.Op) {
			case CyberLowOp.Const:
			case CyberLowOp.Move:
			case CyberLowOp.Add:
			case CyberLowOp.Sub:
			case CyberLowOp.Mul:
			case CyberLowOp.Div:
			case CyberLowOp.Rem:
			case CyberLowOp.Neg:
			case CyberLowOp.BitAnd:
			case CyberLowOp.BitOr:
			case CyberLowOp.BitXor:
			case CyberLowOp.Shl:
			case CyberLowOp.Shr:
			case CyberLowOp.CmpEq:
			case CyberLowOp.CmpNe:
			case CyberLowOp.CmpLt:
			case CyberLowOp.CmpLe:
			case CyberLowOp.CmpGt:
			case CyberLowOp.CmpGe:
			case CyberLowOp.Convert:
			case CyberLowOp.Alloc:
			case CyberLowOp.ManagedAlloc:
			case CyberLowOp.StackAlloc:
			case CyberLowOp.StringLiteral:
			case CyberLowOp.CStringLiteral:
			case CyberLowOp.FunctionAddress:
			case CyberLowOp.GlobalAddress:
			case CyberLowOp.PtrAdd:
			case CyberLowOp.Load:
			case CyberLowOp.VolatileLoad:
			case CyberLowOp.AtomicLoad:
			case CyberLowOp.AtomicExchange:
			case CyberLowOp.AtomicCompareExchange:
			case CyberLowOp.AtomicFetchAdd:
			case CyberLowOp.AtomicFetchSub:
			case CyberLowOp.AtomicFetchAnd:
			case CyberLowOp.AtomicFetchOr:
			case CyberLowOp.AtomicFetchXor:
				yield return instruction.A;
				break;
			case CyberLowOp.Call when instruction.A >= 0:
			case CyberLowOp.CallHost when instruction.A >= 0:
			case CyberLowOp.CallIndirect when instruction.A >= 0:
				yield return instruction.A;
				break;
			case CyberLowOp.InlineAsm:
				if ((uint)instruction.A >= (uint)function.InlineAssembly.Length) yield break;
				foreach (var operand in function.InlineAssembly[instruction.A].Operands)
					if (operand.Direction is CyberLowAsmOperandDirection.Out or CyberLowAsmOperandDirection.InOut)
						yield return operand.OutputValueId;
				break;
		}
	}

	private static IEnumerable<int> Uses(CyberLowFunction function, CyberLowInstruction instruction) {
		switch (instruction.Op) {
			case CyberLowOp.Move:
			case CyberLowOp.Neg:
			case CyberLowOp.Convert:
				yield return instruction.B;
				break;
			case CyberLowOp.Add:
			case CyberLowOp.Sub:
			case CyberLowOp.Mul:
			case CyberLowOp.Div:
			case CyberLowOp.Rem:
			case CyberLowOp.BitAnd:
			case CyberLowOp.BitOr:
			case CyberLowOp.BitXor:
			case CyberLowOp.Shl:
			case CyberLowOp.Shr:
			case CyberLowOp.CmpEq:
			case CyberLowOp.CmpNe:
			case CyberLowOp.CmpLt:
			case CyberLowOp.CmpLe:
			case CyberLowOp.CmpGt:
			case CyberLowOp.CmpGe:
				yield return instruction.B;
				yield return instruction.C;
				break;
			case CyberLowOp.Branch:
				yield return instruction.A;
				break;
			case CyberLowOp.Call:
			case CyberLowOp.CallHost:
				for (var i = 0; i < instruction.D; i++) yield return instruction.C + i;
				break;
			case CyberLowOp.CallIndirect:
				yield return instruction.B;
				for (var i = 0; i < instruction.D; i++) yield return instruction.C + i;
				break;
			case CyberLowOp.Return when instruction.A >= 0:
				yield return instruction.A;
				break;
			case CyberLowOp.Alloc:
			case CyberLowOp.ManagedAlloc:
			case CyberLowOp.StackAlloc:
				yield return instruction.B;
				break;
			case CyberLowOp.Free:
				yield return instruction.A;
				break;
			case CyberLowOp.PtrAdd:
				yield return instruction.B;
				yield return instruction.C;
				break;
			case CyberLowOp.Load:
			case CyberLowOp.VolatileLoad:
			case CyberLowOp.AtomicLoad:
				yield return instruction.B;
				break;
			case CyberLowOp.AtomicExchange:
			case CyberLowOp.AtomicFetchAdd:
			case CyberLowOp.AtomicFetchSub:
			case CyberLowOp.AtomicFetchAnd:
			case CyberLowOp.AtomicFetchOr:
			case CyberLowOp.AtomicFetchXor:
				yield return instruction.B;
				yield return instruction.C;
				break;
			case CyberLowOp.AtomicCompareExchange:
				yield return instruction.B;
				yield return instruction.C;
				yield return instruction.D;
				break;
			case CyberLowOp.VolatileStore:
			case CyberLowOp.AtomicStore:
			case CyberLowOp.Store:
				yield return instruction.A;
				yield return instruction.B;
				break;
			case CyberLowOp.MemCopy:
			case CyberLowOp.MemSet:
				yield return instruction.A;
				yield return instruction.B;
				yield return instruction.C;
				break;
			case CyberLowOp.InlineAsm:
				if ((uint)instruction.A >= (uint)function.InlineAssembly.Length) yield break;
				foreach (var operand in function.InlineAssembly[instruction.A].Operands)
					if (operand.Direction is CyberLowAsmOperandDirection.In or CyberLowAsmOperandDirection.InOut)
						yield return operand.InputValueId;
				break;
		}
	}

	private static bool IsMemoryScalar(CyberLowType type) => type is not CyberLowType.Void;

	private static bool IsAtomicInteger(CyberLowType type) => IsInteger(type) || type == CyberLowType.Ptr;

	private static bool IsInteger(CyberLowType type) => type is
		CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or
		CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or
		CyberLowType.Isize or CyberLowType.Usize;

	private static bool IsSignedInteger(CyberLowType type) => type is
		CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;

	private static bool IsFloat(CyberLowType type) => type is CyberLowType.F32 or CyberLowType.F64;

	private static bool IsNumeric(CyberLowType type) => IsInteger(type) || IsFloat(type);

	private static bool CanConvert(CyberLowType source, CyberLowType destination) =>
		source == destination ||
		(IsNumeric(source) && IsNumeric(destination)) ||
		(source == CyberLowType.Ptr && IsInteger(destination)) ||
		(IsInteger(source) && destination == CyberLowType.Ptr);
}
