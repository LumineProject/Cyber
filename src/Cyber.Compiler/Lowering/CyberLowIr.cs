namespace Cyber.Compiler.Lowering;

#pragma warning disable CA1720 // Ptr is the intentional Low IR spelling for the pointer primitive.

/// <summary>
/// Backend-neutral primitive types after Cyber semantic lowering.
/// High-level source concepts (class/ref class/string/throws/etc.) must be removed
/// before a backend receives this IR.
/// </summary>
public enum CyberLowType : byte {
	Void = 0,
	Bool = 1,
	I8 = 2, I16 = 3, I32 = 4, I64 = 5,
	U8 = 6, U16 = 7, U32 = 8, U64 = 9,
	F32 = 10, F64 = 11,
	Isize = 12, Usize = 13,
	Ptr = 14
}

/// <summary>
/// Typed compile-time constant used by Cyber Low IR. Bits contain the exact
/// low-level representation; this is not a managed/runtime object.
/// </summary>
public readonly record struct CyberLowValue(CyberLowType Type, ulong Bits) {
	public static readonly CyberLowValue Void = new(CyberLowType.Void, 0);

	public static CyberLowValue Bool(bool value) => new(CyberLowType.Bool, value ? 1UL : 0UL);
	public static CyberLowValue I8(sbyte value) => new(CyberLowType.I8, unchecked((ulong)(long)value));
	public static CyberLowValue I16(short value) => new(CyberLowType.I16, unchecked((ulong)(long)value));
	public static CyberLowValue I32(int value) => new(CyberLowType.I32, unchecked((ulong)(long)value));
	public static CyberLowValue I64(long value) => new(CyberLowType.I64, unchecked((ulong)value));
	public static CyberLowValue U8(byte value) => new(CyberLowType.U8, value);
	public static CyberLowValue U16(ushort value) => new(CyberLowType.U16, value);
	public static CyberLowValue U32(uint value) => new(CyberLowType.U32, value);
	public static CyberLowValue U64(ulong value) => new(CyberLowType.U64, value);
	public static CyberLowValue Isize(long value) => new(CyberLowType.Isize, unchecked((ulong)value));
	public static CyberLowValue Usize(ulong value) => new(CyberLowType.Usize, value);
	public static CyberLowValue F32(float value) => new(CyberLowType.F32, BitConverter.SingleToUInt32Bits(value));
	public static CyberLowValue F64(double value) => new(CyberLowType.F64,
		unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));
	public static CyberLowValue Ptr(ulong address) => new(CyberLowType.Ptr, address);
}

#pragma warning restore CA1720

/// <summary>
/// C-like backend-neutral operations. Value numbers are virtual storage/value IDs,
/// never physical CPU registers. Register allocation is a backend responsibility
/// (LLVM performs it for the LLVM backend).
/// </summary>
public enum CyberLowOp : byte {
	Nop = 0,
	Const = 1,
	Move = 2,

	Add = 3,
	Sub = 4,
	Mul = 5,
	Div = 6,
	Rem = 7,
	Neg = 8,

	BitAnd = 9,
	BitOr = 10,
	BitXor = 11,
	Shl = 12,
	Shr = 13,

	CmpEq = 14,
	CmpNe = 15,
	CmpLt = 16,
	CmpLe = 17,
	CmpGt = 18,
	CmpGe = 19,

	Convert = 20,

	Jump = 21,
	Branch = 22,
	Call = 23,
	CallHost = 24,
	Return = 25,

	Alloc = 26,
	Free = 27,
	PtrAdd = 28,
	Load = 29,
	Store = 30,
	MemCopy = 31,

	Trap = 32,

	// Function-scoped storage. Backends must release it automatically when the frame exits.
	StackAlloc = 33,

	// Target-specific inline assembly descriptor owned by the containing function.
	// This opcode is accepted only by native backends and is never serialized into portable CYLIB IR.
	InlineAsm = 34,

	// Appended to preserve persisted opcode numbering.
	MemSet = 35,

