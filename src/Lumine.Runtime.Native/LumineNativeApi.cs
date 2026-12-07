using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Lumine;

namespace Lumine.Native;

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct LumineNativeValue {
	[FieldOffset(0)] public byte Type;
	[FieldOffset(8)] public ulong Bits;

	public readonly LValue ToManaged() {
		if (Type > (byte)LType.Ptr)
			throw new LumineTrap($"Unknown native LValue type tag {Type}.");
		return new LValue((LType)Type, Bits);
	}

	public static LumineNativeValue FromManaged(LValue value) => new() {
		Type = (byte)value.Type,
		Bits = value.Bits
	};
}

public enum LumineNativeExecutionMode : uint {
	Interpreter = 0,
	Auto = 1,
	Jit = 2
}

[Flags]
public enum LumineNativeVmFlags : uint {
	None = 0,
	EagerJit = 1u << 0
}


[Flags]
public enum LumineNativeCapability : ulong {
	None = 0,
	RuntimeJit = 1UL << 0,
	HostCalls = 1UL << 1,
	Console = 1UL << 2,
	AsyncRuntime = 1UL << 3,
	Threads = 1UL << 4,
	Reflection = 1UL << 5,
	AssemblyFileLoading = 1UL << 6,
	FileSystem = 1UL << 7,
	Network = 1UL << 8,
	Process = 1UL << 9,
	Environment = 1UL << 10,
	OperatingSystemTime = 1UL << 11,
	NativeLibraryLoading = 1UL << 12,
	NativeInterop = 1UL << 13,
	All = ulong.MaxValue
}

[Flags]
public enum LumineNativePolicyFlags : uint {
	None = 0,
	EnforceHostAllowList = 1u << 0,
	EnforceAssemblyAllowList = 1u << 1
}

public enum LumineNativeError : int {
	Ok = 0,
	Error = -1,
	InvalidArgument = -2,
	Load = -3,
	Trap = -4,
	Jit = -5,
	NotFound = -6,
	Unsupported = -7,
	AccessDenied = -8,
	Interrupted = -9,
	BudgetExceeded = -10,
	Internal = -127
}

[Flags]
public enum LumineNativeFeature : ulong {
	NativeAot = 1UL << 0,
	PersistentVm = 1UL << 1,
	VirtualMemory = 1UL << 2,
	HostCallbacks = 1UL << 3,
	HotReload = 1UL << 4,
	NativeJitX64 = 1UL << 5,
	WxExecutableMemory = 1UL << 6,
	CapabilitySandbox = 1UL << 7,
	FunctionExecutionHints = 1UL << 8,
	ExecutionBudgets = 1UL << 9,
	ExternalInterrupt = 1UL << 10
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct LumineNativeVmOptions {
	public uint StructSize;
	public uint AbiVersion;
	public LumineNativeExecutionMode ExecutionMode;
	public LumineNativeVmFlags Flags;
	public int MaxCallDepth;
	public uint Reserved0;
	public byte* BaseDirectoryUtf8;
	public LumineNativeCapability Capabilities;
	public byte** AllowedHostImportsUtf8;
	public nuint AllowedHostImportCount;
	public byte** AllowedAssembliesUtf8;
	public nuint AllowedAssemblyCount;
	public LumineNativePolicyFlags PolicyFlags;
	public uint Reserved1;
	public ulong MaxMemoryBytes;
	public ulong MaxInstructions;
	public ulong MaxHostCalls;
	public ulong MaxAllocations;
	public ulong MaxWallTimeMicroseconds;
}

[StructLayout(LayoutKind.Sequential)]
public struct LumineNativeJitStatsAbi {
	public uint StructSize;
	public uint FunctionsCompiled;
	public ulong CodeBytes;
	public ulong Invocations;
	public ulong SlowPathCalls;
}

[StructLayout(LayoutKind.Sequential)]
public struct LumineNativeExecutionLimitsAbi {
	public uint StructSize;
	public uint Reserved;
	public ulong MaxInstructions;
	public ulong MaxHostCalls;
	public ulong MaxAllocations;
	public ulong MaxWallTimeMicroseconds;
}

[StructLayout(LayoutKind.Sequential)]
public struct LumineNativeExecutionStatsAbi {
	public uint StructSize;
	public uint AbortReason;
	public ulong Instructions;
	public ulong HostCalls;
	public ulong Allocations;
	public ulong ElapsedMicroseconds;
}

internal sealed class LumineNativeState : IDisposable {
	public object SyncRoot { get; } = new();
	public required LumineScriptEngine Engine { get; init; }
	public LumineNativeJitProvider? JitProvider { get; init; }
	public string? LastError { get; set; }
	public LumineNativeError LastErrorCode { get; set; }

	public LValue InvokeIndex(int functionIndex, LValue[] args) {
		if (Engine.ActiveExecutionMode == LumineExecutionMode.Jit
			&& Engine.SecurityPolicy.Has(LumineCapability.RuntimeJit)
			&& JitProvider is not null
			&& (uint)functionIndex < (uint)Engine.Assembly.Functions.Length
			&& Engine.Assembly.Functions[functionIndex].ExecutionHint != LumineFunctionExecutionHint.NoRuntimeJit)
			return JitProvider.InvokeFunction(Engine.Vm, functionIndex, args);
		return Engine.Vm.Invoke(functionIndex, args);
	}

	public void Dispose() {
		JitProvider?.Dispose();
		Engine.Dispose();
	}
}

public static unsafe class LumineNativeApi {
	public const uint EmbedAbiVersion = 1;
	public const uint MinimumEmbedAbiVersion = 1;
	private static readonly string RuntimeVersion = $"Lumine Runtime Native {LumineRuntimeInfo.InformationalVersion} (embedding ABI {EmbedAbiVersion})";

