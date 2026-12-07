using System.Text;

namespace Lumine;

public sealed class LumineVm : IDisposable {
	private readonly LumineAssembly _module;
	private readonly LumineHost _host;
	private readonly LumineLoadContext _loadContext;
	private readonly HashSet<LumineAssembly> _validatedModules = [];
	private readonly Dictionary<(LumineAssembly Module, int StringIndex), ulong> _stringLiterals = new();
	// Owned by this VM, never shared across concurrent forks or independent instances.
	private readonly Dictionary<(LumineAssembly Module, int Index), ulong> _globalAddresses = new();
	private readonly Dictionary<(LumineAssembly Module, int StringIndex), ulong> _cStringLiterals = new();
	private readonly bool _ownsServices;
	private readonly LumineExecutionController _execution;
	private readonly List<LValue[]> _activeRegisterFiles = [];
	private readonly HashSet<ulong> _hostGcRoots = [];
	private ulong _nextGcBytes;

	public LumineAssembly Module => _module;
	public LumineHost Host => _host;
	public LumineLoadContext LoadContext => _loadContext;
	public LumineMemory Memory { get; }
	public LumineRuntimeServices Services { get; }
	public LumineSecurityPolicy SecurityPolicy { get; }
	// The interpreted call path consumes managed stack for every bytecode frame.
	// The historical 4096-frame default can overflow the host stack before a
	// LumineTrap is reached on Windows. Enforce a process-safe upper bound even
	// when a caller requests an excessively large depth through an embedding API.
	public const int MaximumSafeCallDepth = 128;
	private int _maxCallDepth = MaximumSafeCallDepth;
	public int MaxCallDepth {
		get => _maxCallDepth;
		set => _maxCallDepth = value > 0
			? Math.Min(value, MaximumSafeCallDepth)
			: throw new ArgumentOutOfRangeException(nameof(value), "MaxCallDepth must be positive.");
	}
	public LumineExecutionLimits ExecutionLimits {
		get => _execution.Limits;
		set => _execution.Limits = value;
	}
	public LumineExecutionStatistics LastExecutionStatistics => _execution.LastStatistics;
	public bool InterruptRequested => _execution.InterruptRequested;
	public LumineGcStatistics LastGcStatistics { get; private set; }
	public ulong ManagedGcThresholdBytes { get; set; }
	private int _disposed;

	public LumineVm(
		LumineAssembly module,
		LumineHost? host = null,
		LumineMemory? memory = null,
		LumineLoadContext? loadContext = null,
		LumineRuntimeServices? services = null,
		bool ownsServices = true,
		LumineSecurityPolicy? securityPolicy = null,
		LumineExecutionLimits executionLimits = default) {
		_module = module;
		_host = host ?? LumineHost.CreateDefault();
		Memory = memory ?? new LumineMemory();
		ManagedGcThresholdBytes = Math.Clamp(Memory.MaxBytes / 8, 256UL * 1024UL, 16UL * 1024UL * 1024UL);
		_nextGcBytes = ManagedGcThresholdBytes;
		Services = services ?? new LumineRuntimeServices();
		_ownsServices = services is null || ownsServices;
		_execution = new LumineExecutionController(executionLimits);
		SecurityPolicy = securityPolicy ?? loadContext?.SecurityPolicy ?? LumineSecurityPolicy.Trusted();
		_loadContext = loadContext ?? new LumineLoadContext(module.Location is null ? null : Path.GetDirectoryName(module.Location), SecurityPolicy);
		if (!ReferenceEquals(_loadContext.SecurityPolicy, SecurityPolicy))
			throw new ArgumentException("LumineVm and LumineLoadContext must use the same security policy instance.",
				nameof(loadContext));
		_loadContext.Load(module);
		ValidateModule(module);
	}

	public LValue Run(params LValue[] args) {
		if (_module.Kind != LumineAssemblyKind.Executable || _module.EntryFunction == LumineAssembly.NoEntryPoint)
			throw new LumineTrap($"Assembly '{_module.Name}' is not executable.");
		return Invoke(_module, _module.EntryFunction, args, 0);
	}

	public LValue Invoke(int functionIndex, ReadOnlySpan<LValue> args) => Invoke(_module, functionIndex, args, 0);

	internal LValue InvokeInterpreted(LumineAssembly module, int functionIndex, ReadOnlySpan<LValue> args,
		int depth = 0) =>
		Invoke(module, functionIndex, args, depth);

	/// <summary>
	/// Creates an execution-isolated VM for Task/Thread jobs. The child receives a fresh
	/// virtual address space but shares the process-safe runtime services (task/channel/
	/// actor/managed-handle registries) and host bindings. This avoids concurrent access to
	/// one interpreter memory arena while keeping opaque 0.1.0 handles interoperable.
	/// </summary>
	internal LumineVm ForkForConcurrentExecution() {
		var context = new LumineLoadContext(_module.Location is null ? null : Path.GetDirectoryName(_module.Location),
			SecurityPolicy);
		context.Resolving = (name, version) => {
			if (_loadContext.TryGetAssembly(name, out var loaded) && (version is null ||
				loaded.Version == version.Value))
				return loaded;
			return _loadContext.Resolving?.Invoke(name, version);
		};
		return new LumineVm(_module, _host, new LumineMemory(maxBytes: Memory.MaxBytes), context, Services,
			ownsServices: false, securityPolicy: SecurityPolicy, executionLimits: ExecutionLimits) {
			MaxCallDepth = MaxCallDepth,
			ManagedGcThresholdBytes = ManagedGcThresholdBytes,
		};
	}

	public void RequestInterrupt() => _execution.RequestInterrupt();
	public void ClearInterrupt() => _execution.ClearInterrupt();

	internal IDisposable EnterExecution(int depth) => _execution.Enter(depth);
	internal void ExecutionCheckpoint(int pc, ulong instructionCost = 1) => _execution.Checkpoint(pc, instructionCost);
	internal void ConsumeHostCall() => _execution.ConsumeHostCall();
	internal void ConsumeAllocation() => _execution.ConsumeAllocation();

