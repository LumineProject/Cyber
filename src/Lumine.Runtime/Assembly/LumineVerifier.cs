namespace Lumine;

/// <summary>Structural verifier run when assemblies are read/written and before execution.</summary>
public static class LumineVerifier {
	public static void Verify(LumineAssembly assembly) {
		var errors = GetErrors(assembly);
		if (errors.Count != 0)
			throw new LumineLoadException($"Invalid Lumine assembly '{assembly.Name}':\n  - {string.Join("\n  - ", errors)}");
	}

	public static IReadOnlyList<string> GetErrors(LumineAssembly assembly) {
		var errors = new List<string>();

		if (assembly.PointerSize is not (4 or 8)) errors.Add($"pointer size must be 4 or 8, got {assembly.PointerSize}");
		if (!Enum.IsDefined(typeof(LEndian),
			assembly.Abi.Endian)) errors.Add($"invalid endian value {assembly.Abi.Endian}");
		if (assembly.Abi.LayoutVersion == 0) errors.Add("layout version cannot be zero");
		if (string.IsNullOrWhiteSpace(assembly.Abi.StringAbi)) errors.Add("String ABI cannot be empty");
		if (string.IsNullOrWhiteSpace(assembly.Abi.GcAbi)) errors.Add("GC ABI cannot be empty");
		if (string.IsNullOrWhiteSpace(assembly.Abi.ErrorAbi)) errors.Add("error ABI cannot be empty");
		if (string.IsNullOrWhiteSpace(assembly.Abi.CallingConvention)) errors.Add("calling convention cannot be empty");
		if (assembly.Kind == LumineAssemblyKind.Executable) {
			if (!IsIndex(assembly.EntryFunction,
				assembly.Functions.Length)) errors.Add("executable has an invalid entry function");
		} else if (assembly.EntryFunction != LumineAssembly.NoEntryPoint) {
			errors.Add("library must not have an entry function");
		}

		foreach (var group in assembly.References.GroupBy(r => r.Name,
			StringComparer.Ordinal).Where(g => g.Count() > 1))
			errors.Add($"duplicate assembly reference '{group.Key}'");

		var references = assembly.References.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
		foreach (var import in assembly.FunctionImports)
			if (!references.Contains(import.AssemblyName))
				errors.Add($"function import '{import.AssemblyName}::{import.FunctionName}' has no matching assembly reference");

		var globalNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var global in assembly.Globals) {
			if (string.IsNullOrWhiteSpace(global.Name) || !globalNames.Add(global.Name))
				errors.Add($"invalid/duplicate module global name '{global.Name}'");
			if (global.StorageAlignment < 0 || global.StorageAlignment > 1048576 ||
				(global.StorageAlignment != 0 && (global.StorageAlignment & (global.StorageAlignment - 1)) != 0))
				errors.Add($"global '{global.Name}' has invalid aggregate storage alignment");
			if (global.StorageBytes < 0 || global.StorageBytes > 64 * 1024 * 1024)
				errors.Add($"global '{global.Name}' has invalid aggregate storage size");
			else if (global.StorageBytes == 0) {
				if (global.InitialValue.Type is LType.Void or LType.Ptr || global.InitialBytes is { Length: > 0 })
					errors.Add($"global '{global.Name}' requires a scalar non-pointer initial value");
			} else if (global.InitialValue.Type != LType.Ptr ||
					 (global.InitialBytes is { } data && data.Length != global.StorageBytes))
				errors.Add($"global '{global.Name}' has invalid aggregate initialization bytes");
		}

		for (var fi = 0; fi < assembly.Functions.Length; fi++)
			VerifyFunction(assembly, fi, errors);

		var typeIds = new HashSet<ulong>();
		var typeNames = new HashSet<string>(StringComparer.Ordinal);
		foreach (var type in assembly.Types) {
			if (type.Id == 0) errors.Add($"reflection type '{type.Name}' has zero id");
			if (string.IsNullOrWhiteSpace(type.Name)) errors.Add("reflection type has an empty name");
			if (!typeIds.Add(type.Id)) errors.Add($"duplicate reflection type id 0x{type.Id:x16}");
			if (!typeNames.Add(type.Name)) errors.Add($"duplicate reflection type name '{type.Name}'");
			if (type.Size < 0) errors.Add($"reflection type '{type.Name}' has negative size {type.Size}");
			var memberIds = new HashSet<ulong>();
			foreach (var member in type.Members) {
				if (member.Id == 0) errors.Add($"reflection member '{type.Name}.{member.Name}' has zero id");
				if (!memberIds.Add(member.Id)) errors.Add($"reflection type '{type.Name}' has duplicate member id 0x{member.Id:x16}");
				if (string.IsNullOrWhiteSpace(member.Name)) errors.Add($"reflection type '{type.Name}' contains an empty member name");
			}
		}