	// Indirect raw function-pointer invocation. A=dst/-1, B=fn ptr, C=first arg, D=arg count.
	CallIndirect = 36,

	// Standard Cyber string literal. A=destination ptr, B=module string-table index.
	// Appended so persisted opcode numbering remains stable. Native backends may
	// materialize literals as immutable static data instead of heap allocations.
	StringLiteral = 37,

	// NUL-terminated UTF-8 C string literal. A=destination ptr, B=module
	// string-table index. Unlike StackAlloc + byte stores this is immutable
	// compile-time data and native backends should place it in read-only globals.
	CStringLiteral = 38,

	// GC-managed allocation. Appended to preserve persisted opcode numbering.
	// A=destination ptr, B=size value. Lumine uses its non-moving mark/sweep heap.
	ManagedAlloc = 39,

	// Address of a Cyber function. A=destination ptr, B=function index.
	// Kept as a dedicated op instead of smuggling a function symbol through an integer
	// constant so native backends can preserve relocations and split-object linking.
	FunctionAddress = 40,

	// Address of a module-owned scalar global (VM-local, native global symbol).
	GlobalAddress = 41,

	// Native memory semantics. Append only: these numeric values persist in CYLIB.
	VolatileLoad = 42,      // A=dst, B=address
	VolatileStore = 43,     // A=address, B=source
	AtomicLoad = 44,        // A=dst, B=address, D=memory order
	AtomicStore = 45,       // A=address, B=source, D=memory order
	AtomicExchange = 46,    // A=old dst, B=address, C=new value, D=memory order
	AtomicCompareExchange = 47, // A=old dst, B=address, C=expected, D=desired (seq_cst)
	AtomicFetchAdd = 48,    // A=old dst, B=address, C=operand, D=memory order
	AtomicFetchSub = 49,
	AtomicFetchAnd = 50,
	AtomicFetchOr = 51,
	AtomicFetchXor = 52,
	AtomicFence = 53        // D=memory order (acquire/release/acq_rel/seq_cst)
}