	private ulong GetGlobalAddress(LumineAssembly assembly, int index) {
		index = CheckedIndex(index, assembly.Globals.Length, "global");
		var key = (assembly, index);
		if (_globalAddresses.TryGetValue(key, out var address)) return address;
		var global = assembly.Globals[index];
		var value = global.InitialValue;
		// Memory quota and allocation accounting apply equally to statics.
		var bytes = value.Type switch {
			LType.Bool or LType.I8 or LType.U8 => 1UL,
			LType.I16 or LType.U16 => 2UL,
			LType.I32 or LType.U32 or LType.F32 => 4UL,
			_ => 8UL
		};
		if (global.StorageBytes > 0) bytes = checked((ulong)global.StorageBytes);
		if (global.StorageBytes > 0 && global.StorageAlignment > 1) {
			var align = checked((ulong)global.StorageAlignment);
			var allocation = AllocateScriptMemory(checked(bytes + align - 1));
			address = checked((allocation + align - 1) & ~(align - 1));
		} else address = AllocateScriptMemory(bytes);
		if (global.StorageBytes > 0) {
			// Fresh VM allocations are zero-filled; fixed-size initializers may
			// overlay them without exposing unmanaged host memory.
			if (global.InitialBytes is { Length: > 0 } data) Memory.Write(address, data);
		} else Memory.Store(address, value);
		_globalAddresses.Add(key, address);
		return address;
	}

	private ulong AllocateScriptMemory(ulong size) {
		ConsumeAllocation();
		return Memory.Alloc(size);
	}

	private ulong AllocateFrameMemory(ulong size) {
		ConsumeAllocation();
		return Memory.AllocFrame(size);
	}

	private ulong AllocateManagedMemory(ulong size, LValue[]? additionalRegisters = null) {
		ConsumeAllocation();
		if (Memory.ManagedBytes >= _nextGcBytes)
			CollectGarbage(additionalRegisters);

		try {
			var pointer = Memory.AllocManaged(size);
			if (Memory.ManagedBytes >= _nextGcBytes)
				_nextGcBytes = Math.Min(Memory.MaxBytes, Math.Max(ManagedGcThresholdBytes,
					checked(Memory.ManagedBytes * 2)));
			return pointer;
		} catch (LumineTrap ex) when (ex.Message.Contains("memory quota", StringComparison.OrdinalIgnoreCase)) {
			CollectGarbage(additionalRegisters);
			return Memory.AllocManaged(size);
		}
	}

	/// <summary>Runs a full managed collection using active VM frames and host-pinned roots.</summary>
	public LumineGcStatistics CollectGarbage() => CollectGarbage(null);

	private LumineGcStatistics CollectGarbage(LValue[]? additionalRegisters) {
		var roots = new List<ulong>(_hostGcRoots.Count + 64);
		roots.AddRange(_hostGcRoots);
		roots.AddRange(Services.SnapshotManagedObjectRoots());
		foreach (var registers in _activeRegisterFiles) {
			foreach (var value in registers)
				if (value.Type == LType.Ptr && value.Bits != 0) roots.Add(value.Bits);
		}
		if (additionalRegisters is not null) {
			foreach (var value in additionalRegisters)
				if (value.Type == LType.Ptr && value.Bits != 0) roots.Add(value.Bits);
		}

		LastGcStatistics = Memory.CollectManaged(roots);
		_nextGcBytes = Math.Min(Memory.MaxBytes, Math.Max(ManagedGcThresholdBytes, checked(Math.Max(1UL,
			Memory.ManagedBytes) * 2)));
		return LastGcStatistics;
	}

	/// <summary>Protects a managed object referenced only by the host between VM calls.</summary>
	public void PinManagedRoot(ulong pointer) {
		if (pointer != 0) _hostGcRoots.Add(pointer);
	}

	public void UnpinManagedRoot(ulong pointer) => _hostGcRoots.Remove(pointer);

	private ulong MaterializeStringLiteral(LumineAssembly module, int stringIndex) {
		stringIndex = CheckedIndex(stringIndex, module.Strings.Length, "string literal");
		var key = (module, stringIndex);
		if (_stringLiterals.TryGetValue(key, out var existing))
			return existing;

		var text = module.Strings[stringIndex];
		ulong data;
		ulong length;
		switch (module.Abi.StringAbi) {
			case "cyber.string.ascii.v1":
			{
				var units = text.Select(ch => ch <= 0x7f ? (byte)ch : throw new LumineTrap("ASCII string literal contains a non-ASCII character.")).ToArray();
				length = (ulong)units.Length;
				data = AllocateScriptMemory(length);
				for (var i = 0; i < units.Length; i++) Memory.Store(data + (ulong)i, LValue.U8(units[i]));
				break;
			}
			case "cyber.string.utf8.v1":
			{
				var units = Encoding.UTF8.GetBytes(text);
				length = (ulong)units.Length;
				data = AllocateScriptMemory(length);
				for (var i = 0; i < units.Length; i++) Memory.Store(data + (ulong)i, LValue.U8(units[i]));
				break;
			}
			case "cyber.string.utf16.v1":
			{
				length = (ulong)text.Length;
				data = AllocateScriptMemory(checked(length * 2));
				for (var i = 0; i < text.Length; i++) Memory.Store(data + checked((ulong)i * 2), LValue.U16(text[i]));
				break;
			}
			case "cyber.string.utf32.v1":
			{
				var units = text.EnumerateRunes().Select(rune => (uint)rune.Value).ToArray();
				length = (ulong)units.Length;
				data = AllocateScriptMemory(checked(length * 4));
				for (var i = 0; i < units.Length; i++) Memory.Store(data + checked((ulong)i * 4), LValue.U32(units[i]));
				break;
			}
			default:
				throw new LumineTrap($"StringLiteral requires a standard Cyber String ABI; got '{module.Abi.StringAbi}'.");
		}

		var value = AllocateScriptMemory(24);
		Memory.Store(value, LValue.Ptr(data));
		Memory.Store(value + 8, LValue.Usize(length));
		Memory.Store(value + 16, LValue.Usize(length));
		_stringLiterals.Add(key, value);
		return value;
	}