		return errors;
	}

	private static void VerifyFunction(LumineAssembly assembly, int functionIndex, List<string> errors) {
		var function = assembly.Functions[functionIndex];
		var prefix = $"function #{functionIndex} '{function.Name}'";

		if (function.RegisterTypes.Length < function.ParameterTypes.Length) {
			errors.Add($"{prefix}: register file is smaller than parameter list");
			return;
		}

		for (var i = 0; i < function.ParameterTypes.Length; i++)
			if (function.RegisterTypes[i] != function.ParameterTypes[i])
				errors.Add($"{prefix}: parameter {i} does not match register r{i}");

		for (var pc = 0; pc < function.Code.Length; pc++) {
			var ins = function.Code[pc];
			var at = $"{prefix}, pc {pc} ({ins.Op})";
			switch (ins.Op) {
				case OpCode.Nop:
					break;

				case OpCode.GlobalAddress:
					Reg(ins.A);
					Index(ins.B, assembly.Globals.Length, "global");
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr)
						errors.Add($"{at}: global address destination must be ptr");
					break;

				case OpCode.Const:
					Reg(ins.A);
					Index(ins.B, assembly.Constants.Length, "constant");
					if (RegOk(ins.A) && IsIndex(ins.B, assembly.Constants.Length) &&
						function.RegisterTypes[ins.A] != assembly.Constants[ins.B].Type)
						errors.Add($"{at}: constant type {assembly.Constants[ins.B].Type} does not match r{ins.A}:{function.RegisterTypes[ins.A]}");
					break;

				case OpCode.Move:
					Reg(ins.A);
					Reg(ins.B);
					SameType(ins.A, ins.B);
					break;

				case OpCode.Add:
				case OpCode.Sub:
				case OpCode.Mul:
				case OpCode.Div:
				case OpCode.Rem:
				case OpCode.BitAnd:
				case OpCode.BitOr:
				case OpCode.BitXor:
				case OpCode.Shl:
				case OpCode.Shr:
					Reg(ins.A);
					Reg(ins.B);
					Reg(ins.C);
					SameType(ins.A, ins.B);
					SameType(ins.A, ins.C);
					break;

				case OpCode.Neg:
				case OpCode.Convert:
					Reg(ins.A);
					Reg(ins.B);
					break;

				case OpCode.CmpEq:
				case OpCode.CmpNe:
				case OpCode.CmpLt:
				case OpCode.CmpLe:
				case OpCode.CmpGt:
				case OpCode.CmpGe:
					Reg(ins.A);
					Reg(ins.B);
					Reg(ins.C);
					SameType(ins.B, ins.C);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Bool)
						errors.Add($"{at}: comparison destination r{ins.A} must be bool");
					break;

				case OpCode.Jump:
					Pc(ins.A);
					break;

				case OpCode.Branch:
					Reg(ins.A);
					Pc(ins.B);
					Pc(ins.C);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Bool)
						errors.Add($"{at}: branch condition r{ins.A} must be bool");
					break;

				case OpCode.Call:
					if (Index(ins.B, assembly.Functions.Length, "function"))
						VerifyCall(assembly.Functions[ins.B].ReturnType, assembly.Functions[ins.B].ParameterTypes,
							ins.A, ins.C, ins.D);
					break;

				case OpCode.CallExternal:
					if (Index(ins.B, assembly.FunctionImports.Length, "function import")) {
						var import = assembly.FunctionImports[ins.B];
						VerifyCall(import.ReturnType, import.ParameterTypes, ins.A, ins.C, ins.D);
					}
					break;

				case OpCode.CallHost:
					if (Index(ins.B, assembly.HostImports.Length, "host import")) {
						var import = assembly.HostImports[ins.B];
						VerifyCall(import.ReturnType, import.ParameterTypes, ins.A, ins.C, ins.D);
					}
					break;

				case OpCode.Return:
					if (function.ReturnType == LType.Void) {
						if (ins.A != -1) errors.Add($"{at}: void return must use source -1");
					} else {
						Reg(ins.A);
						if (RegOk(ins.A) && function.RegisterTypes[ins.A] != function.ReturnType)
							errors.Add($"{at}: return register type does not match {function.ReturnType}");
					}
					break;

				case OpCode.Alloc:
				case OpCode.ManagedAlloc:
				case OpCode.StackAlloc:
					Reg(ins.A);
					Reg(ins.B);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: {ins.Op} destination must be ptr");
					break;

				case OpCode.Free:
					Reg(ins.A);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: Free operand must be ptr");
					break;

				case OpCode.PtrAdd:
					Reg(ins.A);
					Reg(ins.B);
					Reg(ins.C);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: PtrAdd destination must be ptr");
					if (RegOk(ins.B) && function.RegisterTypes[ins.B] != LType.Ptr) errors.Add($"{at}: PtrAdd base must be ptr");
					break;

				case OpCode.Load:
					Reg(ins.A);
					Reg(ins.B);
					if (RegOk(ins.B) && function.RegisterTypes[ins.B] != LType.Ptr) errors.Add($"{at}: Load address must be ptr");
					break;

				case OpCode.Store:
					Reg(ins.A);
					Reg(ins.B);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: Store address must be ptr");
					break;

				case OpCode.MemCopy:
					Reg(ins.A);
					Reg(ins.B);
					Reg(ins.C);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: MemCopy destination must be ptr");
					if (RegOk(ins.B) && function.RegisterTypes[ins.B] != LType.Ptr) errors.Add($"{at}: MemCopy source must be ptr");
					if (RegOk(ins.C) && !IsIntegerRegisterType(function.RegisterTypes[ins.C])) errors.Add($"{at}: MemCopy length must be an integer");
					break;

				case OpCode.MemSet:
					Reg(ins.A);
					Reg(ins.B);
					Reg(ins.C);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: MemSet destination must be ptr");
					if (RegOk(ins.B) && !IsIntegerRegisterType(function.RegisterTypes[ins.B])) errors.Add($"{at}: MemSet fill byte must be an integer");
					if (RegOk(ins.C) && !IsIntegerRegisterType(function.RegisterTypes[ins.C])) errors.Add($"{at}: MemSet length must be an integer");
					break;

				case OpCode.StringLiteral:
					Reg(ins.A);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: StringLiteral destination must be ptr");
					Index(ins.B, assembly.Strings.Length, "string literal");
					break;

				case OpCode.CStringLiteral:
					Reg(ins.A);
					if (RegOk(ins.A) && function.RegisterTypes[ins.A] != LType.Ptr) errors.Add($"{at}: CStringLiteral destination must be ptr");
					Index(ins.B, assembly.Strings.Length, "C string literal");
					break;

				case OpCode.Trap:
					Index(ins.A, assembly.Strings.Length, "string");
					break;

				default:
					errors.Add($"{at}: unknown opcode");
					break;
			}

			bool RegOk(int r) => IsIndex(r, function.RegisterTypes.Length);
			void Reg(int r) {
				if (!RegOk(r)) errors.Add($"{at}: invalid register r{r}");
			}
			bool Index(int index, int count, string what) {
				if (IsIndex(index, count)) return true;
				errors.Add($"{at}: invalid {what} index {index}");
				return false;
			}
			void Pc(int target) {
				if (!IsIndex(target, function.Code.Length)) errors.Add($"{at}: invalid jump target {target}");
			}
			void SameType(int a, int b) {
				if (RegOk(a) && RegOk(b) && function.RegisterTypes[a] != function.RegisterTypes[b])
					errors.Add($"{at}: r{a}:{function.RegisterTypes[a]} and r{b}:{function.RegisterTypes[b]} must have the same type");
			}
			void VerifyCall(LType returnType, IReadOnlyList<LType> parameters, int dst, int firstArg, int argCount) {
				if (argCount != parameters.Count) {
					errors.Add($"{at}: call has {argCount} args but signature expects {parameters.Count}");
					return;
				}
				if (firstArg < 0 || firstArg > function.RegisterTypes.Length - argCount) {
					errors.Add($"{at}: call argument register range is out of bounds");
					return;
				}
				for (var i = 0; i < argCount; i++)
					if (function.RegisterTypes[firstArg + i] != parameters[i])
						errors.Add($"{at}: argument {i} is {function.RegisterTypes[firstArg + i]}, expected {parameters[i]}");

				if (returnType == LType.Void) {
					if (dst != -1) errors.Add($"{at}: void call destination must be -1");
				} else {
					Reg(dst);
					if (RegOk(dst) && function.RegisterTypes[dst] != returnType)
						errors.Add($"{at}: call destination r{dst} is {function.RegisterTypes[dst]}, expected {returnType}");
				}
			}
		}
	}

	private static bool IsIntegerRegisterType(LType type) => type is
		LType.I8 or LType.I16 or LType.I32 or LType.I64 or LType.Isize or
		LType.U8 or LType.U16 or LType.U32 or LType.U64 or LType.Usize;

	private static bool IsIndex(int index, int count) => (uint)index < (uint)count;
}