/// <summary>
/// Compact linear Low IR instruction. A..D are operation-specific integer operands.
/// Control-flow targets are instruction indexes; backends form basic blocks from them.
/// </summary>
public readonly record struct CyberLowInstruction(
	CyberLowOp Op,
	int A = 0,
	int B = 0,
	int C = 0,
	int D = 0,
	// CAS order fields are biased by +1: 0/0 denotes the legacy seq_cst pair.
	// This preserves the meaning of existing (Op,A,B,C,D) instruction constructors.
	int E = 0,
	int F = 0) {
	public static CyberLowInstruction Const(int dst, int constant) => new(CyberLowOp.Const, dst, constant);
	public static CyberLowInstruction Move(int dst, int src) => new(CyberLowOp.Move, dst, src);
	public static CyberLowInstruction Binary(CyberLowOp op, int dst, int left, int right) => new(op, dst, left, right);
	public static CyberLowInstruction Unary(CyberLowOp op, int dst, int src) => new(op, dst, src);
	public static CyberLowInstruction Convert(int dst, int src) => new(CyberLowOp.Convert, dst, src);
	public static CyberLowInstruction Jump(int targetPc) => new(CyberLowOp.Jump, targetPc);
	public static CyberLowInstruction Branch(int condition, int truePc, int falsePc) => new(CyberLowOp.Branch,
		condition, truePc, falsePc);
	public static CyberLowInstruction Call(int dst, int function, int firstArg, int argCount) => new(CyberLowOp.Call,
		dst, function, firstArg, argCount);
	public static CyberLowInstruction CallHost(int dst, int import, int firstArg,
		int argCount) => new(CyberLowOp.CallHost, dst, import, firstArg, argCount);
	public static CyberLowInstruction Return(int src = -1) => new(CyberLowOp.Return, src);
	public static CyberLowInstruction Alloc(int dst, int sizeValue) => new(CyberLowOp.Alloc, dst, sizeValue);
	public static CyberLowInstruction Free(int ptrValue) => new(CyberLowOp.Free, ptrValue);
	public static CyberLowInstruction PtrAdd(int dst, int ptrValue, int byteOffsetValue) => new(CyberLowOp.PtrAdd, dst,
		ptrValue, byteOffsetValue);
	public static CyberLowInstruction Load(int dst, int ptrValue) => new(CyberLowOp.Load, dst, ptrValue);
	public static CyberLowInstruction Store(int ptrValue, int src) => new(CyberLowOp.Store, ptrValue, src);
	public static CyberLowInstruction MemCopy(int dstPtrValue, int srcPtrValue,
		int sizeValue) => new(CyberLowOp.MemCopy, dstPtrValue, srcPtrValue, sizeValue);
	public static CyberLowInstruction MemSet(int dstPtrValue, int byteValue, int sizeValue) => new(CyberLowOp.MemSet,
		dstPtrValue, byteValue, sizeValue);
	public static CyberLowInstruction CallIndirect(int dst, int functionPointer, int firstArg,
		int argCount) => new(CyberLowOp.CallIndirect, dst, functionPointer, firstArg, argCount);
	public static CyberLowInstruction Trap(int stringIndex) => new(CyberLowOp.Trap, stringIndex);
	public static CyberLowInstruction StackAlloc(int dst, int sizeValue) => new(CyberLowOp.StackAlloc, dst, sizeValue);
	public static CyberLowInstruction InlineAsm(int asmIndex) => new(CyberLowOp.InlineAsm, asmIndex);
	public static CyberLowInstruction StringLiteral(int dst, int stringIndex) => new(CyberLowOp.StringLiteral, dst,
		stringIndex);
	public static CyberLowInstruction CStringLiteral(int dst, int stringIndex) => new(CyberLowOp.CStringLiteral, dst,
		stringIndex);
	public static CyberLowInstruction ManagedAlloc(int dst, int sizeValue) => new(CyberLowOp.ManagedAlloc, dst,
		sizeValue);
	public static CyberLowInstruction FunctionAddress(int dst, int function) => new(CyberLowOp.FunctionAddress,
		dst, function);
	public static CyberLowInstruction GlobalAddress(int dst, int global) => new(CyberLowOp.GlobalAddress, dst, global);
	public static CyberLowInstruction VolatileLoad(int dst, int address) => new(CyberLowOp.VolatileLoad, dst, address);
	public static CyberLowInstruction VolatileStore(int address, int value) => new(CyberLowOp.VolatileStore,
		address, value);
	public static CyberLowInstruction AtomicLoad(int dst, int address, int order) => new(CyberLowOp.AtomicLoad, dst,
		address, D: order);
	public static CyberLowInstruction AtomicStore(int address, int value, int order) => new(CyberLowOp.AtomicStore,
		address, value, D: order);
	public static CyberLowInstruction AtomicRmw(CyberLowOp op, int dst, int address, int value, int order) => new(op,
		dst, address, value, order);
	public static CyberLowInstruction AtomicCompareExchange(int dst, int address, int expected, int replacement) =>
		new(CyberLowOp.AtomicCompareExchange, dst, address, expected, replacement);
	public static CyberLowInstruction AtomicCompareExchange(int dst, int address, int expected, int replacement,
		int successOrder, int failureOrder) =>
		new(CyberLowOp.AtomicCompareExchange, dst, address, expected, replacement, successOrder + 1, failureOrder + 1);
	public static CyberLowInstruction AtomicFence(int order) => new(CyberLowOp.AtomicFence, D: order);
}


public sealed record CyberLowHostImport(string Name, CyberLowType ReturnType, CyberLowType[] ParameterTypes);

public enum CyberLowAsmOperandDirection : byte {
	In,
	Out,
	InOut
}

public sealed record CyberLowAsmOperand(
	CyberLowAsmOperandDirection Direction,
	string Placeholder,
	string Constraint,
	CyberLowType Type,
	int InputValueId = -1,
	int OutputValueId = -1);

public sealed record CyberLowInlineAsm(
	string Template,
	string Architecture,
	string Syntax,
	IReadOnlyList<string> Options,
	IReadOnlyList<string> Clobbers,
	IReadOnlyList<CyberLowAsmOperand> Operands);


