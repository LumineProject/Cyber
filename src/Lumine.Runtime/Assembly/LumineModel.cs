namespace Lumine;

public enum LType : byte {
	Void,
	Bool,
	I8, I16, I32, I64,
	U8, U16, U32, U64,
	F32, F64,
	Isize, Usize,
	Ptr
}

public readonly record struct LValue(LType Type, ulong Bits) {
	public static readonly LValue Void = new(LType.Void, 0);

	public static LValue Bool(bool value) => new(LType.Bool, value ? 1UL : 0UL);
	public static LValue I8(sbyte value) => new(LType.I8, unchecked((ulong)(long)value));
	public static LValue I16(short value) => new(LType.I16, unchecked((ulong)(long)value));
	public static LValue I32(int value) => new(LType.I32, unchecked((ulong)(long)value));
	public static LValue I64(long value) => new(LType.I64, unchecked((ulong)value));
	public static LValue U8(byte value) => new(LType.U8, value);
	public static LValue U16(ushort value) => new(LType.U16, value);
	public static LValue U32(uint value) => new(LType.U32, value);
	public static LValue U64(ulong value) => new(LType.U64, value);
	public static LValue Isize(long value) => new(LType.Isize, unchecked((ulong)value));
	public static LValue Usize(ulong value) => new(LType.Usize, value);
	public static LValue F32(float value) => new(LType.F32, BitConverter.SingleToUInt32Bits(value));
	public static LValue F64(double value) => new(LType.F64, unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));
	public static LValue Ptr(ulong address) => new(LType.Ptr, address);

	public bool AsBool() => Type == LType.Bool
		? Bits != 0
		: throw new LumineTrap($"Expected bool, got {Type}.");

	public long AsI64() => Type switch {
		LType.I8 => (sbyte)Bits,
		LType.I16 => (short)Bits,
		LType.I32 => (int)Bits,
		LType.I64 or LType.Isize => unchecked((long)Bits),
		_ => throw new LumineTrap($"Expected signed integer, got {Type}.")
	};

	public ulong AsU64() => Type switch {
		LType.U8 => (byte)Bits,
		LType.U16 => (ushort)Bits,
		LType.U32 => (uint)Bits,
		LType.U64 or LType.Usize => Bits,
		LType.Ptr => Bits,
		_ => throw new LumineTrap($"Expected unsigned integer/pointer, got {Type}.")
	};

	public double AsF64() => Type switch {
		LType.F32 => BitConverter.UInt32BitsToSingle((uint)Bits),
		LType.F64 => BitConverter.Int64BitsToDouble(unchecked((long)Bits)),
		_ => throw new LumineTrap($"Expected float, got {Type}.")
	};

	public override string ToString() => Type switch {
		LType.Void => "void",
		LType.Bool => AsBool() ? "true" : "false",
		LType.I8 or LType.I16 or LType.I32 or LType.I64 or LType.Isize => AsI64().ToString(),
		LType.U8 or LType.U16 or LType.U32 or LType.U64 or LType.Usize => AsU64().ToString(),
		LType.F32 or LType.F64 => AsF64().ToString("R"),
		LType.Ptr => $"0x{Bits:X}",
		_ => $"<{Type}:{Bits}>"
	};
}

public enum OpCode : byte {
	Nop,
	Const,
	Move,

	Add,
	Sub,
	Mul,
	Div,
	Rem,
	Neg,

	BitAnd,
	BitOr,
	BitXor,
	Shl,
	Shr,

	CmpEq,
	CmpNe,
	CmpLt,
	CmpLe,
	CmpGt,
	CmpGe,

	Convert,

	Jump,
	Branch,
	Call,
	CallExternal,
	CallHost,
	Return,

	Alloc,
	Free,
	PtrAdd,
	Load,
	Store,
	MemCopy,

	Trap,

	StackAlloc,

	// Standard Cyber string literal materialized by the runtime. Appended to
	// preserve all existing bytecode opcode values. A=dst ptr, B=string index.
	StringLiteral,

	// NUL-terminated UTF-8 C string literal. A=dst ptr, B=string index.
	CStringLiteral,

	// Non-moving GC-managed allocation. A=dst ptr, B=size register.
	// Appended to preserve existing bytecode opcode values.
	ManagedAlloc,

	// A=destination pointer register, B=module global index (format v1).
	GlobalAddress,

	// A=destination pointer register, B=byte-value register, C=byte-count register.
	// Keep appended to preserve the persisted opcode numbering of existing assemblies.
	MemSet
}