	public ulong MaterializeHostString(LumineAssembly module, string text) {
		text ??= string.Empty;
		ulong data;
		ulong length;
		switch (module.Abi.StringAbi) {
			case "cyber.string.ascii.v1":
			{
				var units = text.Select(ch => ch <= 0x7f ? (byte)ch : throw new LumineTrap("ASCII host string contains a non-ASCII character.")).ToArray();
				length = (ulong)units.Length;
				data = AllocateScriptMemory(Math.Max(1UL, length));
				Memory.Write(data, units);
				break;
			}
			case "cyber.string.utf8.v1":
			{
				var units = Encoding.UTF8.GetBytes(text);
				length = (ulong)units.Length;
				data = AllocateScriptMemory(Math.Max(1UL, length));
				Memory.Write(data, units);
				break;
			}
			case "cyber.string.utf16.v1":
			{
				length = (ulong)text.Length;
				data = AllocateScriptMemory(Math.Max(2UL, checked(length * 2)));
				for (var i = 0; i < text.Length; i++) Memory.Store(data + checked((ulong)i * 2), LValue.U16(text[i]));
				break;
			}
			case "cyber.string.utf32.v1":
			{
				var units = text.EnumerateRunes().Select(rune => (uint)rune.Value).ToArray();
				length = (ulong)units.Length;
				data = AllocateScriptMemory(Math.Max(4UL, checked(length * 4)));
				for (var i = 0; i < units.Length; i++) Memory.Store(data + checked((ulong)i * 4), LValue.U32(units[i]));
				break;
			}
			default:
				throw new LumineTrap($"Host string materialization requires a standard Cyber String ABI; got '{module.Abi.StringAbi}'.");
		}

		var value = AllocateScriptMemory(24);
		Memory.Store(value, LValue.Ptr(data));
		Memory.Store(value + 8, LValue.Usize(length));
		Memory.Store(value + 16, LValue.Usize(length));
		return value;
	}

	private ulong MaterializeCStringLiteral(LumineAssembly module, int stringIndex) {
		stringIndex = CheckedIndex(stringIndex, module.Strings.Length, "C string literal");
		var key = (module, stringIndex);
		if (_cStringLiterals.TryGetValue(key, out var existing))
			return existing;

		var bytes = Encoding.UTF8.GetBytes(module.Strings[stringIndex]);
		var pointer = AllocateScriptMemory(checked((ulong)bytes.Length + 1UL));
		for (var i = 0; i < bytes.Length; i++)
			Memory.Store(pointer + (ulong)i, LValue.U8(bytes[i]));
		Memory.Store(pointer + (ulong)bytes.Length, LValue.U8(0));
		_cStringLiterals.Add(key, pointer);
		return pointer;
	}

	public int ResolveExport(string name, params LType[] parameterTypes) {
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(parameterTypes);

		var match = -1;
		for (var index = 0; index < _module.Functions.Length; index++) {
			var function = _module.Functions[index];
			if (!function.IsExported || !string.Equals(function.Name, name, StringComparison.Ordinal)) continue;
			if (function.ParameterTypes.Length != parameterTypes.Length) continue;

			var signatureMatches = true;
			for (var parameterIndex = 0; parameterIndex < parameterTypes.Length; parameterIndex++) {
				if (function.ParameterTypes[parameterIndex] == parameterTypes[parameterIndex]) continue;
				signatureMatches = false;
				break;
			}

			if (!signatureMatches) continue;
			if (match >= 0)
				throw new LumineTrap($"Ambiguous exported function '{_module.Name}::{name}' with signature ({string.Join(", ", parameterTypes)}).");
			match = index;
		}

		if (match < 0)
			throw new LumineTrap($"Could not resolve exported function '{_module.Name}::{name}' with signature ({string.Join(", ", parameterTypes)}).");
		return match;
	}

	public LValue InvokeExport(string name, params LValue[] args) {
		ArgumentNullException.ThrowIfNull(args);
		var parameterTypes = new LType[args.Length];
		for (var i = 0; i < args.Length; i++) parameterTypes[i] = args[i].Type;
		return Invoke(_module, ResolveExport(name, parameterTypes), args, 0);
	}

