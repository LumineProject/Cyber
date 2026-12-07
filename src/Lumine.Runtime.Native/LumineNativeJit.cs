using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Lumine;

namespace Lumine.Native;

/// <summary>
/// Baseline native JIT used by the NativeAOT embedding library. The implementation intentionally
/// does not use Reflection.Emit, DynamicMethod or the CoreCLR JIT: it emits x86-64 machine code
/// into executable pages and calls it through unmanaged function pointers. Complex/checked VM
/// operations use NativeAOT-compiled runtime helpers, while arithmetic and control flow are lowered
/// directly to machine code.
/// </summary>
internal sealed unsafe class LumineNativeJitProvider : ILumineJitProvider, IDisposable {
	private readonly object _gate = new();
	private readonly Dictionary<LumineVm, LumineNativeJitSession> _sessions = new();
	private bool _disposed;

	public string Name => "lumine-native-baseline-x64";

	public bool CanExecute(LumineAssembly assembly, out string? reason) {
		if (RuntimeInformation.ProcessArchitecture != Architecture.X64) {
			reason = $"native baseline JIT currently targets x86-64; process architecture is {RuntimeInformation.ProcessArchitecture}";
			return false;
		}
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) {
			reason = "native baseline JIT currently supports Windows and Linux executable-memory APIs";
			return false;
		}
		if (assembly.PointerSize != 8 || assembly.Abi.Endian != LEndian.Little) {
			reason = "native baseline JIT requires the 64-bit little-endian Lumine ABI";
			return false;
		}

		reason = null;
		return true;
	}

	public LValue Run(LumineVm vm, ReadOnlySpan<LValue> args) {
		if (vm.Module.Kind != LumineAssemblyKind.Executable || vm.Module.EntryFunction == LumineAssembly.NoEntryPoint)
			throw new LumineTrap($"Assembly '{vm.Module.Name}' is not executable.");
		return GetSession(vm).Invoke(vm.Module, vm.Module.EntryFunction, args.ToArray(), 0);
	}

	public LValue InvokeFunction(LumineVm vm, int functionIndex, ReadOnlySpan<LValue> args) =>
		GetSession(vm).Invoke(vm.Module, functionIndex, args.ToArray(), 0);

	public LValue InvokeExport(LumineVm vm, string name, ReadOnlySpan<LValue> args) {
		var types = new LType[args.Length];
		for (var i = 0; i < types.Length; i++) types[i] = args[i].Type;
		var index = vm.ResolveExport(name, types);
		return GetSession(vm).Invoke(vm.Module, index, args.ToArray(), 0);
	}

	public void CompileAll(LumineVm vm) {
		var session = GetSession(vm);
		foreach (var assembly in vm.LoadContext.Assemblies)
			for (var i = 0; i < assembly.Functions.Length; i++)
				if (assembly.Functions[i].ExecutionHint != LumineFunctionExecutionHint.NoRuntimeJit)
					session.GetOrCompile(assembly, i);
	}

	public bool IsCompiled(LumineVm vm, int functionIndex) => GetSession(vm).IsCompiled(vm.Module, functionIndex);

	public LumineNativeJitStats GetStats(LumineVm vm) => GetSession(vm).GetStats();

	public void KeepOnly(LumineVm activeVm) {
		lock (_gate) {
			var stale = _sessions.Keys.Where(vm => !ReferenceEquals(vm, activeVm)).ToArray();
			foreach (var vm in stale) {
				_sessions[vm].Dispose();
				_sessions.Remove(vm);
			}
		}
	}

	private LumineNativeJitSession GetSession(LumineVm vm) {
		ObjectDisposedException.ThrowIf(_disposed, this);
		lock (_gate) {
			if (_sessions.TryGetValue(vm, out var existing)) return existing;
			var created = new LumineNativeJitSession(vm);
			_sessions.Add(vm, created);
			return created;
		}
	}

	public void Dispose() {
		if (_disposed) return;
		lock (_gate) {
			if (_disposed) return;
			_disposed = true;
			foreach (var session in _sessions.Values) session.Dispose();
			_sessions.Clear();
		}
	}
}

internal readonly record struct LumineNativeJitStats(uint FunctionsCompiled, ulong CodeBytes, ulong Invocations,
	ulong SlowPathCalls);