public enum CyberLowExecutionHint : byte {
	Default = 0,
	PreferJit = 1,
	NoRuntimeJit = 2
}

/// <summary>Native object-file placement metadata; ignored nowhere outside LLVM targets.</summary>
public sealed record CyberNativePlacement(string? Section = null, int Alignment = 0, bool ThreadLocal = false);

public sealed class CyberLowFunction {
	public CyberLowFunction(
		string name,
		CyberLowType returnType,
		CyberLowType[] parameterTypes,
		CyberLowType[] valueTypes,
		CyberLowInstruction[] code,
		bool isExported = false,
		CyberLowFunctionDebugInfo? debugInfo = null,
		CyberLowInlineAsm[]? inlineAssembly = null,
		CyberLowExecutionHint executionHint = CyberLowExecutionHint.Default,
		CyberNativePlacement? nativePlacement = null) {
		Name = name;
		ReturnType = returnType;
		ParameterTypes = parameterTypes;
		ValueTypes = valueTypes;
		Code = code;
		IsExported = isExported;
		DebugInfo = debugInfo;
		InlineAssembly = inlineAssembly ?? Array.Empty<CyberLowInlineAsm>();
		ExecutionHint = executionHint;
		NativePlacement = nativePlacement;

		if (!Enum.IsDefined(executionHint))
			throw new ArgumentOutOfRangeException(nameof(executionHint));
		if (valueTypes.Length < parameterTypes.Length)
			throw new ArgumentException("Low IR value table is smaller than the parameter list.");

		for (var i = 0; i < parameterTypes.Length; i++) {
			if (valueTypes[i] != parameterTypes[i])
				throw new ArgumentException($"Parameter {i} type must match Low IR value {i} type.");
		}
	}

	public string Name { get; }
	public bool IsExported { get; }
	public CyberLowType ReturnType { get; }
	public CyberLowType[] ParameterTypes { get; }
	public CyberLowType[] ValueTypes { get; }
	public CyberLowInstruction[] Code { get; }
	public CyberLowFunctionDebugInfo? DebugInfo { get; }
	public CyberLowInlineAsm[] InlineAssembly { get; }
	public CyberLowExecutionHint ExecutionHint { get; }
	public CyberNativePlacement? NativePlacement { get; }
}

public sealed record CyberLowMemberMetadata(
	ulong Id,
	string Name,
	string Kind,
	string Signature,
	int Offset,
	bool IsPublic,
	string[] Attributes);

public sealed record CyberLowTypeMetadata(
	ulong Id,
	string Name,
	string Kind,
	int Size,
	ulong BaseTypeId,
	bool IsManaged,
	string[] Attributes,
	CyberLowMemberMetadata[] Members);

public sealed record CyberLowGlobal(
	string Name, string FilePath, CyberLowValue InitialValue, bool Mutable,
	CyberNativePlacement? NativePlacement = null,
	int StorageBytes = 0,
	byte[]? InitialBytes = null,
	int StorageAlignment = 0);

public sealed class CyberLowModule {
	public const int NoEntryPoint = -1;

	public CyberLowModule(
		string name,
		CyberLowValue[] constants,
		string[] strings,
		CyberLowHostImport[] hostImports,
		CyberLowFunction[] functions,
		int entryFunction,
		CyberLowTypeMetadata[]? typeMetadata = null,
		CyberLowGlobal[]? globals = null) {
		Name = name;
		Constants = constants;
		Strings = strings;
		HostImports = hostImports;
		Functions = functions;
		EntryFunction = entryFunction;
		TypeMetadata = typeMetadata ?? [];
		Globals = globals ?? [];
	}

	public string Name { get; }
	public CyberLowValue[] Constants { get; }
	public string[] Strings { get; }
	public CyberLowHostImport[] HostImports { get; }
	public CyberLowFunction[] Functions { get; }
	public int EntryFunction { get; }
	public CyberLowTypeMetadata[] TypeMetadata { get; }
	public CyberLowGlobal[] Globals { get; }
}