	private LValue Invoke(LumineAssembly module, int functionIndex, ReadOnlySpan<LValue> args, int depth) {
		using var execution = EnterExecution(depth);
		ExecutionCheckpoint(-1, 0);
		ValidateModule(module);
		if ((uint)functionIndex >= (uint)module.Functions.Length)
			throw new LumineTrap($"Invalid function index {functionIndex}.");
		if (depth >= MaxCallDepth)
			throw new LumineTrap("Maximum Lumine VM call depth exceeded.");

		var function = module.Functions[functionIndex];
		if (args.Length != function.ParameterTypes.Length)
			throw new LumineTrap($"Function '{function.Name}' expected {function.ParameterTypes.Length} args, got {args.Length}.");

		var registers = new LValue[function.RegisterTypes.Length];
		for (var i = 0; i < registers.Length; i++)
			registers[i] = Zero(function.RegisterTypes[i]);

		for (var i = 0; i < args.Length; i++) {
			RequireType(args[i], function.ParameterTypes[i], $"argument {i} of {function.Name}");
			registers[i] = args[i];
		}

		_activeRegisterFiles.Add(registers);
		var frameAllocations = new List<ulong>();
		try {
		var pc = 0;
		while ((uint)pc < (uint)function.Code.Length) {
			var instructionPc = pc;
			ExecutionCheckpoint(instructionPc);
			var ins = function.Code[pc++];

			switch (ins.Op) {
				case OpCode.Nop:
					break;

				case OpCode.Const:
					Write(registers, function, ins.A, module.Constants[CheckedIndex(ins.B, module.Constants.Length,
						"constant")]);
					break;

				case OpCode.Move:
					Write(registers, function, ins.A, Read(registers, ins.B));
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
					Write(registers, function, ins.A, Binary(ins.Op, Read(registers, ins.B), Read(registers, ins.C)));
					break;

				case OpCode.Neg:
					Write(registers, function, ins.A, Neg(Read(registers, ins.B)));
					break;

				case OpCode.CmpEq:
				case OpCode.CmpNe:
				case OpCode.CmpLt:
				case OpCode.CmpLe:
				case OpCode.CmpGt:
				case OpCode.CmpGe:
					Write(registers, function, ins.A, LValue.Bool(Compare(ins.Op, Read(registers, ins.B),
						Read(registers, ins.C))));
					break;

				case OpCode.Convert:
					Write(registers, function, ins.A, Convert(Read(registers, ins.B), function.RegisterTypes[ins.A]));
					break;

				case OpCode.Jump:
					pc = CheckedPc(ins.A, function);
					break;

				case OpCode.Branch:
					pc = Read(registers, ins.A).AsBool()
						? CheckedPc(ins.B, function)
						: CheckedPc(ins.C, function);
					break;

				case OpCode.Call:
				{
					var calleeIndex = CheckedIndex(ins.B, module.Functions.Length, "function");
					var callee = module.Functions[calleeIndex];
					if (ins.D != callee.ParameterTypes.Length)
						throw new LumineTrap($"Call to '{callee.Name}' has wrong argument count.");
					var callArgs = CopyArgs(registers, ins.C, ins.D);
					var result = Invoke(module, calleeIndex, callArgs, depth + 1);
					WriteCallResult(registers, function, ins.A, callee.ReturnType, result);
					break;
				}

				case OpCode.CallExternal:
				{
					var importIndex = CheckedIndex(ins.B, module.FunctionImports.Length, "function import");
					var import = module.FunctionImports[importIndex];
					if (ins.D != import.ParameterTypes.Length)
						throw new LumineTrap($"External call to '{import.AssemblyName}::{import.FunctionName}' has wrong argument count.");
					var callArgs = CopyArgs(registers, ins.C, ins.D);
					for (var i = 0; i < callArgs.Length; i++)
						RequireType(callArgs[i], import.ParameterTypes[i],
							$"argument {i} of import {import.AssemblyName}::{import.FunctionName}");

					var target = _loadContext.ResolveFunction(module, import);
					var result = Invoke(target.Assembly, target.FunctionIndex, callArgs, depth + 1);
					RequireType(result, import.ReturnType,
						$"return of import {import.AssemblyName}::{import.FunctionName}");
					WriteCallResult(registers, function, ins.A, import.ReturnType, result);
					break;
				}

				case OpCode.CallHost:
				{
					var importIndex = CheckedIndex(ins.B, module.HostImports.Length, "host import");
					var import = module.HostImports[importIndex];
					if (ins.D != import.ParameterTypes.Length)
						throw new LumineTrap($"Host call '{import.Name}' has wrong argument count.");
					var callArgs = CopyArgs(registers, ins.C, ins.D);
					for (var i = 0; i < callArgs.Length; i++)
						RequireType(callArgs[i], import.ParameterTypes[i], $"argument {i} of import {import.Name}");
					SecurityPolicy.DemandHostImport(import.Name);
					ConsumeHostCall();
					var result = _host.TryResolveContextual(import.Name, out var contextual)
						? contextual(this, module, callArgs)
						: _host.Resolve(import.Name)(callArgs);
					RequireType(result, import.ReturnType, $"return of import {import.Name}");
					WriteCallResult(registers, function, ins.A, import.ReturnType, result);
					break;
				}

				case OpCode.Return:
				{
					if (function.ReturnType == LType.Void) {
						if (ins.A != -1)
							throw new LumineTrap($"Void function '{function.Name}' returned a value.");
						return LValue.Void;
					}

					if (ins.A < 0)
						throw new LumineTrap($"Function '{function.Name}' must return {function.ReturnType}.");
					var result = Read(registers, ins.A);
					RequireType(result, function.ReturnType, $"return of {function.Name}");
					return result;
				}

				case OpCode.Alloc:
				{
					var size = ToUsize(Read(registers, ins.B));
					Write(registers, function, ins.A, LValue.Ptr(AllocateScriptMemory(size)));
					break;
				}

				case OpCode.ManagedAlloc:
				{
					var size = ToUsize(Read(registers, ins.B));
					Write(registers, function, ins.A, LValue.Ptr(AllocateManagedMemory(size)));
					break;
				}

				case OpCode.StackAlloc:
				{
					var size = ToUsize(Read(registers, ins.B));
					var pointer = AllocateFrameMemory(size);
					frameAllocations.Add(pointer);
					Write(registers, function, ins.A, LValue.Ptr(pointer));
					break;
				}

				case OpCode.StringLiteral:
					Write(registers, function, ins.A, LValue.Ptr(MaterializeStringLiteral(module, ins.B)));
					break;

				case OpCode.CStringLiteral:
					Write(registers, function, ins.A, LValue.Ptr(MaterializeCStringLiteral(module, ins.B)));
					break;

				case OpCode.Free:
					Memory.Free(RequirePtr(Read(registers, ins.A)));
					break;

				case OpCode.PtrAdd:
				{
					var ptr = RequirePtr(Read(registers, ins.B));
					var offset = ToSignedOffset(Read(registers, ins.C));
					ulong result;
					checked {
						result = offset >= 0
							? ptr + (ulong)offset
							: ptr - (ulong)(-offset);
					}
					Write(registers, function, ins.A, LValue.Ptr(result));
					break;
				}

				case OpCode.GlobalAddress:
					Write(registers, function, ins.A, LValue.Ptr(GetGlobalAddress(module, ins.B)));
					break;

				case OpCode.Load:
				{
					var ptr = RequirePtr(Read(registers, ins.B));
					var dstType = function.RegisterTypes[ins.A];
					Write(registers, function, ins.A, Memory.Load(ptr, dstType));
					break;
				}

				case OpCode.Store:
					Memory.Store(RequirePtr(Read(registers, ins.A)), Read(registers, ins.B));
					break;

				case OpCode.MemCopy:
					Memory.Copy(
						RequirePtr(Read(registers, ins.A)),
						RequirePtr(Read(registers, ins.B)),
						ToUsize(Read(registers, ins.C)));
					break;

				case OpCode.MemSet:
					Memory.Fill(
						RequirePtr(Read(registers, ins.A)),
						unchecked((byte)Read(registers, ins.B).Bits),
						ToUsize(Read(registers, ins.C)));
					break;

				case OpCode.Trap:
					throw new LumineTrap(module.Strings[CheckedIndex(ins.A, module.Strings.Length, "string")]);

				default:
					throw new LumineTrap($"Unknown opcode {ins.Op}.");
			}
		}

		throw new LumineTrap($"Function '{function.Name}' reached end of code without Return.");
		} finally {
			for (var i = frameAllocations.Count - 1; i >= 0; i--)
				Memory.TryFreeFrameAllocation(frameAllocations[i]);
			if (_activeRegisterFiles.Count != 0 && ReferenceEquals(_activeRegisterFiles[^1], registers))
				_activeRegisterFiles.RemoveAt(_activeRegisterFiles.Count - 1);
			else
				_activeRegisterFiles.Remove(registers);
		}
	}