internal sealed unsafe class LumineNativeJitSession : IDisposable {
	private readonly LumineVm _vm;
	private readonly ILumineJitRuntime _runtime;
	private readonly object _gate = new();
	private readonly Dictionary<(LumineAssembly Assembly, int FunctionIndex), CompiledFunction> _functions = new();
	private ulong _invocations;
	private ulong _slowPathCalls;
	private bool _disposed;

	public LumineNativeJitSession(LumineVm vm) {
		_vm = vm;
		_runtime = LumineRuntimeJitBridge.Bind(vm);
	}

	public bool IsCompiled(LumineAssembly assembly, int functionIndex) {
		lock (_gate) return _functions.ContainsKey((assembly, functionIndex));
	}

	public LumineNativeJitStats GetStats() {
		lock (_gate) {
			ulong bytes = 0;
			foreach (var compiled in _functions.Values) bytes += (ulong)compiled.CodeSize;
			return new LumineNativeJitStats((uint)_functions.Count, bytes, _invocations, _slowPathCalls);
		}
	}

	public CompiledFunction GetOrCompile(LumineAssembly assembly, int functionIndex) {
		ObjectDisposedException.ThrowIf(_disposed, this);
		_runtime.Validate(assembly);
		if ((uint)functionIndex >= (uint)assembly.Functions.Length)
			throw new LumineTrap($"Invalid function index {functionIndex}.");
		if (assembly.Functions[functionIndex].ExecutionHint == LumineFunctionExecutionHint.NoRuntimeJit)
			throw new InvalidOperationException($"Function '{assembly.Name}::{assembly.Functions[functionIndex].Name}' is marked NoRuntimeJit.");

		lock (_gate) {
			if (_functions.TryGetValue((assembly, functionIndex), out var existing)) return existing;
			var function = assembly.Functions[functionIndex];
			var slowHelper = (nint)(delegate* unmanaged[Cdecl]<nint, int, LumineNativeValue*, int>)&SlowInstruction;
			var checkpointHelper = (nint)(delegate* unmanaged[Cdecl]<nint, int, int>)&ExecutionCheckpoint;
			var code = X64LumineEmitter.Compile(assembly, functionIndex, function, slowHelper, checkpointHelper);
			var memory = ExecutableCode.Allocate(code);
			var compiled = new CompiledFunction(memory, code.Length);
			_functions.Add((assembly, functionIndex), compiled);
			return compiled;
		}
	}

	public LValue Invoke(LumineAssembly assembly, int functionIndex, LValue[] args, int depth) {
		if (depth >= _runtime.MaxCallDepth)
			throw new LumineTrap("Maximum Lumine VM call depth exceeded.");
		if ((uint)functionIndex >= (uint)assembly.Functions.Length)
			throw new LumineTrap($"Invalid function index {functionIndex}.");

		var function = assembly.Functions[functionIndex];
		if (!_runtime.SecurityPolicy.Has(LumineCapability.RuntimeJit) ||
			function.ExecutionHint == LumineFunctionExecutionHint.NoRuntimeJit)
			return _runtime.InvokeInterpreted(assembly, functionIndex, args, depth);
		using var execution = _runtime.EnterExecution(depth);
		_runtime.Checkpoint(-1, 0);
		if (args.Length != function.ParameterTypes.Length)
			throw new LumineTrap($"Function '{function.Name}' expected {function.ParameterTypes.Length} args, got {args.Length}.");

		var registers = new LumineNativeValue[function.RegisterTypes.Length];
		for (var i = 0; i < registers.Length; i++)
			registers[i] = LumineNativeValue.FromManaged(Zero(function.RegisterTypes[i]));
		for (var i = 0; i < args.Length; i++) {
			if (args[i].Type != function.ParameterTypes[i])
				throw new LumineTrap($"Type mismatch for argument {i} of {function.Name}: expected {function.ParameterTypes[i]}, got {args[i].Type}.");
			registers[i] = LumineNativeValue.FromManaged(Normalize(args[i]));
		}

		var compiled = GetOrCompile(assembly, functionIndex);
		using var invocation = new JitInvocation(this, _runtime, assembly, functionIndex, function, depth);
		var handle = GCHandle.Alloc(invocation);
		try {
			var invocationHandle = GCHandle.ToIntPtr(handle);
			LumineNativeValue result = default;
			int status;
			fixed (LumineNativeValue* registersPtr = registers) {
				var entry = (delegate* unmanaged[Cdecl]<nint, LumineNativeValue*, LumineNativeValue*,
					int>)compiled.EntryPoint;
				status = entry(invocationHandle, registersPtr, &result);
			}
			unchecked { _invocations++; }
			if (status != 0)
				throw invocation.Error ?? new LumineTrap($"JIT execution of '{assembly.Name}::{function.Name}' failed with status {status}.");
			return result.ToManaged();
		} finally {
			if (handle.IsAllocated) handle.Free();
		}
	}