	[ThreadStatic] private static string? s_lastGlobalError;
	[ThreadStatic] private static LumineNativeError s_lastGlobalErrorCode;

	[UnmanagedCallersOnly(EntryPoint = "lumine_embed_abi_version", CallConvs = [typeof(CallConvCdecl)])]
	public static uint AbiVersion() => EmbedAbiVersion;

	[UnmanagedCallersOnly(EntryPoint = "lumine_runtime_features", CallConvs = [typeof(CallConvCdecl)])]
	public static ulong RuntimeFeatures() {
		var features = LumineNativeFeature.NativeAot |
					   LumineNativeFeature.PersistentVm |
					   LumineNativeFeature.VirtualMemory |
					   LumineNativeFeature.HostCallbacks |
					   LumineNativeFeature.HotReload |
					   LumineNativeFeature.CapabilitySandbox |
					   LumineNativeFeature.FunctionExecutionHints |
					   LumineNativeFeature.ExecutionBudgets |
					   LumineNativeFeature.ExternalInterrupt;
		if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && (OperatingSystem.IsWindows() ||
			OperatingSystem.IsLinux()))
			features |= LumineNativeFeature.NativeJitX64 | LumineNativeFeature.WxExecutableMemory;
		return (ulong)features;
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_runtime_version", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint RuntimeVersionUtf8(byte* buffer, nuint capacity) => CopyUtf8(RuntimeVersion, buffer, capacity);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_create", CallConvs = [typeof(CallConvCdecl)])]
	public static nint Create(byte* assemblyPathUtf8) => CreatePathCore(assemblyPathUtf8, null);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_create_ex", CallConvs = [typeof(CallConvCdecl)])]
	public static nint CreateEx(byte* assemblyPathUtf8,
		LumineNativeVmOptions* options) => CreatePathCore(assemblyPathUtf8, options);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_create_from_memory", CallConvs = [typeof(CallConvCdecl)])]
	public static nint CreateFromMemory(byte* image, nuint imageSize, LumineNativeVmOptions* options) {
		try {
			if (imageSize > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(imageSize));
			if (imageSize != 0 && image == null) throw new ArgumentNullException(nameof(image));
			var nativeOptions = ReadOptions(options);
			var bytes = new ReadOnlySpan<byte>(image, checked((int)imageSize)).ToArray();
			return CreateState(nativeOptions, (embedding, baseDir) => LumineScriptEngine.LoadBytes(bytes, baseDir,
				embedding));
		} catch (Exception ex) {
			SetError(0, ex);
			return 0;
		}
	}

	private static nint CreatePathCore(byte* assemblyPathUtf8, LumineNativeVmOptions* options) {
		try {
			var path = ReadUtf8(assemblyPathUtf8, nameof(assemblyPathUtf8));
			var nativeOptions = ReadOptions(options);
			return CreateState(nativeOptions, (embedding, _) => LumineScriptEngine.Load(path, embedding));
		} catch (Exception ex) {
			SetError(0, ex);
			return 0;
		}
	}

	private static nint CreateState(NativeOptions options, Func<LumineEmbeddingOptions, string?,
		LumineScriptEngine> loader) {
		LumineNativeJitProvider? jit = options.ExecutionMode == LumineNativeExecutionMode.Interpreter
			|| (options.Capabilities & LumineNativeCapability.RuntimeJit) == 0
			? null
			: new LumineNativeJitProvider();
		LumineScriptEngine? engine = null;
		try {
			var host = LumineHost.CreateDefault();
			var securityPolicy = new LumineSecurityPolicy((LumineCapability)(ulong)options.Capabilities) {
				EnforceHostAllowList = (options.PolicyFlags & LumineNativePolicyFlags.EnforceHostAllowList) != 0,
				EnforceAssemblyAllowList = (options.PolicyFlags & LumineNativePolicyFlags.EnforceAssemblyAllowList) != 0
			};
			foreach (var name in options.AllowedHostImports) securityPolicy.AllowHost(name);
			foreach (var name in options.AllowedAssemblies) securityPolicy.AllowAssembly(name);
			var embedding = new LumineEmbeddingOptions {
				Host = host,
				SecurityPolicy = securityPolicy,
				ExecutionMode = options.ExecutionMode switch {
					LumineNativeExecutionMode.Interpreter => LumineExecutionMode.Interpreter,
					LumineNativeExecutionMode.Auto => LumineExecutionMode.Auto,
					LumineNativeExecutionMode.Jit => LumineExecutionMode.Jit,
					_ => throw new ArgumentOutOfRangeException(nameof(options.ExecutionMode))
				},
				JitProvider = jit,
				MaxCallDepth = options.MaxCallDepth,
				MaxMemoryBytes = options.MaxMemoryBytes,
				ExecutionLimits = options.ExecutionLimits,
				ProbingPaths = string.IsNullOrWhiteSpace(options.BaseDirectory) ? [] : [options.BaseDirectory]
			};
			engine = loader(embedding, options.BaseDirectory);
			var state = new LumineNativeState { Engine = engine, JitProvider = jit };
			if ((options.Flags & LumineNativeVmFlags.EagerJit) != 0 &&
				engine.ActiveExecutionMode == LumineExecutionMode.Jit)
				jit!.CompileAll(engine.Vm);
			s_lastGlobalError = null;
			s_lastGlobalErrorCode = LumineNativeError.Ok;
			return GCHandle.ToIntPtr(GCHandle.Alloc(state));
		} catch {
			engine?.Dispose();
			jit?.Dispose();
			throw;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_destroy", CallConvs = [typeof(CallConvCdecl)])]
	public static void Destroy(nint handle) {
		if (handle == 0) return;
		try {
			var gc = GCHandle.FromIntPtr(handle);
			if (gc.Target is LumineNativeState state) {
				lock (state.SyncRoot) state.Dispose();
			}
			gc.Free();
		} catch (Exception ex) {
			SetError(0, ex);
		}
	}


	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_assembly_name", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint AssemblyName(nint handle, byte* buffer, nuint capacity) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				return CopyUtf8(state.Engine.Assembly.Name, buffer, capacity);
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return nuint.MaxValue;
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct LumineNativeVersion {
		public ushort Major;
		public ushort Minor;
		public ushort Patch;
		public ushort Reserved;
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_assembly_version", CallConvs = [typeof(CallConvCdecl)])]
	public static int AssemblyVersion(nint handle, LumineNativeVersion* version) => Guard(handle, state => {
		if (version == null) throw new ArgumentNullException(nameof(version));
		var source = state.Engine.Assembly.Version;
		version->Major = source.Major;
		version->Minor = source.Minor;
		version->Patch = source.Patch;
		version->Reserved = 0;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_required_capabilities", CallConvs = [typeof(CallConvCdecl)])]
	public static ulong RequiredCapabilities(nint handle) => GuardValue(handle,
		state => (ulong)state.Engine.Assembly.RequiredCapabilities,
		ulong.MaxValue);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_host_import_count", CallConvs = [typeof(CallConvCdecl)])]
	public static int HostImportCount(nint handle) => GuardInt(handle,
		state => state.Engine.Assembly.HostImports.Length);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_host_import_name", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint HostImportName(nint handle, int importIndex, byte* buffer, nuint capacity) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				if ((uint)importIndex >= (uint)state.Engine.Assembly.HostImports.Length)
					throw new ArgumentOutOfRangeException(nameof(importIndex));
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				return CopyUtf8(state.Engine.Assembly.HostImports[importIndex].Name, buffer, capacity);
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return nuint.MaxValue;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_host_import_required_capability",
		CallConvs = [typeof(CallConvCdecl)])]
	public static ulong HostImportRequiredCapability(nint handle, int importIndex) => GuardValue(handle, state => {
		if ((uint)importIndex >= (uint)state.Engine.Assembly.HostImports.Length)
			throw new ArgumentOutOfRangeException(nameof(importIndex));
		return (ulong)LumineSecurityPolicy.RequiredCapabilityForHostImport(state.Engine.Assembly.HostImports[importIndex].Name);
	}, ulong.MaxValue);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_reference_count", CallConvs = [typeof(CallConvCdecl)])]
	public static int ReferenceCount(nint handle) => GuardInt(handle, state => state.Engine.Assembly.References.Length);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_reference_name", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint ReferenceName(nint handle, int referenceIndex, byte* buffer, nuint capacity) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				if ((uint)referenceIndex >= (uint)state.Engine.Assembly.References.Length)
					throw new ArgumentOutOfRangeException(nameof(referenceIndex));
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				return CopyUtf8(state.Engine.Assembly.References[referenceIndex].Name, buffer, capacity);
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return nuint.MaxValue;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_run", CallConvs = [typeof(CallConvCdecl)])]
	public static int Run(nint handle, LumineNativeValue* args, int argCount, LumineNativeValue* result) =>
		Guard(handle, state => {
			var value = state.Engine.Run(ReadArgs(args, argCount));
			if (result != null) *result = LumineNativeValue.FromManaged(value);
		});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_invoke", CallConvs = [typeof(CallConvCdecl)])]
	public static int Invoke(nint handle, byte* exportNameUtf8, LumineNativeValue* args, int argCount,
		LumineNativeValue* result) =>
		Guard(handle, state => {
			var name = ReadUtf8(exportNameUtf8, nameof(exportNameUtf8));
			var value = state.Engine.Invoke(name, ReadArgs(args, argCount));
			if (result != null) *result = LumineNativeValue.FromManaged(value);
		});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_invoke_export_index", CallConvs = [typeof(CallConvCdecl)])]
	public static int InvokeExportIndex(nint handle, int exportIndex, LumineNativeValue* args, int argCount,
		LumineNativeValue* result) =>
		Guard(handle, state => {
			if ((uint)exportIndex >= (uint)state.Engine.Exports.Count)
				throw new ArgumentOutOfRangeException(nameof(exportIndex));
			var descriptor = state.Engine.Exports[exportIndex];
			var value = state.InvokeIndex(descriptor.FunctionIndex, ReadArgs(args, argCount));
			if (result != null) *result = LumineNativeValue.FromManaged(value);
		});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_has_export", CallConvs = [typeof(CallConvCdecl)])]
	public static int HasExport(nint handle, byte* exportNameUtf8) => GuardInt(handle, state => {
		var name = ReadUtf8(exportNameUtf8, nameof(exportNameUtf8));
		return state.Engine.Exports.Any(exported => string.Equals(exported.Name, name, StringComparison.Ordinal)) ? 1 : 0;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_export_count", CallConvs = [typeof(CallConvCdecl)])]
	public static int ExportCount(nint handle) => GuardInt(handle, state => state.Engine.Exports.Count);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_export_name", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint ExportName(nint handle, int exportIndex, byte* buffer, nuint capacity) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				if ((uint)exportIndex >= (uint)state.Engine.Exports.Count)
					throw new ArgumentOutOfRangeException(nameof(exportIndex));
				return CopyUtf8(state.Engine.Exports[exportIndex].Name, buffer, capacity);
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return nuint.MaxValue;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_export_signature", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint ExportSignature(nint handle, int exportIndex, byte* returnType, byte* parameterTypes,
		nuint parameterCapacity) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				if ((uint)exportIndex >= (uint)state.Engine.Exports.Count)
					throw new ArgumentOutOfRangeException(nameof(exportIndex));
				var descriptor = state.Engine.Exports[exportIndex];
				if (returnType != null) *returnType = (byte)descriptor.ReturnType;
				if (parameterTypes != null && parameterCapacity != 0) {
					var copy = (nuint)descriptor.ParameterTypes.Count < parameterCapacity
						? descriptor.ParameterTypes.Count
						: checked((int)parameterCapacity);
					for (var i = 0; i < copy; i++) parameterTypes[i] = (byte)descriptor.ParameterTypes[i];
				}
				return (nuint)descriptor.ParameterTypes.Count;
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return nuint.MaxValue;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_resolve_export", CallConvs = [typeof(CallConvCdecl)])]
	public static int ResolveExport(nint handle, byte* nameUtf8, byte* parameterTypes,
		int parameterCount) => GuardInt(handle, state => {
		if (parameterCount < 0) throw new ArgumentOutOfRangeException(nameof(parameterCount));
		if (parameterCount != 0 && parameterTypes == null) throw new ArgumentNullException(nameof(parameterTypes));
		var name = ReadUtf8(nameUtf8, nameof(nameUtf8));
		var types = new LType[parameterCount];
		for (var i = 0; i < parameterCount; i++) {
			if (parameterTypes[i] > (byte)LType.Ptr) throw new ArgumentOutOfRangeException(nameof(parameterTypes));
			types[i] = (LType)parameterTypes[i];
		}
		var functionIndex = state.Engine.Vm.ResolveExport(name, types);
		for (var i = 0; i < state.Engine.Exports.Count; i++)
			if (state.Engine.Exports[i].FunctionIndex == functionIndex) return i;
		throw new InvalidOperationException("Resolved export is not present in the public export table.");
	});


	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_export_function_index", CallConvs = [typeof(CallConvCdecl)])]
	public static int ExportFunctionIndex(nint handle, int exportIndex) => GuardInt(handle, state => {
		if ((uint)exportIndex >= (uint)state.Engine.Exports.Count)
			throw new ArgumentOutOfRangeException(nameof(exportIndex));
		return state.Engine.Exports[exportIndex].FunctionIndex;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_execution_mode", CallConvs = [typeof(CallConvCdecl)])]
	public static int ExecutionMode(nint handle) => GuardInt(handle, state =>
		state.Engine.ActiveExecutionMode == LumineExecutionMode.Jit && state.Engine.SecurityPolicy.Has(LumineCapability.RuntimeJit)
			? (int)LumineNativeExecutionMode.Jit
			: (int)LumineNativeExecutionMode.Interpreter);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_requested_execution_mode", CallConvs = [typeof(CallConvCdecl)])]
	public static int RequestedExecutionMode(nint handle) => GuardInt(handle,
		state => state.Engine.RequestedExecutionMode switch {
		LumineExecutionMode.Interpreter => (int)LumineNativeExecutionMode.Interpreter,
		LumineExecutionMode.Jit => (int)LumineNativeExecutionMode.Jit,
		_ => (int)LumineNativeExecutionMode.Auto
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_capabilities", CallConvs = [typeof(CallConvCdecl)])]
	public static ulong Capabilities(nint handle) => GuardValue(handle,
		state => (ulong)state.Engine.SecurityPolicy.Capabilities,
		ulong.MaxValue);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_set_capabilities", CallConvs = [typeof(CallConvCdecl)])]
	public static int SetCapabilities(nint handle, ulong capabilities) => Guard(handle, state =>
		state.Engine.SecurityPolicy.Capabilities = (LumineCapability)capabilities);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_allow_host_import", CallConvs = [typeof(CallConvCdecl)])]
	public static int AllowHostImport(nint handle, byte* nameUtf8) => Guard(handle, state =>
		state.Engine.SecurityPolicy.AllowHost(ReadUtf8(nameUtf8, nameof(nameUtf8))));

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_deny_host_import", CallConvs = [typeof(CallConvCdecl)])]
	public static int DenyHostImport(nint handle, byte* nameUtf8) => Guard(handle, state =>
		state.Engine.SecurityPolicy.DenyHost(ReadUtf8(nameUtf8, nameof(nameUtf8))));

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_set_host_allowlist_enforced", CallConvs = [typeof(CallConvCdecl)])]
	public static int SetHostAllowListEnforced(nint handle, int enabled) => Guard(handle, state =>
		state.Engine.SecurityPolicy.EnforceHostAllowList = enabled != 0);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_allow_assembly", CallConvs = [typeof(CallConvCdecl)])]
	public static int AllowAssembly(nint handle, byte* nameUtf8) => Guard(handle, state =>
		state.Engine.SecurityPolicy.AllowAssembly(ReadUtf8(nameUtf8, nameof(nameUtf8))));

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_set_assembly_allowlist_enforced",
		CallConvs = [typeof(CallConvCdecl)])]
	public static int SetAssemblyAllowListEnforced(nint handle, int enabled) => Guard(handle, state =>
		state.Engine.SecurityPolicy.EnforceAssemblyAllowList = enabled != 0);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_function_execution_hint", CallConvs = [typeof(CallConvCdecl)])]
	public static int FunctionExecutionHint(nint handle, int functionIndex) => GuardInt(handle, state => {
		if ((uint)functionIndex >= (uint)state.Engine.Assembly.Functions.Length)
			throw new ArgumentOutOfRangeException(nameof(functionIndex));
		return (int)state.Engine.Assembly.Functions[functionIndex].ExecutionHint;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_set_max_call_depth", CallConvs = [typeof(CallConvCdecl)])]
	public static int SetMaxCallDepth(nint handle, int depth) => Guard(handle, state => {
		if (depth <= 0) throw new ArgumentOutOfRangeException(nameof(depth));
		state.Engine.Vm.MaxCallDepth = depth;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_get_max_call_depth", CallConvs = [typeof(CallConvCdecl)])]
	public static int GetMaxCallDepth(nint handle) => GuardInt(handle, state => state.Engine.Vm.MaxCallDepth);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_set_execution_limits", CallConvs = [typeof(CallConvCdecl)])]
	public static int SetExecutionLimits(nint handle,
		LumineNativeExecutionLimitsAbi* limits) => Guard(handle, state => {
		if (limits == null) throw new ArgumentNullException(nameof(limits));
		var required = (uint)sizeof(LumineNativeExecutionLimitsAbi);
		if (limits->StructSize != 0 && limits->StructSize < required)
			throw new ArgumentException("lumine_execution_limits_t.struct_size is too small.", nameof(limits));
		state.Engine.ExecutionLimits = new LumineExecutionLimits(
			limits->MaxInstructions,
			limits->MaxHostCalls,
			limits->MaxAllocations,
			MicrosecondsToTimeSpan(limits->MaxWallTimeMicroseconds));
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_get_execution_limits", CallConvs = [typeof(CallConvCdecl)])]
	public static int GetExecutionLimits(nint handle,
		LumineNativeExecutionLimitsAbi* limits) => Guard(handle, state => {
		if (limits == null) throw new ArgumentNullException(nameof(limits));
		var required = (uint)sizeof(LumineNativeExecutionLimitsAbi);
		if (limits->StructSize != 0 && limits->StructSize < required)
			throw new ArgumentException("lumine_execution_limits_t.struct_size is too small.", nameof(limits));
		var value = state.Engine.ExecutionLimits;
		limits->StructSize = required;
		limits->Reserved = 0;
		limits->MaxInstructions = value.MaxInstructions;
		limits->MaxHostCalls = value.MaxHostCalls;
		limits->MaxAllocations = value.MaxAllocations;
		limits->MaxWallTimeMicroseconds = TimeSpanToMicroseconds(value.MaxWallTime);
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_execution_stats", CallConvs = [typeof(CallConvCdecl)])]
	public static int ExecutionStats(nint handle, LumineNativeExecutionStatsAbi* stats) => Guard(handle, state => {
		if (stats == null) throw new ArgumentNullException(nameof(stats));
		var required = (uint)sizeof(LumineNativeExecutionStatsAbi);
		if (stats->StructSize != 0 && stats->StructSize < required)
			throw new ArgumentException("lumine_execution_stats_t.struct_size is too small.", nameof(stats));
		var value = state.Engine.LastExecutionStatistics;
		stats->StructSize = required;
		stats->AbortReason = (uint)value.AbortReason;
		stats->Instructions = value.Instructions;
		stats->HostCalls = value.HostCalls;
		stats->Allocations = value.Allocations;
		stats->ElapsedMicroseconds = TimeSpanToMicroseconds(value.Elapsed);
	});

    /* Interrupt functions deliberately do not take state.SyncRoot: an engine thread must be able
       to interrupt a long-running lumine_vm_run/invoke that currently owns that lock. */
	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_request_interrupt", CallConvs = [typeof(CallConvCdecl)])]
	public static int RequestInterrupt(nint handle) {
		try {
			GetState(handle).Engine.RequestInterrupt();
			return (int)LumineNativeError.Ok;
		} catch (Exception ex) {
			SetError(handle, ex);
			return (int)Classify(ex);
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_clear_interrupt", CallConvs = [typeof(CallConvCdecl)])]
	public static int ClearInterrupt(nint handle) {
		try {
			GetState(handle).Engine.ClearInterrupt();
			return (int)LumineNativeError.Ok;
		} catch (Exception ex) {
			SetError(handle, ex);
			return (int)Classify(ex);
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_interrupt_requested", CallConvs = [typeof(CallConvCdecl)])]
	public static int InterruptRequested(nint handle) {
		try {
			return GetState(handle).Engine.Vm.InterruptRequested ? 1 : 0;
		} catch (Exception ex) {
			SetError(handle, ex);
			return (int)Classify(ex);
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_jit_compile_all", CallConvs = [typeof(CallConvCdecl)])]
	public static int JitCompileAll(nint handle) => Guard(handle, state => {
		if (state.JitProvider is null || state.Engine.ActiveExecutionMode != LumineExecutionMode.Jit
			|| !state.Engine.SecurityPolicy.Has(LumineCapability.RuntimeJit))
			throw new NotSupportedException("Runtime JIT is unavailable or disabled by the VM capability policy.");
		state.JitProvider.CompileAll(state.Engine.Vm);
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_jit_is_compiled", CallConvs = [typeof(CallConvCdecl)])]
	public static int JitIsCompiled(nint handle, int functionIndex) => GuardInt(handle, state => {
		if (state.JitProvider is null) return 0;
		return state.JitProvider.IsCompiled(state.Engine.Vm, functionIndex) ? 1 : 0;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_jit_stats", CallConvs = [typeof(CallConvCdecl)])]
	public static int JitStats(nint handle, LumineNativeJitStatsAbi* stats) => Guard(handle, state => {
		if (stats == null) throw new ArgumentNullException(nameof(stats));
		var required = (uint)sizeof(LumineNativeJitStatsAbi);
		if (stats->StructSize != 0 && stats->StructSize < required)
			throw new ArgumentException("lumine_jit_stats_t.struct_size is too small.", nameof(stats));
		var value = state.JitProvider?.GetStats(state.Engine.Vm) ?? default;
		stats->StructSize = required;
		stats->FunctionsCompiled = value.FunctionsCompiled;
		stats->CodeBytes = value.CodeBytes;
		stats->Invocations = value.Invocations;
		stats->SlowPathCalls = value.SlowPathCalls;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_limit", CallConvs = [typeof(CallConvCdecl)])]
	public static ulong MemoryLimit(nint handle) => GuardValue(handle, state => state.Engine.Memory.MaxBytes, 0UL);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_high_water", CallConvs = [typeof(CallConvCdecl)])]
	public static ulong MemoryHighWater(nint handle) => GuardValue(handle,
		state => state.Engine.Memory.HighWaterBytes, 0UL);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_alloc", CallConvs = [typeof(CallConvCdecl)])]
	public static ulong Alloc(nint handle, ulong size) => GuardValue(handle,
		state => state.Engine.Memory.Alloc(size), 0UL);

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_free", CallConvs = [typeof(CallConvCdecl)])]
	public static int Free(nint handle, ulong pointer) => Guard(handle, state => state.Engine.Memory.Free(pointer));

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_read", CallConvs = [typeof(CallConvCdecl)])]
	public static int ReadMemory(nint handle, ulong pointer, byte* destination,
		nuint length) => Guard(handle, state => {
		if (length > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(length));
		if (length != 0 && destination == null) throw new ArgumentNullException(nameof(destination));
		state.Engine.Memory.Read(pointer, new Span<byte>(destination, checked((int)length)));
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_write", CallConvs = [typeof(CallConvCdecl)])]
	public static int WriteMemory(nint handle, ulong pointer, byte* source, nuint length) => Guard(handle, state => {
		if (length > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(length));
		if (length != 0 && source == null) throw new ArgumentNullException(nameof(source));
		state.Engine.Memory.Write(pointer, new ReadOnlySpan<byte>(source, checked((int)length)));
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_load", CallConvs = [typeof(CallConvCdecl)])]
	public static int LoadMemory(nint handle, ulong pointer, byte type,
		LumineNativeValue* result) => Guard(handle, state => {
		if (result == null) throw new ArgumentNullException(nameof(result));
		if (type > (byte)LType.Ptr || type == (byte)LType.Void) throw new ArgumentOutOfRangeException(nameof(type));
		*result = LumineNativeValue.FromManaged(state.Engine.Memory.Load(pointer, (LType)type));
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_memory_store", CallConvs = [typeof(CallConvCdecl)])]
	public static int StoreMemory(nint handle, ulong pointer, LumineNativeValue value) => Guard(handle, state =>
		state.Engine.Memory.Store(pointer, value.ToManaged()));

	[UnmanagedCallersOnly(EntryPoint = "lumine_type_sizeof", CallConvs = [typeof(CallConvCdecl)])]
	public static int TypeSizeOf(byte type) {
		try {
			if (type > (byte)LType.Ptr || type == (byte)LType.Void) return (int)LumineNativeError.InvalidArgument;
			return LumineMemory.SizeOf((LType)type);
		} catch { return (int)LumineNativeError.Error; }
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_register_host", CallConvs = [typeof(CallConvCdecl)])]
	public static int RegisterHost(nint handle, byte* nameUtf8, nint callback,
		nint userData) => Guard(handle, state => {
		if (callback == 0) throw new ArgumentNullException(nameof(callback));
		var name = ReadUtf8(nameUtf8, nameof(nameUtf8));
		state.Engine.Host.Register(name, args => InvokeHostCallback(callback, userData, args));
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_unregister_host", CallConvs = [typeof(CallConvCdecl)])]
	public static int UnregisterHost(nint handle, byte* nameUtf8) => GuardInt(handle, state => {
		var name = ReadUtf8(nameUtf8, nameof(nameUtf8));
		return state.Engine.Host.Unregister(name) ? 1 : 0;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_has_host", CallConvs = [typeof(CallConvCdecl)])]
	public static int HasHost(nint handle, byte* nameUtf8) => GuardInt(handle, state => {
		var name = ReadUtf8(nameUtf8, nameof(nameUtf8));
		return state.Engine.Host.Contains(name) ? 1 : 0;
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_reload", CallConvs = [typeof(CallConvCdecl)])]
	public static int Reload(nint handle) => Guard(handle, state => {
		state.Engine.Reload();
		state.JitProvider?.KeepOnly(state.Engine.Vm);
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_reload_from_memory", CallConvs = [typeof(CallConvCdecl)])]
	public static int ReloadFromMemory(nint handle, byte* image, nuint imageSize,
		byte* baseDirectoryUtf8) => Guard(handle, state => {
		if (imageSize > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(imageSize));
		if (imageSize != 0 && image == null) throw new ArgumentNullException(nameof(image));
		var baseDirectory = baseDirectoryUtf8 == null ? null : ReadUtf8(baseDirectoryUtf8, nameof(baseDirectoryUtf8));
		state.Engine.Reload(new ReadOnlySpan<byte>(image, checked((int)imageSize)).ToArray(), baseDirectory);
		state.JitProvider?.KeepOnly(state.Engine.Vm);
	});

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_last_error", CallConvs = [typeof(CallConvCdecl)])]
	public static nuint LastError(nint handle, byte* buffer, nuint capacity) {
		string text;
		if (handle == 0) text = s_lastGlobalError ?? string.Empty;
		else {
			try {
				text = GetState(handle).LastError ?? string.Empty;
			} catch (Exception ex) {
				text = ex.Message;
			}
		}
		return CopyUtf8(text, buffer, capacity);
	}

	[UnmanagedCallersOnly(EntryPoint = "lumine_vm_last_error_code", CallConvs = [typeof(CallConvCdecl)])]
	public static int LastErrorCode(nint handle) {
		if (handle == 0) return (int)s_lastGlobalErrorCode;
		try {
			return (int)GetState(handle).LastErrorCode;
		} catch { return (int)LumineNativeError.InvalidArgument; }
	}

	private static LValue InvokeHostCallback(nint callback, nint userData, ReadOnlySpan<LValue> args) {
		var nativeArgs = new LumineNativeValue[args.Length];
		for (var i = 0; i < args.Length; i++)
			nativeArgs[i] = LumineNativeValue.FromManaged(args[i]);

		LumineNativeValue result = default;
		var function = (delegate* unmanaged[Cdecl]<nint, LumineNativeValue*, int, LumineNativeValue*, int>)callback;
		fixed (LumineNativeValue* nativeArgsPtr = nativeArgs) {
			var status = function(userData, nativeArgsPtr, args.Length, &result);
			if (status != 0)
				throw new LumineTrap($"Native host callback failed with status {status}.");
		}
		return result.ToManaged();
	}

	private static LValue[] ReadArgs(LumineNativeValue* args, int argCount) {
		if (argCount < 0) throw new ArgumentOutOfRangeException(nameof(argCount));
		if (argCount != 0 && args == null) throw new ArgumentNullException(nameof(args));
		var values = new LValue[argCount];
		for (var i = 0; i < argCount; i++) values[i] = args[i].ToManaged();
		return values;
	}

	private static string ReadUtf8(byte* value, string parameterName) {
		if (value == null) throw new ArgumentNullException(parameterName);
		return Marshal.PtrToStringUTF8((nint)value)
			?? throw new ArgumentException("Invalid UTF-8 string pointer.", parameterName);
	}

	private static NativeOptions ReadOptions(LumineNativeVmOptions* options) {
		if (options == null)
			return new NativeOptions(
				LumineNativeExecutionMode.Auto,
				LumineNativeVmFlags.None,
				4096,
				null,
				LumineNativeCapability.All,
				LumineNativePolicyFlags.None,
				[],
				[],
				int.MaxValue,
				LumineExecutionLimits.Unlimited);

		const uint baseOptionsSize = 32; // through base_directory_utf8 on a 64-bit embedding ABI
		var size = options->StructSize == 0 ? baseOptionsSize : options->StructSize;
		var minimum = (uint)(sizeof(uint) * 6);
		if (size < minimum)
			throw new ArgumentException("lumine_vm_options_t.struct_size is too small.", nameof(options));

		var requestedAbi = options->AbiVersion == 0 ? MinimumEmbedAbiVersion : options->AbiVersion;
		if (requestedAbi < MinimumEmbedAbiVersion || requestedAbi > EmbedAbiVersion)
			throw new NotSupportedException($"Embedding ABI {requestedAbi} is not supported by ABI {EmbedAbiVersion} runtime.");
		if ((uint)options->ExecutionMode > (uint)LumineNativeExecutionMode.Jit)
			throw new ArgumentOutOfRangeException(nameof(LumineNativeVmOptions.ExecutionMode));

		var maxDepth = options->MaxCallDepth <= 0 ? LumineVm.MaximumSafeCallDepth : options->MaxCallDepth;
		string? baseDirectory = null;
		if (size >= baseOptionsSize)
			baseDirectory = options->BaseDirectoryUtf8 == null ? null : ReadUtf8(options->BaseDirectoryUtf8,
				nameof(LumineNativeVmOptions.BaseDirectoryUtf8));

		// Short option structs have no capability fields and retain the historical trusted behavior.
		var capabilities = LumineNativeCapability.All;
		var policyFlags = LumineNativePolicyFlags.None;
		string[] allowedHosts = [];
		string[] allowedAssemblies = [];

		var capabilitiesEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.Capabilities)).ToInt32() + (uint)sizeof(ulong);
		if (size >= capabilitiesEnd)
			capabilities = options->Capabilities;

		var policyFlagsEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.PolicyFlags)).ToInt32() + (uint)sizeof(uint);
		if (size >= policyFlagsEnd) {
			policyFlags = options->PolicyFlags;
			const LumineNativePolicyFlags known = LumineNativePolicyFlags.EnforceHostAllowList | LumineNativePolicyFlags.EnforceAssemblyAllowList;
			if ((policyFlags & ~known) != 0)
				throw new ArgumentOutOfRangeException(nameof(LumineNativeVmOptions.PolicyFlags),
					"Unknown Lumine sandbox policy flags.");
		}

		var hostCountEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.AllowedHostImportCount)).ToInt32() + (uint)sizeof(nuint);
		if (size >= hostCountEnd)
			allowedHosts = ReadUtf8Array(options->AllowedHostImportsUtf8, options->AllowedHostImportCount,
				"allowed_host_imports_utf8");

		var assemblyCountEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.AllowedAssemblyCount)).ToInt32() + (uint)sizeof(nuint);
		if (size >= assemblyCountEnd)
			allowedAssemblies = ReadUtf8Array(options->AllowedAssembliesUtf8, options->AllowedAssemblyCount,
				"allowed_assemblies_utf8");

		ulong maxMemoryBytes = int.MaxValue;
		var maxMemoryEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.MaxMemoryBytes)).ToInt32() + (uint)sizeof(ulong);
		if (size >= maxMemoryEnd && options->MaxMemoryBytes != 0)
			maxMemoryBytes = options->MaxMemoryBytes;
		if (maxMemoryBytes < 64 || maxMemoryBytes > int.MaxValue)
			throw new ArgumentOutOfRangeException(nameof(LumineNativeVmOptions.MaxMemoryBytes),
				$"VM memory limit must be between 64 and {int.MaxValue} bytes (or 0 for default).");

		ulong maxInstructions = 0;
		ulong maxHostCalls = 0;
		ulong maxAllocations = 0;
		ulong maxWallTimeMicroseconds = 0;

		var maxInstructionsEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.MaxInstructions)).ToInt32() + (uint)sizeof(ulong);
		if (size >= maxInstructionsEnd) maxInstructions = options->MaxInstructions;
		var maxHostCallsEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.MaxHostCalls)).ToInt32() + (uint)sizeof(ulong);
		if (size >= maxHostCallsEnd) maxHostCalls = options->MaxHostCalls;
		var maxAllocationsEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.MaxAllocations)).ToInt32() + (uint)sizeof(ulong);
		if (size >= maxAllocationsEnd) maxAllocations = options->MaxAllocations;
		var maxWallTimeEnd = (uint)Marshal.OffsetOf<LumineNativeVmOptions>(nameof(LumineNativeVmOptions.MaxWallTimeMicroseconds)).ToInt32() + (uint)sizeof(ulong);
		if (size >= maxWallTimeEnd) maxWallTimeMicroseconds = options->MaxWallTimeMicroseconds;

		var executionLimits = new LumineExecutionLimits(
			maxInstructions,
			maxHostCalls,
			maxAllocations,
			MicrosecondsToTimeSpan(maxWallTimeMicroseconds));

		return new NativeOptions(options->ExecutionMode, options->Flags, maxDepth, baseDirectory, capabilities,
			policyFlags, allowedHosts, allowedAssemblies, maxMemoryBytes, executionLimits);
	}

	private static TimeSpan MicrosecondsToTimeSpan(ulong microseconds) {
		if (microseconds == 0) return TimeSpan.Zero;
		var maxMicroseconds = (ulong)(TimeSpan.MaxValue.Ticks / 10);
		if (microseconds > maxMicroseconds)
			throw new ArgumentOutOfRangeException(nameof(microseconds), "Wall-time budget is too large.");
		return TimeSpan.FromTicks(checked((long)microseconds * 10L));
	}

	private static ulong TimeSpanToMicroseconds(TimeSpan value) {
		if (value <= TimeSpan.Zero) return 0;
		return checked((ulong)value.Ticks / 10UL);
	}

	private static string[] ReadUtf8Array(byte** values, nuint count, string parameterName) {
		if (count == 0) return [];
		if (values == null) throw new ArgumentNullException(parameterName);
		if (count > 4096) throw new ArgumentOutOfRangeException(parameterName,
			"Policy string arrays are limited to 4096 entries.");
		var result = new string[checked((int)count)];
		for (var i = 0; i < result.Length; i++) {
			if (values[i] == null) throw new ArgumentException($"{parameterName}[{i}] is null.", parameterName);
			result[i] = ReadUtf8(values[i], parameterName);
		}
		return result;
	}

	private readonly record struct NativeOptions(
		LumineNativeExecutionMode ExecutionMode,
		LumineNativeVmFlags Flags,
		int MaxCallDepth,
		string? BaseDirectory,
		LumineNativeCapability Capabilities,
		LumineNativePolicyFlags PolicyFlags,
		string[] AllowedHostImports,
		string[] AllowedAssemblies,
		ulong MaxMemoryBytes,
		LumineExecutionLimits ExecutionLimits);

	private static LumineNativeState GetState(nint handle) {
		if (handle == 0) throw new ArgumentNullException(nameof(handle));
		var target = GCHandle.FromIntPtr(handle).Target;
		return target as LumineNativeState ?? throw new InvalidOperationException("Invalid Lumine VM handle.");
	}

	private static int Guard(nint handle, Action<LumineNativeState> action) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				action(state);
				return (int)LumineNativeError.Ok;
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return (int)Classify(ex);
		}
	}

	private static int GuardInt(nint handle, Func<LumineNativeState, int> action) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				return action(state);
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return (int)Classify(ex);
		}
	}

	private static T GuardValue<T>(nint handle, Func<LumineNativeState, T> action, T failure) {
		try {
			var state = GetState(handle);
			lock (state.SyncRoot) {
				state.LastError = null;
				state.LastErrorCode = LumineNativeError.Ok;
				return action(state);
			}
		} catch (Exception ex) {
			SetError(handle, ex);
			return failure;
		}
	}

	private static void SetError(nint handle, Exception exception) {
		var code = Classify(exception);
		try {
			if (handle != 0) {
				var state = GetState(handle);
				state.LastError = exception.Message;
				state.LastErrorCode = code;
			} else {
				s_lastGlobalError = exception.Message;
				s_lastGlobalErrorCode = code;
			}
		} catch {
			s_lastGlobalError = exception.Message;
			s_lastGlobalErrorCode = code;
		}
	}

	private static LumineNativeError Classify(Exception exception) => exception switch {
		LumineExecutionAbortException { Reason: LumineExecutionAbortReason.Interrupted } => LumineNativeError.Interrupted,
		LumineExecutionAbortException => LumineNativeError.BudgetExceeded,
		ArgumentException => LumineNativeError.InvalidArgument,
		_ when exception.Message.StartsWith("Sandbox denied",
			StringComparison.Ordinal) => LumineNativeError.AccessDenied,
		LumineLoadException or FileNotFoundException or DirectoryNotFoundException or InvalidDataException => LumineNativeError.Load,
		LumineTrap => LumineNativeError.Trap,
		NotSupportedException => LumineNativeError.Unsupported,
		_ when exception.Message.Contains("JIT", StringComparison.OrdinalIgnoreCase) => LumineNativeError.Jit,
		_ => LumineNativeError.Internal
	};

	private static nuint CopyUtf8(string text, byte* buffer, nuint capacity) {
		var bytes = Encoding.UTF8.GetBytes(text);
		if (buffer != null && capacity > 0) {
			var available = capacity - 1;
			var copyLength = checked((int)((nuint)bytes.Length < available ? (nuint)bytes.Length : available));
			bytes.AsSpan(0, copyLength).CopyTo(new Span<byte>(buffer, copyLength));
			buffer[copyLength] = 0;
		}
		return (nuint)bytes.Length;
	}
}