/// <summary>
/// Compact register instruction. A..D are opcode-specific integer operands.
/// </summary>
public readonly record struct Instruction(
	OpCode Op,
	int A = 0,
	int B = 0,
	int C = 0,
	int D = 0) {
	public static Instruction Const(int dst, int constant) => new(OpCode.Const, dst, constant);
	public static Instruction Move(int dst, int src) => new(OpCode.Move, dst, src);
	public static Instruction Binary(OpCode op, int dst, int left, int right) => new(op, dst, left, right);
	public static Instruction Unary(OpCode op, int dst, int src) => new(op, dst, src);
	public static Instruction Convert(int dst, int src) => new(OpCode.Convert, dst, src);
	public static Instruction Jump(int targetPc) => new(OpCode.Jump, targetPc);
	public static Instruction Branch(int condition, int truePc, int falsePc) => new(OpCode.Branch, condition,
		truePc, falsePc);
	public static Instruction Call(int dst, int function, int firstArg, int argCount) => new(OpCode.Call, dst, function,
		firstArg, argCount);
	public static Instruction CallExternal(int dst, int import, int firstArg, int argCount) => new(OpCode.CallExternal,
		dst, import, firstArg, argCount);
	public static Instruction CallHost(int dst, int import, int firstArg, int argCount) => new(OpCode.CallHost, dst,
		import, firstArg, argCount);
	public static Instruction Return(int src = -1) => new(OpCode.Return, src);
	public static Instruction Alloc(int dst, int sizeReg) => new(OpCode.Alloc, dst, sizeReg);
	public static Instruction Free(int ptrReg) => new(OpCode.Free, ptrReg);
	public static Instruction PtrAdd(int dst, int ptrReg, int byteOffsetReg) => new(OpCode.PtrAdd, dst, ptrReg,
		byteOffsetReg);
	public static Instruction Load(int dst, int ptrReg) => new(OpCode.Load, dst, ptrReg);
	public static Instruction Store(int ptrReg, int src) => new(OpCode.Store, ptrReg, src);
	public static Instruction MemCopy(int dstPtrReg, int srcPtrReg, int sizeReg) => new(OpCode.MemCopy, dstPtrReg,
		srcPtrReg, sizeReg);
	public static Instruction MemSet(int dstPtrReg, int byteReg, int sizeReg) => new(OpCode.MemSet, dstPtrReg,
		byteReg, sizeReg);
	public static Instruction Trap(int stringIndex) => new(OpCode.Trap, stringIndex);
	public static Instruction StackAlloc(int dst, int sizeReg) => new(OpCode.StackAlloc, dst, sizeReg);
	public static Instruction StringLiteral(int dst, int stringIndex) => new(OpCode.StringLiteral, dst, stringIndex);
	public static Instruction CStringLiteral(int dst, int stringIndex) => new(OpCode.CStringLiteral, dst, stringIndex);
	public static Instruction ManagedAlloc(int dst, int sizeReg) => new(OpCode.ManagedAlloc, dst, sizeReg);
}

public readonly record struct LVersion(ushort Major, ushort Minor, ushort Patch) {
	public static readonly LVersion V1_0_0 = new(1, 0, 0);
	public static readonly LVersion V0_1_0 = new(0, 1, 0);
	public override string ToString() => $"{Major}.{Minor}.{Patch}";
}


public enum LEndian : byte {
	Little = 0,
	Big = 1
}

/// <summary>ABI contract persisted in every Lumine assembly and checked across references.</summary>
public sealed record LumineAbiDescriptor(
	int PointerSize,
	LEndian Endian,
	ushort LayoutVersion,
	string StringAbi,
	string GcAbi,
	string ErrorAbi,
	string CallingConvention) {
	public static LumineAbiDescriptor Vm64 { get; } = new(
		8,
		LEndian.Little,
		1,
		"native_utf8.v1",
		"none.v1",
		"tagged_result.v1",
		"lumine.v1");

	public bool IsCompatibleWith(LumineAbiDescriptor other, out string reason) {
		if (PointerSize != other.PointerSize) {
			reason = $"pointer size {PointerSize} != {other.PointerSize}";
			return false;
		}
		if (Endian != other.Endian) {
			reason = $"endian {Endian} != {other.Endian}";
			return false;
		}
		if (LayoutVersion != other.LayoutVersion) {
			reason = $"layout v{LayoutVersion} != v{other.LayoutVersion}";
			return false;
		}
		if (!StringComparer.Ordinal.Equals(StringAbi, other.StringAbi)) {
			reason = $"String ABI '{StringAbi}' != '{other.StringAbi}'";
			return false;
		}
		if (!StringComparer.Ordinal.Equals(GcAbi, other.GcAbi)) {
			reason = $"GC ABI '{GcAbi}' != '{other.GcAbi}'";
			return false;
		}
		if (!StringComparer.Ordinal.Equals(ErrorAbi, other.ErrorAbi)) {
			reason = $"error ABI '{ErrorAbi}' != '{other.ErrorAbi}'";
			return false;
		}
		if (!StringComparer.Ordinal.Equals(CallingConvention, other.CallingConvention)) {
			reason = $"calling convention '{CallingConvention}' != '{other.CallingConvention}'";
			return false;
		}
		reason = string.Empty;
		return true;
	}
}

public enum LumineAssemblyKind : byte {
	Library = 0,
	Executable = 1
}