	private LValue InvokeFromSlowPath(LumineAssembly assembly, int functionIndex, LValue[] args, int depth) =>
		Invoke(assembly, functionIndex, args, depth);

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static int SlowInstruction(nint invocationHandle, int pc, LumineNativeValue* registers) {
		try {
			var target = GCHandle.FromIntPtr(invocationHandle).Target;
			if (target is not JitInvocation invocation)
				return -1;

			invocation.Session._slowPathCalls++;
			var registerTypes = invocation.Function.RegisterTypes;
			var managed = new LValue[registerTypes.Length];
			for (var i = 0; i < managed.Length; i++)
				managed[i] = new LValue(registerTypes[i], registers[i].Bits);

			invocation.Runtime.ExecuteSlowInstruction(
				invocation.Assembly,
				invocation.FunctionIndex,
				pc,
				managed,
				invocation.FrameAllocations,
				invocation.Depth,
				invocation.Session.InvokeFromSlowPath);

			for (var i = 0; i < managed.Length; i++)
				registers[i] = LumineNativeValue.FromManaged(Normalize(managed[i]));
			return 0;
		} catch (Exception ex) {
			try {
				if (GCHandle.FromIntPtr(invocationHandle).Target is JitInvocation invocation)
					invocation.Error = ex;
			} catch { }
			return -1;
		}
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static int ExecutionCheckpoint(nint invocationHandle, int pc) {
		try {
			if (GCHandle.FromIntPtr(invocationHandle).Target is not JitInvocation invocation)
				return -1;
			invocation.Runtime.Checkpoint(pc);
			return 0;
		} catch (Exception ex) {
			try {
				if (GCHandle.FromIntPtr(invocationHandle).Target is JitInvocation invocation)
					invocation.Error = ex;
			} catch { }
			return -1;
		}
	}

	public void Dispose() {
		if (_disposed) return;
		lock (_gate) {
			if (_disposed) return;
			_disposed = true;
			foreach (var function in _functions.Values) function.Dispose();
			_functions.Clear();
		}
	}

	private static LValue Normalize(LValue value) => value.Type switch {
		LType.Void => LValue.Void,
		LType.Bool => LValue.Bool(value.Bits != 0),
		LType.I8 => LValue.I8(unchecked((sbyte)value.Bits)),
		LType.I16 => LValue.I16(unchecked((short)value.Bits)),
		LType.I32 => LValue.I32(unchecked((int)value.Bits)),
		LType.I64 => LValue.I64(unchecked((long)value.Bits)),
		LType.U8 => LValue.U8(unchecked((byte)value.Bits)),
		LType.U16 => LValue.U16(unchecked((ushort)value.Bits)),
		LType.U32 => LValue.U32(unchecked((uint)value.Bits)),
		LType.U64 => LValue.U64(value.Bits),
		LType.Isize => LValue.Isize(unchecked((long)value.Bits)),
		LType.Usize => LValue.Usize(value.Bits),
		LType.F32 => new LValue(LType.F32, (uint)value.Bits),
		LType.F64 => new LValue(LType.F64, value.Bits),
		LType.Ptr => LValue.Ptr(value.Bits),
		_ => throw new LumineTrap($"Unknown Lumine value type {value.Type}.")
	};

	private static LValue Zero(LType type) => type switch {
		LType.Void => LValue.Void,
		LType.Bool => LValue.Bool(false),
		LType.I8 => LValue.I8(0),
		LType.I16 => LValue.I16(0),
		LType.I32 => LValue.I32(0),
		LType.I64 => LValue.I64(0),
		LType.U8 => LValue.U8(0),
		LType.U16 => LValue.U16(0),
		LType.U32 => LValue.U32(0),
		LType.U64 => LValue.U64(0),
		LType.F32 => LValue.F32(0),
		LType.F64 => LValue.F64(0),
		LType.Isize => LValue.Isize(0),
		LType.Usize => LValue.Usize(0),
		LType.Ptr => LValue.Ptr(0),
		_ => throw new LumineTrap($"Cannot initialize register of type {type}.")
	};

	internal sealed class JitInvocation : IDisposable {
		public LumineNativeJitSession Session { get; }
		public ILumineJitRuntime Runtime { get; }
		public LumineAssembly Assembly { get; }
		public int FunctionIndex { get; }
		public LFunction Function { get; }
		public int Depth { get; }
		public List<ulong> FrameAllocations { get; } = new();
		public Exception? Error { get; set; }

		public JitInvocation(LumineNativeJitSession session, ILumineJitRuntime runtime, LumineAssembly assembly,
			int functionIndex, LFunction function, int depth) {
			Session = session;
			Runtime = runtime;
			Assembly = assembly;
			FunctionIndex = functionIndex;
			Function = function;
			Depth = depth;
		}

		public void Dispose() {
			for (var i = FrameAllocations.Count - 1; i >= 0; i--)
				Runtime.TryFreeFrameAllocation(FrameAllocations[i]);
		}
	}

	internal sealed class CompiledFunction : IDisposable {
		private readonly ExecutableCode _memory;
		public nint EntryPoint => _memory.Address;
		public int CodeSize { get; }

		public CompiledFunction(ExecutableCode memory, int codeSize) {
			_memory = memory;
			CodeSize = codeSize;
		}

		public void Dispose() => _memory.Dispose();
	}
}

internal sealed unsafe class ExecutableCode : IDisposable {
	private const uint MemCommit = 0x1000;
	private const uint MemReserve = 0x2000;
	private const uint MemRelease = 0x8000;
	private const uint PageReadWrite = 0x04;
	private const uint PageExecuteRead = 0x20;
	private const int ProtRead = 0x1;
	private const int ProtWrite = 0x2;
	private const int ProtExec = 0x4;
	private const int MapPrivate = 0x02;
	private const int MapAnonymousLinux = 0x20;

