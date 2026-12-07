using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;
using Lumine;

namespace Cyber.Compiler.Backends.Lumine;

/// <summary>
/// Low IR -> Lumine bytecode backend. The Cyber frontend/lowering is shared with
/// native backends; Lumine is only one execution target.
/// </summary>
public static class LumineBackend {
	public static LumineAssembly Emit(CyberProject project, CyberLowModule module) {
		var usesManagedHeap = module.Functions.Any(function => function.Code.Any(instruction => instruction.Op == CyberLowOp.ManagedAlloc));
		var abi = new LumineAbiDescriptor(
			8,
			LEndian.Little,
			1,
			project.StringDefinition.AbiName,
			usesManagedHeap ? "lumine.conservative_marksweep.v1" : "none.v1",
			"tagged_result.v1",
			"lumine.v1");

		var functions = new LFunction[module.Functions.Length];
		for (var i = 0; i < functions.Length; i++)
			functions[i] = EmitFunction(module.Functions[i]);
		var requiredCapabilities = LumineCapability.None;
		foreach (var import in module.HostImports)
			requiredCapabilities |= LumineSecurityPolicy.RequiredCapabilityForHostImport(import.Name);

		return new LumineAssembly(module.Name) {
			Kind = project.OutputType == CyberOutputType.Executable
				? LumineAssemblyKind.Executable
				: LumineAssemblyKind.Library,
			Abi = abi,
			RequiredCapabilities = requiredCapabilities,
			Constants = module.Constants.Select(ToValue).ToArray(),
			Strings = module.Strings,
			HostImports = module.HostImports.Select(i => new LHostImport(i.Name, ToType(i.ReturnType),
				i.ParameterTypes.Select(ToType).ToArray())).ToArray(),
			Functions = functions,
			Globals = module.Globals.Select(g => new LumineGlobal(g.Name, ToValue(g.InitialValue), g.Mutable,
				g.StorageBytes, g.InitialBytes, g.StorageAlignment)).ToArray(),
			Types = module.TypeMetadata.Select(type => new LumineTypeDescriptor(
				type.Id,
				type.Name,
				type.Kind,
				type.Members.Select(member => new LumineMemberDescriptor(
					member.Id, member.Name, member.Kind, member.Signature, member.IsPublic, member.Offset, member.Attributes)).ToArray(),
				type.Size,
				type.BaseTypeId,
				type.IsManaged,
				type.Attributes)).ToArray(),
			EntryFunction = module.EntryFunction
		};
	}

	private static LFunction EmitFunction(CyberLowFunction function) => new(
		function.Name,
		ToType(function.ReturnType),
		function.ParameterTypes.Select(ToType).ToArray(),
		function.ValueTypes.Select(ToType).ToArray(),
		function.Code.Select(ToInstruction).ToArray(),
		function.IsExported,
		function.ExecutionHint switch {
			CyberLowExecutionHint.PreferJit => LumineFunctionExecutionHint.PreferJit,
			CyberLowExecutionHint.NoRuntimeJit => LumineFunctionExecutionHint.NoRuntimeJit,
			_ => LumineFunctionExecutionHint.Default
		});

	private static Instruction ToInstruction(CyberLowInstruction instruction) {
		var op = instruction.Op switch {
			CyberLowOp.Nop => OpCode.Nop,
			CyberLowOp.Const => OpCode.Const,
			CyberLowOp.Move => OpCode.Move,
			CyberLowOp.Add => OpCode.Add,
			CyberLowOp.Sub => OpCode.Sub,
			CyberLowOp.Mul => OpCode.Mul,
			CyberLowOp.Div => OpCode.Div,
			CyberLowOp.Rem => OpCode.Rem,
			CyberLowOp.Neg => OpCode.Neg,
			CyberLowOp.BitAnd => OpCode.BitAnd,
			CyberLowOp.BitOr => OpCode.BitOr,
			CyberLowOp.BitXor => OpCode.BitXor,
			CyberLowOp.Shl => OpCode.Shl,
			CyberLowOp.Shr => OpCode.Shr,
			CyberLowOp.CmpEq => OpCode.CmpEq,
			CyberLowOp.CmpNe => OpCode.CmpNe,
			CyberLowOp.CmpLt => OpCode.CmpLt,
			CyberLowOp.CmpLe => OpCode.CmpLe,
			CyberLowOp.CmpGt => OpCode.CmpGt,
			CyberLowOp.CmpGe => OpCode.CmpGe,
			CyberLowOp.Convert => OpCode.Convert,
			CyberLowOp.Jump => OpCode.Jump,
			CyberLowOp.Branch => OpCode.Branch,
			CyberLowOp.Call => OpCode.Call,
			CyberLowOp.CallHost => OpCode.CallHost,
			CyberLowOp.Return => OpCode.Return,
			CyberLowOp.Alloc => OpCode.Alloc,
			CyberLowOp.Free => OpCode.Free,
			CyberLowOp.PtrAdd => OpCode.PtrAdd,
			CyberLowOp.Load => OpCode.Load,
			CyberLowOp.Store => OpCode.Store,
			CyberLowOp.MemCopy => OpCode.MemCopy,
			CyberLowOp.MemSet => OpCode.MemSet,
			CyberLowOp.Trap => OpCode.Trap,
			CyberLowOp.StackAlloc => OpCode.StackAlloc,
			CyberLowOp.StringLiteral => OpCode.StringLiteral,
			CyberLowOp.CStringLiteral => OpCode.CStringLiteral,
			CyberLowOp.GlobalAddress => OpCode.GlobalAddress,
			CyberLowOp.ManagedAlloc => OpCode.ManagedAlloc,
			_ => throw new InvalidOperationException($"Low IR opcode {instruction.Op} has no Lumine mapping.")
		};
		return new Instruction(op, instruction.A, instruction.B, instruction.C, instruction.D);
	}

	private static LType ToType(CyberLowType type) => type switch {
		CyberLowType.Void => LType.Void,
		CyberLowType.Bool => LType.Bool,
		CyberLowType.I8 => LType.I8,
		CyberLowType.I16 => LType.I16,
		CyberLowType.I32 => LType.I32,
		CyberLowType.I64 => LType.I64,
		CyberLowType.U8 => LType.U8,
		CyberLowType.U16 => LType.U16,
		CyberLowType.U32 => LType.U32,
		CyberLowType.U64 => LType.U64,
		CyberLowType.F32 => LType.F32,
		CyberLowType.F64 => LType.F64,
		CyberLowType.Isize => LType.Isize,
		CyberLowType.Usize => LType.Usize,
		CyberLowType.Ptr => LType.Ptr,
		_ => throw new InvalidOperationException($"Unknown Low IR type {type}.")
	};

	private static LValue ToValue(CyberLowValue value) => new(ToType(value.Type), value.Bits);
}