	internal void ValidateForJit(LumineAssembly module) => ValidateModule(module);

	internal void ExecuteJitSlowInstruction(
		LumineAssembly module,
		int functionIndex,
		int pc,
		LValue[] registers,
		List<ulong> frameAllocations,
		int depth,
		LumineJitCallDispatcher dispatcher) {
		ArgumentNullException.ThrowIfNull(registers);
		ArgumentNullException.ThrowIfNull(frameAllocations);
		ArgumentNullException.ThrowIfNull(dispatcher);
		ValidateModule(module);
		if ((uint)functionIndex >= (uint)module.Functions.Length)
			throw new LumineTrap($"Invalid function index {functionIndex}.");
		if (depth >= MaxCallDepth)
			throw new LumineTrap("Maximum Lumine VM call depth exceeded.");

		var function = module.Functions[functionIndex];
		if ((uint)pc >= (uint)function.Code.Length)
			throw new LumineTrap($"Invalid JIT slow-path pc {pc} in '{function.Name}'.");
		if (registers.Length != function.RegisterTypes.Length)
			throw new LumineTrap($"JIT register file mismatch in '{function.Name}'.");

		var ins = function.Code[pc];
		switch (ins.Op) {
			case OpCode.Div:
			case OpCode.Rem:
				Write(registers, function, ins.A, Binary(ins.Op, Read(registers, ins.B), Read(registers, ins.C)));
				return;

			case OpCode.CmpEq:
			case OpCode.CmpNe:
			case OpCode.CmpLt:
			case OpCode.CmpLe:
			case OpCode.CmpGt:
			case OpCode.CmpGe:
				Write(registers, function, ins.A, LValue.Bool(Compare(ins.Op, Read(registers, ins.B),
					Read(registers, ins.C))));
				return;

			case OpCode.Convert:
				Write(registers, function, ins.A, Convert(Read(registers, ins.B), function.RegisterTypes[ins.A]));
				return;

			case OpCode.Call:
			{
				var calleeIndex = CheckedIndex(ins.B, module.Functions.Length, "function");
				var callee = module.Functions[calleeIndex];
				if (ins.D != callee.ParameterTypes.Length)
					throw new LumineTrap($"Call to '{callee.Name}' has wrong argument count.");
				var callArgs = CopyArgs(registers, ins.C, ins.D);
				var result = dispatcher(module, calleeIndex, callArgs, depth + 1);
				WriteCallResult(registers, function, ins.A, callee.ReturnType, result);
				return;
			}

			case OpCode.CallExternal:
			{
				var importIndex = CheckedIndex(ins.B, module.FunctionImports.Length, "function import");
				var import = module.FunctionImports[importIndex];
				if (ins.D != import.ParameterTypes.Length)
					throw new LumineTrap($"External call to '{import.AssemblyName}::{import.FunctionName}' has wrong argument count.");
				var callArgs = CopyArgs(registers, ins.C, ins.D);
				for (var i = 0; i < callArgs.Length; i++)
					RequireType(callArgs[i], import.ParameterTypes[i],
						$"argument {i} of import {import.AssemblyName}::{import.FunctionName}");

				var target = _loadContext.ResolveFunction(module, import);
				var result = dispatcher(target.Assembly, target.FunctionIndex, callArgs, depth + 1);
				RequireType(result, import.ReturnType,
					$"return of import {import.AssemblyName}::{import.FunctionName}");
				WriteCallResult(registers, function, ins.A, import.ReturnType, result);
				return;
			}

			case OpCode.CallHost:
			{
				var importIndex = CheckedIndex(ins.B, module.HostImports.Length, "host import");
				var import = module.HostImports[importIndex];
				if (ins.D != import.ParameterTypes.Length)
					throw new LumineTrap($"Host call '{import.Name}' has wrong argument count.");
				var callArgs = CopyArgs(registers, ins.C, ins.D);
				for (var i = 0; i < callArgs.Length; i++)
					RequireType(callArgs[i], import.ParameterTypes[i], $"argument {i} of import {import.Name}");
				SecurityPolicy.DemandHostImport(import.Name);
				ConsumeHostCall();
				var result = _host.TryResolveContextual(import.Name, out var contextual)
					? contextual(this, module, callArgs)
					: _host.Resolve(import.Name)(callArgs);
				RequireType(result, import.ReturnType, $"return of import {import.Name}");
				WriteCallResult(registers, function, ins.A, import.ReturnType, result);
				return;
			}

			case OpCode.Alloc:
				Write(registers, function, ins.A, LValue.Ptr(AllocateScriptMemory(ToUsize(Read(registers, ins.B)))));
				return;

			case OpCode.ManagedAlloc:
				Write(registers, function, ins.A, LValue.Ptr(AllocateManagedMemory(ToUsize(Read(registers, ins.B)),
					registers)));
				return;

			case OpCode.StackAlloc:
			{
				var pointer = AllocateFrameMemory(ToUsize(Read(registers, ins.B)));
				frameAllocations.Add(pointer);
				Write(registers, function, ins.A, LValue.Ptr(pointer));
				return;
			}

			case OpCode.StringLiteral:
				Write(registers, function, ins.A, LValue.Ptr(MaterializeStringLiteral(module, ins.B)));
				return;

			case OpCode.CStringLiteral:
				Write(registers, function, ins.A, LValue.Ptr(MaterializeCStringLiteral(module, ins.B)));
				return;

			case OpCode.Free:
				Memory.Free(RequirePtr(Read(registers, ins.A)));
				return;

			case OpCode.PtrAdd:
			{
				var ptr = RequirePtr(Read(registers, ins.B));
				var offset = ToSignedOffset(Read(registers, ins.C));
				ulong result;
				checked {
					result = offset >= 0 ? ptr + (ulong)offset : ptr - (ulong)(-offset);
				}
				Write(registers, function, ins.A, LValue.Ptr(result));
				return;
			}

			case OpCode.GlobalAddress:
				Write(registers, function, ins.A, LValue.Ptr(GetGlobalAddress(module, ins.B)));
				return;

			case OpCode.Load:
			{
				var ptr = RequirePtr(Read(registers, ins.B));
				Write(registers, function, ins.A, Memory.Load(ptr, function.RegisterTypes[ins.A]));
				return;
			}

			case OpCode.Store:
				Memory.Store(RequirePtr(Read(registers, ins.A)), Read(registers, ins.B));
				return;

			case OpCode.MemCopy:
				Memory.Copy(
					RequirePtr(Read(registers, ins.A)),
					RequirePtr(Read(registers, ins.B)),
					ToUsize(Read(registers, ins.C)));
				return;

			case OpCode.MemSet:
				Memory.Fill(
					RequirePtr(Read(registers, ins.A)),
					unchecked((byte)Read(registers, ins.B).Bits),
					ToUsize(Read(registers, ins.C)));
				return;

			case OpCode.Trap:
				throw new LumineTrap(module.Strings[CheckedIndex(ins.A, module.Strings.Length, "string")]);

			default:
				throw new LumineTrap($"Opcode {ins.Op} is not a JIT slow-path instruction.");
		}
	}