	private nuint _allocationSize;
	private bool _disposed;
	public nint Address { get; private set; }

	private ExecutableCode(nint address, nuint allocationSize) {
		Address = address;
		_allocationSize = allocationSize;
	}

	public static ExecutableCode Allocate(ReadOnlySpan<byte> code) {
		if (code.IsEmpty) throw new ArgumentException("JIT code cannot be empty.", nameof(code));
		var pageSize = (nuint)Environment.SystemPageSize;
		var size = AlignUp((nuint)code.Length, pageSize);
		nint address;
		if (OperatingSystem.IsWindows()) {
			address = VirtualAlloc(0, size, MemCommit | MemReserve, PageReadWrite);
			if (address == 0) throw new InvalidOperationException($"VirtualAlloc failed with Win32 error {Marshal.GetLastWin32Error()}.");
		} else if (OperatingSystem.IsLinux()) {
			address = mmap(0, size, ProtRead | ProtWrite, MapPrivate | MapAnonymousLinux, -1, 0);
			if (address == -1) throw new InvalidOperationException($"mmap failed with errno {Marshal.GetLastPInvokeError()}.");
		} else {
			throw new PlatformNotSupportedException("Executable JIT memory is currently implemented for Windows and Linux.");
		}

		var memory = new ExecutableCode(address, size);
		try {
			code.CopyTo(new Span<byte>((void*)address, code.Length));
			if (OperatingSystem.IsWindows()) {
				if (!VirtualProtect(address, size, PageExecuteRead, out _))
					throw new InvalidOperationException($"VirtualProtect failed with Win32 error {Marshal.GetLastWin32Error()}.");
				FlushInstructionCache(GetCurrentProcess(), address, size);
			} else {
				if (mprotect(address, size, ProtRead | ProtExec) != 0)
					throw new InvalidOperationException($"mprotect failed with errno {Marshal.GetLastPInvokeError()}.");
			}
			return memory;
		} catch {
			memory.Dispose();
			throw;
		}
	}

	public void Dispose() {
		if (_disposed) return;
		_disposed = true;
		var address = Address;
		Address = 0;
		if (address == 0) return;
		if (OperatingSystem.IsWindows()) VirtualFree(address, 0, MemRelease);
		else if (OperatingSystem.IsLinux()) munmap(address, _allocationSize);
		_allocationSize = 0;
		GC.SuppressFinalize(this);
	}

	~ExecutableCode() => Dispose();