public enum LumineFunctionExecutionHint : byte {
	Default = 0,
	/// <summary>Prefer runtime JIT when available; otherwise execute normally in the interpreter.</summary>
	PreferJit = 1,
	/// <summary>Do not runtime-JIT this function. AOT/native compilation intentionally ignores this hint.</summary>
	NoRuntimeJit = 2
}

public sealed record LAssemblyReference(string Name, LVersion Version);
public sealed record LHostImport(string Name, LType ReturnType, params LType[] ParameterTypes);
public sealed record LFunctionImport(string AssemblyName, string FunctionName, LType ReturnType,
	params LType[] ParameterTypes);

public sealed class LFunction {
	public string Name { get; }
	public bool IsExported { get; }
	public LType ReturnType { get; }
	public LType[] ParameterTypes { get; }
	public LType[] RegisterTypes { get; }
	public Instruction[] Code { get; }
	/// <summary>
	/// Runtime execution preference attached to this function. This is a hint, not a liveness requirement:
	/// PreferJit may fall back to the interpreter and NoRuntimeJit only suppresses runtime JIT.
	/// </summary>
	public LumineFunctionExecutionHint ExecutionHint { get; }

	public LFunction(
		string name,
		LType returnType,
		LType[] parameterTypes,
		LType[] registerTypes,
		Instruction[] code,
		bool isExported = false,
		LumineFunctionExecutionHint executionHint = LumineFunctionExecutionHint.Default) {
		Name = name;
		IsExported = isExported;
		ReturnType = returnType;
		ParameterTypes = parameterTypes;
		RegisterTypes = registerTypes;
		Code = code;
		ExecutionHint = executionHint;

		if (!Enum.IsDefined(typeof(LumineFunctionExecutionHint), executionHint))
			throw new ArgumentOutOfRangeException(nameof(executionHint));
		if (registerTypes.Length < parameterTypes.Length)
			throw new ArgumentException("Register file is smaller than the parameter list.");

		for (var i = 0; i < parameterTypes.Length; i++) {
			if (registerTypes[i] != parameterTypes[i])
				throw new ArgumentException($"Parameter {i} type must match register {i} type.");
		}
	}

	public bool SignatureEquals(LType returnType, IReadOnlyList<LType> parameterTypes) {
		if (ReturnType != returnType || ParameterTypes.Length != parameterTypes.Count)
			return false;
		for (var i = 0; i < ParameterTypes.Length; i++)
			if (ParameterTypes[i] != parameterTypes[i]) return false;
		return true;
	}
}

/// <summary>
/// Lumine's equivalent of a managed assembly. It can be serialized as .lumlib or .lumexe.
/// </summary>
public sealed record LumineGlobal(
	string Name, LValue InitialValue, bool Mutable,
	int StorageBytes = 0, byte[]? InitialBytes = null,
	int StorageAlignment = 0);

public sealed class LumineAssembly {
	public const int NoEntryPoint = -1;

	public string Name { get; }
	public LVersion Version { get; init; } = LVersion.V0_1_0;
	public LumineAssemblyKind Kind { get; init; } = LumineAssemblyKind.Library;
	public LumineAbiDescriptor Abi { get; init; } = LumineAbiDescriptor.Vm64;
	public int PointerSize => Abi.PointerSize;
	public LAssemblyReference[] References { get; init; } = [];
	public LValue[] Constants { get; init; } = [];
	public string[] Strings { get; init; } = [];
	public LHostImport[] HostImports { get; init; } = [];
	public LFunctionImport[] FunctionImports { get; init; } = [];
	public LFunction[] Functions { get; init; } = [];
	public LumineGlobal[] Globals { get; init; } = [];
	/// <summary>Compiler-emitted reflection metadata used by tooling, Inspector bindings and runtime reflection.</summary>
	public LumineTypeDescriptor[] Types { get; init; } = [];
	public LumineCapability RequiredCapabilities { get; init; } = LumineCapability.None;
	public int EntryFunction { get; init; } = NoEntryPoint;

	/// <summary>The full path this assembly was loaded from, if any.</summary>
	public string? Location { get; internal set; }

	public LumineAssembly(string name) {
		if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Assembly name cannot be empty.",
			nameof(name));
		Name = name;
	}

	public void Save(string path) => LumineAssemblyFormat.Write(path, this);

	public LFunction GetExport(string name) {
		var matches = Functions.Where(f => f.IsExported && f.Name == name).ToArray();
		return matches.Length switch {
			1 => matches[0],
			0 => throw new LumineLoadException($"Assembly '{Name}' does not export function '{name}'."),
			_ => throw new LumineLoadException($"Export '{Name}::{name}' is overloaded; resolve it by signature.")
		};
	}
}

public sealed class LumineTrap : Exception {
	public LumineTrap(string message) : base(message) { }
	public LumineTrap(string message, Exception inner) : base(message, inner) { }
}

public sealed class LumineLoadException : Exception {
	public LumineLoadException(string message) : base(message) { }
	public LumineLoadException(string message, Exception inner) : base(message, inner) { }
}