	private static LValue[] CopyArgs(LValue[] registers, int first, int count) {
		if (first < 0 || count < 0 || first > registers.Length - count)
			throw new LumineTrap("Call argument register range is out of bounds.");
		var args = new LValue[count];
		Array.Copy(registers, first, args, 0, count);
		return args;
	}

	private static void WriteCallResult(LValue[] regs, LFunction current, int dst, LType returnType, LValue result) {
		if (returnType == LType.Void) {
			if (dst != -1)
				throw new LumineTrap("Void call must use destination register -1.");
			return;
		}

		if (dst < 0)
			throw new LumineTrap("Non-void call requires a destination register.");
		Write(regs, current, dst, result);
	}

	private static LValue Binary(OpCode op, LValue a, LValue b) {
		if (a.Type != b.Type)
			throw new LumineTrap($"Binary operands must have the same type, got {a.Type} and {b.Type}.");

		var type = a.Type;
		if (type is LType.F32 or LType.F64) {
			var x = a.AsF64();
			var y = b.AsF64();
			var value = op switch {
				OpCode.Add => x + y,
				OpCode.Sub => x - y,
				OpCode.Mul => x * y,
				OpCode.Div => x / y,
				OpCode.Rem => x % y,
				_ => throw new LumineTrap($"Opcode {op} is not valid for floating-point values.")
			};
			return type == LType.F32 ? LValue.F32((float)value) : LValue.F64(value);
		}

		if (!IsInteger(type))
			throw new LumineTrap($"Opcode {op} requires numeric/integer operands, got {type}.");

		var bits = Width(type);
		var mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
		var xRaw = a.Bits & mask;
		var yRaw = b.Bits & mask;
		ulong raw = op switch {
			OpCode.Add => unchecked(xRaw + yRaw),
			OpCode.Sub => unchecked(xRaw - yRaw),
			OpCode.Mul => unchecked(xRaw * yRaw),
			OpCode.Div => IsSigned(type)
				? unchecked((ulong)SignedDiv(SignExtend(xRaw, bits), SignExtendNonZero(yRaw, bits)))
				: xRaw / RequireNonZero(yRaw),
			OpCode.Rem => IsSigned(type)
				? unchecked((ulong)SignedRem(SignExtend(xRaw, bits), SignExtendNonZero(yRaw, bits)))
				: xRaw % RequireNonZero(yRaw),
			OpCode.BitAnd => xRaw & yRaw,
			OpCode.BitOr => xRaw | yRaw,
			OpCode.BitXor => xRaw ^ yRaw,
			OpCode.Shl => xRaw << (int)(yRaw & (ulong)(bits - 1)),
			OpCode.Shr => IsSigned(type)
				? unchecked((ulong)(SignExtend(xRaw, bits) >> (int)(yRaw & (ulong)(bits - 1))))
				: xRaw >> (int)(yRaw & (ulong)(bits - 1)),
			_ => throw new LumineTrap($"Unsupported binary opcode {op}.")
		};

		return NormalizeInteger(type, raw);
	}

	private static LValue Neg(LValue value) {
		if (value.Type == LType.F32) return LValue.F32(-(float)value.AsF64());
		if (value.Type == LType.F64) return LValue.F64(-value.AsF64());
		if (!IsSigned(value.Type)) throw new LumineTrap($"Neg requires a signed numeric value, got {value.Type}.");
		var bits = Width(value.Type);
		var mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
		var raw = unchecked((ulong)-SignExtend(value.Bits & mask, bits));
		return NormalizeInteger(value.Type, raw);
	}