	private static nuint AlignUp(nuint value, nuint alignment) => (value + alignment - 1) & ~(alignment - 1);

	[DllImport("kernel32", SetLastError = true)]
	private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protect);
	[DllImport("kernel32", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool VirtualProtect(nint address, nuint size, uint newProtect, out uint oldProtect);
	[DllImport("kernel32", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool VirtualFree(nint address, nuint size, uint freeType);
	[DllImport("kernel32")]
	private static extern nint GetCurrentProcess();
	[DllImport("kernel32", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool FlushInstructionCache(nint process, nint address, nuint size);

	[DllImport("libc", SetLastError = true)]
	private static extern nint mmap(nint address, nuint length, int prot, int flags, int fd, nint offset);
	[DllImport("libc", SetLastError = true)]
	private static extern int mprotect(nint address, nuint length, int prot);
	[DllImport("libc", SetLastError = true)]
	private static extern int munmap(nint address, nuint length);
}

internal static class X64LumineEmitter {
	public static byte[] Compile(LumineAssembly assembly, int functionIndex, LFunction function, nint slowHelper,
		nint checkpointHelper) {
		var e = new X64Emitter(slowHelper, checkpointHelper);
		e.EmitPrologue();

		for (var pc = 0; pc < function.Code.Length; pc++) {
			e.MarkPc(pc);
			e.EmitCheckpoint(pc);
			var ins = function.Code[pc];
			switch (ins.Op) {
				case OpCode.Nop:
					break;
				case OpCode.Const:
					e.EmitConst(ins.A, NormalizeConstant(assembly.Constants[ins.B]));
					break;
				case OpCode.Move:
					e.EmitMove(ins.A, ins.B);
					break;
				case OpCode.Add:
				case OpCode.Sub:
				case OpCode.Mul:
					e.EmitArithmetic(ins.Op, function.RegisterTypes[ins.A], ins.A, ins.B, ins.C);
					break;
				case OpCode.BitAnd:
				case OpCode.BitOr:
				case OpCode.BitXor:
				case OpCode.Shl:
				case OpCode.Shr:
					e.EmitIntegerArithmetic(ins.Op, function.RegisterTypes[ins.A], ins.A, ins.B, ins.C);
					break;
				case OpCode.Neg:
					e.EmitNeg(function.RegisterTypes[ins.A], ins.A, ins.B);
					break;
				case OpCode.CmpEq:
				case OpCode.CmpNe:
				case OpCode.CmpLt:
				case OpCode.CmpLe:
				case OpCode.CmpGt:
				case OpCode.CmpGe:
					if (function.RegisterTypes[ins.B] is LType.F32 or LType.F64)
						e.EmitSlow(pc);
					else
						e.EmitCompare(ins.Op, function.RegisterTypes[ins.B], ins.A, ins.B, ins.C);
					break;
				case OpCode.Jump:
					e.EmitJumpToPc(ins.A);
					break;
				case OpCode.Branch:
					e.EmitBranch(ins.A, ins.B, ins.C);
					break;
				case OpCode.Return:
					e.EmitReturn(function.ReturnType, ins.A);
					break;
				case OpCode.Div:
				case OpCode.Rem:
				case OpCode.Convert:
				case OpCode.Call:
				case OpCode.CallExternal:
				case OpCode.CallHost:
				case OpCode.Alloc:
				case OpCode.ManagedAlloc:
				case OpCode.Free:
				case OpCode.PtrAdd:
				case OpCode.Load:
				case OpCode.Store:
				case OpCode.MemCopy:
				case OpCode.MemSet:
				case OpCode.Trap:
				case OpCode.StackAlloc:
				case OpCode.StringLiteral:
				case OpCode.GlobalAddress:
				case OpCode.CStringLiteral:
					e.EmitSlow(pc);
					break;
				default:
					throw new NotSupportedException($"Native JIT has no lowering for opcode {ins.Op} in {assembly.Name}::{function.Name}.");
			}
		}

		e.EmitFallthroughError();
		return e.Finish();
	}

	private static LValue NormalizeConstant(LValue value) => value.Type switch {
		LType.Bool => LValue.Bool(value.Bits != 0),
		LType.I8 => LValue.I8(unchecked((sbyte)value.Bits)),
		LType.I16 => LValue.I16(unchecked((short)value.Bits)),
		LType.I32 => LValue.I32(unchecked((int)value.Bits)),
		LType.U8 => LValue.U8(unchecked((byte)value.Bits)),
		LType.U16 => LValue.U16(unchecked((ushort)value.Bits)),
		LType.U32 => LValue.U32(unchecked((uint)value.Bits)),
		LType.F32 => new LValue(LType.F32, (uint)value.Bits),
		_ => value
	};
}

internal sealed class X64Emitter {
	private const int ErrorLabel = -1;
	private const int SuccessLabel = -2;
	private const int EpilogueLabel = -3;
	private readonly List<byte> _code = new();
	private readonly Dictionary<int, int> _labels = new();
	private readonly List<(int DisplacementOffset, int Target)> _patches = new();
	private readonly ulong _slowHelper;
	private readonly ulong _checkpointHelper;
	private readonly bool _windows = OperatingSystem.IsWindows();

	public X64Emitter(nint slowHelper, nint checkpointHelper) {
		_slowHelper = unchecked((ulong)slowHelper);
		_checkpointHelper = unchecked((ulong)checkpointHelper);
	}

	public void EmitPrologue() {
		Bytes(0x41, 0x54, 0x41, 0x55, 0x41, 0x56); // push r12,r13,r14
		if (_windows) {
			Bytes(0x48, 0x83, 0xEC, 0x20);          // shadow space
			Bytes(0x4C, 0x8B, 0xE1);                // r12 = rcx (invocation)
			Bytes(0x4C, 0x8B, 0xEA);                // r13 = rdx (registers)
			Bytes(0x4D, 0x8B, 0xF0);                // r14 = r8  (result)
		} else {
			Bytes(0x4C, 0x8B, 0xE7);                // r12 = rdi
			Bytes(0x4C, 0x8B, 0xEE);                // r13 = rsi
			Bytes(0x4C, 0x8B, 0xF2);                // r14 = rdx
		}
	}

	public void MarkPc(int pc) => _labels[pc] = _code.Count;

	public void EmitCheckpoint(int pc) {
		if (_windows) {
			Bytes(0x4C, 0x89, 0xE1); // rcx=r12 invocation
			Bytes(0xBA); I32(pc);     // edx=pc
		} else {
			Bytes(0x4C, 0x89, 0xE7); // rdi=r12 invocation
			Bytes(0xBE); I32(pc);     // esi=pc
		}
		MovRaxImm64(_checkpointHelper);
		Bytes(0xFF, 0xD0);            // call rax
		Bytes(0x85, 0xC0);            // test eax,eax
		EmitJcc(0x85, ErrorLabel);     // jne error
	}

	public void EmitConst(int dst, LValue value) {
		MovRaxImm64(value.Bits);
		StoreRax(dst);
	}

	public void EmitMove(int dst, int src) {
		LoadRax(src);
		StoreRax(dst);
	}

	public void EmitArithmetic(OpCode op, LType type, int dst, int left, int right) {
		if (type is LType.F32 or LType.F64) {
			EmitFloatArithmetic(op, type, dst, left, right);
			return;
		}
		EmitIntegerArithmetic(op, type, dst, left, right);
	}

	public void EmitIntegerArithmetic(OpCode op, LType type, int dst, int left, int right) {
		if (!IsInteger(type)) throw new NotSupportedException($"JIT integer opcode {op} cannot target {type}.");
		LoadRax(left);
		LoadR11(right);
		switch (op) {
			case OpCode.Add: Bytes(0x4C, 0x01, 0xD8); break; // add rax,r11
			case OpCode.Sub: Bytes(0x4C, 0x29, 0xD8);
			break;
			case OpCode.Mul: Bytes(0x49, 0x0F, 0xAF, 0xC3);
			break;
			case OpCode.BitAnd: Bytes(0x4C, 0x21, 0xD8);
			break;
			case OpCode.BitOr: Bytes(0x4C, 0x09, 0xD8);
			break;
			case OpCode.BitXor: Bytes(0x4C, 0x31, 0xD8);
			break;
			case OpCode.Shl:
				Bytes(0x4C, 0x89, 0xD9); // rcx=r11
				Bytes(0x83, 0xE1, (byte)(IntegerWidth(type) - 1)); // Cyber masks shift by value width
				Bytes(0x48, 0xD3, 0xE0); // shl rax,cl
				break;
			case OpCode.Shr:
				Bytes(0x4C, 0x89, 0xD9);
				Bytes(0x83, 0xE1, (byte)(IntegerWidth(type) - 1));
				Bytes(0x48, 0xD3, IsSigned(type) ? (byte)0xF8 : (byte)0xE8); // sar/shr rax,cl
				break;
			default:
				throw new NotSupportedException($"Direct integer lowering is not available for {op}.");
		}
		CanonicalizeRax(type);
		StoreRax(dst);
	}

	public void EmitNeg(LType type, int dst, int src) {
		LoadRax(src);
		if (type == LType.F32) {
			Bytes(0x35); U32(0x80000000); // xor eax, sign bit
		} else if (type == LType.F64) {
			Bytes(0x49, 0xBB);
			U64(0x8000000000000000UL);
			Bytes(0x4C, 0x31, 0xD8); // xor rax,r11
		} else if (IsSigned(type)) {
			Bytes(0x48, 0xF7, 0xD8); // neg rax
			CanonicalizeRax(type);
		} else {
			throw new NotSupportedException($"Neg is invalid for JIT type {type}.");
		}
		StoreRax(dst);
	}

	public void EmitCompare(OpCode op, LType type, int dst, int left, int right) {
		LoadRax(left);
		LoadR11(right);
		Bytes(0x4C, 0x39, 0xD8); // cmp rax,r11
		byte cc = op switch {
			OpCode.CmpEq => 0x94,
			OpCode.CmpNe => 0x95,
			OpCode.CmpLt => IsSigned(type) ? (byte)0x9C : (byte)0x92,
			OpCode.CmpLe => IsSigned(type) ? (byte)0x9E : (byte)0x96,
			OpCode.CmpGt => IsSigned(type) ? (byte)0x9F : (byte)0x97,
			OpCode.CmpGe => IsSigned(type) ? (byte)0x9D : (byte)0x93,
			_ => throw new NotSupportedException($"Unknown comparison {op}.")
		};
		Bytes(0x0F, cc, 0xC0); // setcc al
		Bytes(0x0F, 0xB6, 0xC0); // movzx eax,al
		StoreRax(dst);
	}

	public void EmitJumpToPc(int targetPc) => EmitJmp(targetPc);

	public void EmitBranch(int conditionRegister, int truePc, int falsePc) {
		Bytes(0x49, 0x83, 0xBD); I32(RegisterBitsOffset(conditionRegister)); Bytes(0x00); // cmp qword [r13+disp],0
		EmitJcc(0x85, truePc); // jne
		EmitJmp(falsePc);
	}

	public void EmitSlow(int pc) {
		if (_windows) {
			Bytes(0x4C, 0x89, 0xE1); // rcx=r12
			Bytes(0xBA); I32(pc);     // edx=pc
			Bytes(0x4D, 0x89, 0xE8); // r8=r13
		} else {
			Bytes(0x4C, 0x89, 0xE7); // rdi=r12
			Bytes(0xBE); I32(pc);     // esi=pc
			Bytes(0x4C, 0x89, 0xEA); // rdx=r13
		}
		MovRaxImm64(_slowHelper);
		Bytes(0xFF, 0xD0);            // call rax
		Bytes(0x85, 0xC0);            // test eax,eax
		EmitJcc(0x85, ErrorLabel);     // jne error
	}

	public void EmitReturn(LType returnType, int src) {
		MovRaxImm64((ulong)returnType);
		Bytes(0x49, 0x89, 0x06); // [r14] = rax
		if (returnType == LType.Void) {
			Bytes(0x49, 0xC7, 0x46, 0x08, 0x00, 0x00, 0x00, 0x00); // bits=0
		} else {
			LoadRax(src);
			Bytes(0x49, 0x89, 0x46, 0x08); // [r14+8]=rax
		}
		EmitJmp(SuccessLabel);
	}

	public void EmitFallthroughError() {
		EmitJmp(ErrorLabel);
		_labels[ErrorLabel] = _code.Count;
		Bytes(0xB8, 0xFF, 0xFF, 0xFF, 0xFF); // eax=-1
		EmitJmp(EpilogueLabel);
		_labels[SuccessLabel] = _code.Count;
		Bytes(0x31, 0xC0);                    // eax=0
		EmitJmp(EpilogueLabel);
		_labels[EpilogueLabel] = _code.Count;
		if (_windows) Bytes(0x48, 0x83, 0xC4, 0x20);
		Bytes(0x41, 0x5E, 0x41, 0x5D, 0x41, 0x5C, 0xC3); // pop r14,r13,r12; ret
	}

	public byte[] Finish() {
		foreach (var patch in _patches) {
			if (!_labels.TryGetValue(patch.Target, out var target))
				throw new InvalidOperationException($"JIT branch target {patch.Target} was not emitted.");
			var relative = checked(target - (patch.DisplacementOffset + 4));
			var bytes = BitConverter.GetBytes(relative);
			for (var i = 0; i < 4; i++) _code[patch.DisplacementOffset + i] = bytes[i];
		}
		return _code.ToArray();
	}

	private void EmitFloatArithmetic(OpCode op, LType type, int dst, int left, int right) {
		var prefix = type == LType.F32 ? (byte)0xF3 : (byte)0xF2;
		Bytes(prefix, 0x41, 0x0F, 0x10, 0x85); I32(RegisterBitsOffset(left));  // xmm0
		Bytes(prefix, 0x41, 0x0F, 0x10, 0x8D); I32(RegisterBitsOffset(right)); // xmm1
		byte opcode = op switch {
			OpCode.Add => 0x58,
			OpCode.Sub => 0x5C,
			OpCode.Mul => 0x59,
			_ => throw new NotSupportedException($"Direct float lowering is not available for {op}.")
		};
		Bytes(prefix, 0x0F, opcode, 0xC1);
		Bytes(prefix, 0x41, 0x0F, 0x11, 0x85);
		I32(RegisterBitsOffset(dst));
	}

	private void LoadRax(int register) {
		Bytes(0x49, 0x8B, 0x85);
		I32(RegisterBitsOffset(register));
	}
	private void LoadR11(int register) {
		Bytes(0x4D, 0x8B, 0x9D);
		I32(RegisterBitsOffset(register));
	}
	private void StoreRax(int register) {
		Bytes(0x49, 0x89, 0x85);
		I32(RegisterBitsOffset(register));
	}

	private void CanonicalizeRax(LType type) {
		switch (type) {
			case LType.I8: Bytes(0x48, 0x0F, 0xBE, 0xC0);
			break;
			case LType.I16: Bytes(0x48, 0x0F, 0xBF, 0xC0);
			break;
			case LType.I32: Bytes(0x48, 0x63, 0xC0);
			break;
			case LType.U8: Bytes(0x0F, 0xB6, 0xC0);
			break;
			case LType.U16: Bytes(0x0F, 0xB7, 0xC0);
			break;
			case LType.U32: Bytes(0x89, 0xC0);
			break;
			case LType.I64:
			case LType.U64:
			case LType.Isize:
			case LType.Usize:
				break;
			default: throw new NotSupportedException($"Cannot canonicalize non-integer JIT type {type}.");
		}
	}

	private void EmitJmp(int target) {
		Bytes(0xE9);
		var offset = _code.Count;
		I32(0);
		_patches.Add((offset, target));
	}

	private void EmitJcc(byte conditionOpcode, int target) {
		Bytes(0x0F, conditionOpcode);
		var offset = _code.Count;
		I32(0);
		_patches.Add((offset, target));
	}

	private void MovRaxImm64(ulong value) {
		Bytes(0x48, 0xB8);
		U64(value);
	}
	private static int RegisterBitsOffset(int register) => checked(register * 16 + 8);
	private static bool IsSigned(LType type) => type is LType.I8 or LType.I16 or LType.I32 or LType.I64 or LType.Isize;
	private static bool IsInteger(LType type) => IsSigned(type) ||
		type is LType.U8 or LType.U16 or LType.U32 or LType.U64 or LType.Usize;
	private static int IntegerWidth(LType type) => type switch {
		LType.I8 or LType.U8 => 8,
		LType.I16 or LType.U16 => 16,
		LType.I32 or LType.U32 => 32,
		LType.I64 or LType.U64 or LType.Isize or LType.Usize => 64,
		_ => throw new NotSupportedException($"Type {type} is not an integer JIT type.")
	};

	private void Bytes(params byte[] bytes) => _code.AddRange(bytes);
	private void I32(int value) => _code.AddRange(BitConverter.GetBytes(value));
	private void U32(uint value) => _code.AddRange(BitConverter.GetBytes(value));
	private void U64(ulong value) => _code.AddRange(BitConverter.GetBytes(value));
}