	/// <summary>
	/// Canonicalizes integer register values after arithmetic.  Narrow signed values
	/// use the same sign-extended 64-bit representation as the LValue factories and
	/// LumineMemory.Load.  Without this, e.g. an i32 -7 produced by Neg had Bits
	/// 0x00000000FFFFFFF9 while the same i32 loaded from memory had
	/// 0xFFFFFFFFFFFFFFF9, making equality depend on where the value came from.
	/// </summary>
	private static LValue NormalizeInteger(LType type, ulong raw) {
		var bits = Width(type);
		var mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
		raw &= mask;

		return type switch {
			LType.I8 => LValue.I8(unchecked((sbyte)raw)),
			LType.I16 => LValue.I16(unchecked((short)raw)),
			LType.I32 => LValue.I32(unchecked((int)raw)),
			LType.I64 => LValue.I64(unchecked((long)raw)),
			LType.Isize => LValue.Isize(unchecked((long)raw)),
			LType.U8 => LValue.U8(unchecked((byte)raw)),
			LType.U16 => LValue.U16(unchecked((ushort)raw)),
			LType.U32 => LValue.U32(unchecked((uint)raw)),
			LType.U64 => LValue.U64(raw),
			LType.Usize => LValue.Usize(raw),
			_ => throw new LumineTrap($"Type {type} is not an integer type.")
		};
	}

	private static bool Compare(OpCode op, LValue a, LValue b) {
		if (a.Type != b.Type)
			throw new LumineTrap($"Comparison operands must have same type, got {a.Type} and {b.Type}.");

		if (op is OpCode.CmpEq or OpCode.CmpNe) {
			// Compare the typed value, not the backing 64-bit representation.  This
			// also makes equality robust when reading older/non-canonical bytecode
			// values produced before integer register canonicalization was enforced.
			var eq = a.Type switch {
				LType.F32 or LType.F64 => a.AsF64() == b.AsF64(),
				LType.Bool => a.AsBool() == b.AsBool(),
				_ when IsSigned(a.Type) => a.AsI64() == b.AsI64(),
				_ when IsUnsigned(a.Type) || a.Type == LType.Ptr => a.AsU64() == b.AsU64(),
				_ => a.Bits == b.Bits
			};
			return op == OpCode.CmpEq ? eq : !eq;
		}

		if (a.Type is LType.F32 or LType.F64) {
			var x = a.AsF64();
			var y = b.AsF64();
			return op switch {
				OpCode.CmpLt => x < y,
				OpCode.CmpLe => x <= y,
				OpCode.CmpGt => x > y,
				OpCode.CmpGe => x >= y,
				_ => throw new LumineTrap($"Invalid comparison opcode {op}.")
			};
		}

		int cmp;
		if (IsSigned(a.Type))
			cmp = a.AsI64().CompareTo(b.AsI64());
		else if (IsUnsigned(a.Type) || a.Type == LType.Ptr)
			cmp = a.AsU64().CompareTo(b.AsU64());
		else
			throw new LumineTrap($"Ordered comparison is not valid for {a.Type}.");

		return op switch {
			OpCode.CmpLt => cmp < 0,
			OpCode.CmpLe => cmp <= 0,
			OpCode.CmpGt => cmp > 0,
			OpCode.CmpGe => cmp >= 0,
			_ => throw new LumineTrap($"Invalid comparison opcode {op}.")
		};
	}

	private static LValue Convert(LValue value, LType target) {
		if (value.Type == target) return value;

		if (target == LType.Bool)
			throw new LumineTrap("Numeric-to-bool conversion is not implicit in Lumine.");

		if (target == LType.Ptr) {
			if (value.Type is not (LType.Usize or LType.U64))
				throw new LumineTrap($"Only usize/u64 can convert to ptr, got {value.Type}.");
			return LValue.Ptr(value.Bits);
		}

		if (value.Type == LType.Ptr) {
			if (target is not (LType.Usize or LType.U64))
				throw new LumineTrap($"ptr can only convert to usize/u64, not {target}.");
			return new LValue(target, value.Bits);
		}

		// LLVM integer-to-integer casts use trunc, sext and zext. In particular
		// `2147483648i64 as i32` wraps to -2147483648 (with CY2102 warning),
		// while `as!` inserts explicit range guards in Low IR. Do not round via
		// double or use checked host conversions: they give a different result and
		// lose precision for integers above 2^53.
		if (IsInteger(value.Type) && IsInteger(target)) {
			var sourceBits = Width(value.Type);
			var sourceMask = sourceBits == 64 ? ulong.MaxValue : (1UL << sourceBits) - 1;
			var raw = value.Bits & sourceMask;
			if (IsSigned(value.Type))
				raw = unchecked((ulong)SignExtend(raw, sourceBits));
			return NormalizeInteger(target, raw);
		}

		double number = value.Type is LType.F32 or LType.F64
			? value.AsF64()
			: IsSigned(value.Type)
				? value.AsI64()
				: value.AsU64();

		return target switch {
			LType.I8 => LValue.I8(checked((sbyte)number)),
			LType.I16 => LValue.I16(checked((short)number)),
			LType.I32 => LValue.I32(checked((int)number)),
			LType.I64 => LValue.I64(checked((long)number)),
			LType.U8 => LValue.U8(checked((byte)number)),
			LType.U16 => LValue.U16(checked((ushort)number)),
			LType.U32 => LValue.U32(checked((uint)number)),
			LType.U64 => LValue.U64(checked((ulong)number)),
			LType.Isize => LValue.Isize(checked((long)number)),
			LType.Usize => LValue.Usize(checked((ulong)number)),
			LType.F32 => LValue.F32((float)number),
			LType.F64 => LValue.F64(number),
			_ => throw new LumineTrap($"Cannot convert {value.Type} to {target}.")
		};
	}

	private void ValidateModule(LumineAssembly module) {
		// Policy is intentionally checked on every dispatch. The embedding host may revoke
		// capabilities/allow-lists at runtime and a previously verified module must not keep
		// stale access merely because its structural bytecode verification was cached.
		var deniedCapabilities = module.RequiredCapabilities & ~SecurityPolicy.Capabilities;
		if (deniedCapabilities != LumineCapability.None)
			throw new LumineTrap($"Sandbox denied assembly '{module.Name}' required capabilities: {deniedCapabilities}.");
		foreach (var reference in module.References)
			SecurityPolicy.DemandAssemblyReference(reference.Name);
		foreach (var import in module.HostImports)
			SecurityPolicy.DemandHostImport(import.Name);

		if (!_validatedModules.Add(module)) return;
		LumineVerifier.Verify(module);
		foreach (var type in module.Types)
			Services.Reflection.RegisterType(type);
		if (module.PointerSize != 8)
			throw new LumineTrap("Lumine VM v0.2 currently supports only 64-bit pointers.");
		if (module.Abi.Endian != LEndian.Little)
			throw new LumineTrap("Lumine VM v0.2 currently supports only little-endian assemblies.");

		if (module.Kind == LumineAssemblyKind.Executable)
			CheckedIndex(module.EntryFunction, module.Functions.Length, "entry function");
		else if (module.EntryFunction != LumineAssembly.NoEntryPoint)
			throw new LumineTrap($"Library '{module.Name}' cannot have an entry point.");

		for (var fi = 0; fi < module.Functions.Length; fi++) {
			var f = module.Functions[fi];
			for (var pc = 0; pc < f.Code.Length; pc++) {
				var ins = f.Code[pc];
				if (ins.Op == OpCode.Const) CheckedIndex(ins.B, module.Constants.Length, "constant");
				if (ins.Op == OpCode.GlobalAddress) CheckedIndex(ins.B, module.Globals.Length, "global");
				if (ins.Op == OpCode.StringLiteral) CheckedIndex(ins.B, module.Strings.Length, "string literal");
				if (ins.Op == OpCode.CStringLiteral) CheckedIndex(ins.B, module.Strings.Length, "C string literal");
				if (ins.Op == OpCode.Trap) CheckedIndex(ins.A, module.Strings.Length, "string");
				if (ins.Op == OpCode.Call) CheckedIndex(ins.B, module.Functions.Length, "function");
				if (ins.Op == OpCode.CallExternal) CheckedIndex(ins.B, module.FunctionImports.Length,
					"function import");
				if (ins.Op == OpCode.CallHost) CheckedIndex(ins.B, module.HostImports.Length, "host import");
			}
		}
	}

	private static void Write(LValue[] regs, LFunction function, int index, LValue value) {
		if ((uint)index >= (uint)regs.Length) throw new LumineTrap($"Invalid register r{index}.");
		RequireType(value, function.RegisterTypes[index], $"register r{index}");
		regs[index] = value;
	}

	private static LValue Read(LValue[] regs, int index) {
		if ((uint)index >= (uint)regs.Length) throw new LumineTrap($"Invalid register r{index}.");
		return regs[index];
	}

	private static void RequireType(LValue value, LType expected, string where) {
		if (value.Type != expected)
			throw new LumineTrap($"Type mismatch for {where}: expected {expected}, got {value.Type}.");
	}

	private static int CheckedIndex(int index, int length, string what) {
		if ((uint)index >= (uint)length) throw new LumineTrap($"Invalid {what} index {index}.");
		return index;
	}

	private static int CheckedPc(int pc, LFunction function) {
		if ((uint)pc >= (uint)function.Code.Length) throw new LumineTrap($"Invalid jump target {pc} in '{function.Name}'.");
		return pc;
	}

	private static ulong RequirePtr(LValue value) => value.Type == LType.Ptr
		? value.Bits
		: throw new LumineTrap($"Expected ptr, got {value.Type}.");

	private static ulong ToUsize(LValue value) => value.Type switch {
		LType.Usize or LType.U64 or LType.U32 or LType.U16 or LType.U8 => value.AsU64(),
		LType.Isize or LType.I64 or LType.I32 or LType.I16 or LType.I8 => checked((ulong)value.AsI64()),
		_ => throw new LumineTrap($"Expected integer size, got {value.Type}.")
	};

	private static long ToSignedOffset(LValue value) => value.Type switch {
		LType.Isize or LType.I64 or LType.I32 or LType.I16 or LType.I8 => value.AsI64(),
		LType.Usize or LType.U64 or LType.U32 or LType.U16 or LType.U8 => checked((long)value.AsU64()),
		_ => throw new LumineTrap($"Expected integer pointer offset, got {value.Type}.")
	};


	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		if (_ownsServices) Services.Dispose();
	}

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

	private static bool IsInteger(LType t) => IsSigned(t) || IsUnsigned(t);
	private static bool IsSigned(LType t) => t is LType.I8 or LType.I16 or LType.I32 or LType.I64 or LType.Isize;
	private static bool IsUnsigned(LType t) => t is LType.U8 or LType.U16 or LType.U32 or LType.U64 or LType.Usize;

	private static int Width(LType t) => t switch {
		LType.I8 or LType.U8 => 8,
		LType.I16 or LType.U16 => 16,
		LType.I32 or LType.U32 => 32,
		LType.I64 or LType.U64 or LType.Isize or LType.Usize => 64,
		_ => throw new LumineTrap($"Type {t} is not an integer type.")
	};

	private static long SignExtend(ulong value, int width) {
		if (width == 64) return unchecked((long)value);
		var shift = 64 - width;
		return (long)(value << shift) >> shift;
	}

	private static long SignExtendNonZero(ulong value, int width) {
		var signed = SignExtend(value, width);
		if (signed == 0) throw new LumineTrap("Integer division by zero.");
		return signed;
	}


	private static long SignedDiv(long left, long right) {
		try {
			return checked(left / right);
		} catch (OverflowException) {
			throw new LumineTrap("Signed integer division overflow.");
		}
	}

	private static long SignedRem(long left, long right) {
		// C#/LLVM-style remainder. MinValue % -1 is defined as 0 for our VM.
		if (left == long.MinValue && right == -1) return 0;
		return left % right;
	}

	private static ulong RequireNonZero(ulong value) {
		if (value == 0) throw new LumineTrap("Integer division by zero.");
		return value;
	}
}
