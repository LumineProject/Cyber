namespace Lumine;

internal delegate LValue LumineJitCallDispatcher(LumineAssembly module, int functionIndex, LValue[] args, int depth);

/// <summary>Execution policy used by the reusable embedding surface.</summary>
public enum LumineExecutionMode {
	/// <summary>Always execute through the verified Lumine bytecode interpreter.</summary>
	Interpreter,

	/// <summary>Use a registered JIT provider when it supports the module, otherwise interpret.</summary>
	Auto,

	/// <summary>Prefer JIT execution. If JIT is disabled by policy or unavailable, execute in the interpreter.</summary>
	Jit
}

/// <summary>
/// Optional JIT plug-in contract. It intentionally receives the same VM instance so JIT code
/// and interpreted code share the exact host bindings, virtual memory and runtime-service state.
/// Providers implemented outside Lumine.Runtime should bind <see cref="ILumineJitRuntime"/> through
/// <see cref="LumineRuntimeJitBridge.Bind"/> instead of depending on VM internals. A provider may
/// tier individual exports while leaving unsupported functions interpreted.
/// </summary>
public interface ILumineJitProvider {
	string Name { get; }
	bool CanExecute(LumineAssembly assembly, out string? reason);
	LValue Run(LumineVm vm, ReadOnlySpan<LValue> args);
	LValue InvokeExport(LumineVm vm, string name, ReadOnlySpan<LValue> args);
}

public sealed record LumineEmbeddingOptions {
	public LumineHost? Host { get; init; }
	public LumineExecutionMode ExecutionMode { get; init; } = LumineExecutionMode.Auto;
	public ILumineJitProvider? JitProvider { get; init; }
	public int MaxCallDepth { get; init; } = LumineVm.MaximumSafeCallDepth;
	public ulong MaxMemoryBytes { get; init; } = int.MaxValue;
	public LumineExecutionLimits ExecutionLimits { get; init; } = LumineExecutionLimits.Unlimited;
	public IReadOnlyList<string> ProbingPaths { get; init; } = [];
	public LumineSecurityPolicy SecurityPolicy { get; init; } = LumineSecurityPolicy.Trusted();
}

public sealed record LumineExportDescriptor(
	string Name,
	LType ReturnType,
	IReadOnlyList<LType> ParameterTypes,
	int FunctionIndex);

/// <summary>
/// Persistent, engine-friendly Lumine VM session. Unlike LumineRuntime.Execute this object keeps
/// VM memory and script state alive across calls, which is the normal model for game scripting.
/// Host functions may be registered before or after loading because the same LumineHost instance
/// is retained for the whole session.
/// </summary>
public sealed class LumineScriptEngine : IDisposable {
	private readonly object _gate = new();
	private readonly LumineEmbeddingOptions _options;
	private LumineLoadContext _loadContext;
	private LumineVm _vm;
	private string? _assemblyPath;
	private bool _disposed;

	private LumineScriptEngine(
		LumineAssembly assembly,
		LumineLoadContext loadContext,
		LumineHost host,
		LumineEmbeddingOptions options,
		string? assemblyPath) {
		_options = options;
		_loadContext = loadContext;
		_assemblyPath = assemblyPath;
		ActiveExecutionMode = ResolveExecutionMode(assembly, options);
		_vm = CreateVm(assembly, loadContext, host, options);
	}

	public LumineAssembly Assembly => _vm.Module;
	public LumineVm Vm => _vm;
	public LumineHost Host => _vm.Host;
	public LumineMemory Memory => _vm.Memory;
	public LumineRuntimeServices Services => _vm.Services;
	public LumineExecutionMode RequestedExecutionMode => _options.ExecutionMode;
	public LumineExecutionMode ActiveExecutionMode { get; private set; }
	public LumineSecurityPolicy SecurityPolicy => _vm.SecurityPolicy;
	public LumineExecutionLimits ExecutionLimits {
		get => _vm.ExecutionLimits;
		set => _vm.ExecutionLimits = value;
	}
	public LumineExecutionStatistics LastExecutionStatistics => _vm.LastExecutionStatistics;

	/// <summary>Asynchronously asks the currently executing top-level call to abort at its next checkpoint.</summary>
	public void RequestInterrupt() => _vm.RequestInterrupt();
	public void ClearInterrupt() => _vm.ClearInterrupt();

	public IReadOnlyList<LumineExportDescriptor> Exports => Assembly.Functions
		.Select((function, index) => (function, index))
		.Where(item => item.function.IsExported)
		.Select(item => new LumineExportDescriptor(
			item.function.Name,
			item.function.ReturnType,
			item.function.ParameterTypes,
			item.index))
		.ToArray();

	public static LumineScriptEngine Load(string assemblyPath, LumineEmbeddingOptions? options = null) {
		options ??= new LumineEmbeddingOptions();
		var fullPath = Path.GetFullPath(assemblyPath);
		var context = CreateLoadContext(Path.GetDirectoryName(fullPath), options);
		try {
			var assembly = context.LoadFromAssemblyPath(fullPath);
			ValidateRuntimeConfiguration(fullPath, assembly);
			return new LumineScriptEngine(assembly, context, options.Host ?? LumineHost.CreateDefault(),
				options, fullPath);
		} catch {
			context.Unload();
			throw;
		}
	}

	public static LumineScriptEngine LoadBytes(
		byte[] image,
		string? baseDirectory = null,
		LumineEmbeddingOptions? options = null) {
		ArgumentNullException.ThrowIfNull(image);
		options ??= new LumineEmbeddingOptions();
		var context = CreateLoadContext(baseDirectory, options);
		try {
			var assembly = context.LoadFromBytes(image);
			return new LumineScriptEngine(assembly, context, options.Host ?? LumineHost.CreateDefault(), options, null);
		} catch {
			context.Unload();
			throw;
		}
	}

	public LValue Run(params LValue[] args) {
		ThrowIfDisposed();
		lock (_gate) {
			var entry = Assembly.EntryFunction;
			return ShouldJit(entry)
				? _options.JitProvider!.Run(_vm, args)
				: _vm.Run(args);
		}
	}

	public LValue Invoke(string exportName, params LValue[] args) {
		ArgumentException.ThrowIfNullOrWhiteSpace(exportName);
		ThrowIfDisposed();
		lock (_gate) {
			var types = new LType[args.Length];
			for (var i = 0; i < args.Length; i++) types[i] = args[i].Type;
			var functionIndex = _vm.ResolveExport(exportName, types);
			return ShouldJit(functionIndex)
				? _options.JitProvider!.InvokeExport(_vm, exportName, args)
				: _vm.Invoke(functionIndex, args);
		}
	}

	public bool HasExport(string exportName, params LType[] parameterTypes) {
		ArgumentException.ThrowIfNullOrWhiteSpace(exportName);
		ThrowIfDisposed();
		return Assembly.Functions.Any(function =>
			function.IsExported &&
			string.Equals(function.Name, exportName, StringComparison.Ordinal) &&
			function.ParameterTypes.SequenceEqual(parameterTypes));
	}

	/// <summary>
	/// Reloads a file-backed script assembly into a fresh VM while preserving host bindings.
	/// VM memory/runtime handles are deliberately reset so stale pointers or task handles cannot
	/// cross an assembly generation boundary.
	/// </summary>
	public void Reload() {
		ThrowIfDisposed();
		if (_assemblyPath is null)
			throw new InvalidOperationException("This script session was loaded from bytes; call Reload(byte[]) instead.");
		ReloadCore(context => context.LoadFromAssemblyPath(_assemblyPath), Path.GetDirectoryName(_assemblyPath));
	}

	public void Reload(byte[] image, string? baseDirectory = null) {
		ArgumentNullException.ThrowIfNull(image);
		ThrowIfDisposed();
		ReloadCore(context => context.LoadFromBytes(image), baseDirectory);
		_assemblyPath = null;
	}

	private void ReloadCore(Func<LumineLoadContext, LumineAssembly> loader, string? baseDirectory) {
		lock (_gate) {
			var nextContext = CreateLoadContext(baseDirectory, _options);
			try {
				var nextAssembly = loader(nextContext);
				var nextMode = ResolveExecutionMode(nextAssembly, _options);
				var currentLimits = _vm.ExecutionLimits;
				var currentMaxCallDepth = _vm.MaxCallDepth;
				var nextVm = CreateVm(nextAssembly, nextContext, Host, _options);
				nextVm.ExecutionLimits = currentLimits;
				nextVm.MaxCallDepth = currentMaxCallDepth;

				var previousVm = _vm;
				var previousContext = _loadContext;
				_vm = nextVm;
				_loadContext = nextContext;
				ActiveExecutionMode = nextMode;
				previousVm.Dispose();
				previousContext.Unload();
			} catch {
				nextContext.Unload();
				throw;
			}
		}
	}

	private static LumineVm CreateVm(
		LumineAssembly assembly,
		LumineLoadContext context,
		LumineHost host,
		LumineEmbeddingOptions options) {
		if (options.MaxCallDepth <= 0)
			throw new ArgumentOutOfRangeException(nameof(options.MaxCallDepth), "MaxCallDepth must be positive.");
		if (options.MaxMemoryBytes < 64)
			throw new ArgumentOutOfRangeException(nameof(options.MaxMemoryBytes),
				"MaxMemoryBytes must be at least 64 bytes.");
		return new LumineVm(
			assembly,
			host,
			memory: new LumineMemory(maxBytes: options.MaxMemoryBytes),
			loadContext: context,
			securityPolicy: options.SecurityPolicy,
			executionLimits: options.ExecutionLimits) {
			MaxCallDepth = options.MaxCallDepth
		};
	}

	private static LumineLoadContext CreateLoadContext(string? baseDirectory, LumineEmbeddingOptions options) {
		var context = new LumineLoadContext(baseDirectory, options.SecurityPolicy);
		foreach (var probingPath in options.ProbingPaths)
			context.AddProbingPath(probingPath);
		return context;
	}

	private static LumineExecutionMode ResolveExecutionMode(LumineAssembly assembly, LumineEmbeddingOptions options) {
		// Execution mode is a preference, never a liveness requirement. Bytecode must stay
		// executable when runtime JIT is unavailable, disabled by the sandbox, or unsupported.
		if (options.ExecutionMode == LumineExecutionMode.Interpreter)
			return LumineExecutionMode.Interpreter;
		if (!options.SecurityPolicy.Has(LumineCapability.RuntimeJit))
			return LumineExecutionMode.Interpreter;
		if (options.JitProvider is not null && options.JitProvider.CanExecute(assembly, out _))
			return LumineExecutionMode.Jit;
		return LumineExecutionMode.Interpreter;
	}

	private bool ShouldJit(int functionIndex) {
		if (ActiveExecutionMode != LumineExecutionMode.Jit || _options.JitProvider is null) return false;
		if (!SecurityPolicy.Has(LumineCapability.RuntimeJit)) return false;
		if ((uint)functionIndex >= (uint)Assembly.Functions.Length) return false;
		return Assembly.Functions[functionIndex].ExecutionHint != LumineFunctionExecutionHint.NoRuntimeJit;
	}

	private static void ValidateRuntimeConfiguration(string fullPath, LumineAssembly assembly) {
		if (assembly.Kind != LumineAssemblyKind.Executable) return;
		if (!string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase)) return;
		var configuration = LumineRuntimeConfiguration.LoadForAssembly(fullPath);
		configuration?.ValidateInstalledRuntime();
	}

	private void ThrowIfDisposed() {
		ObjectDisposedException.ThrowIf(_disposed, this);
	}

	public void Dispose() {
		if (_disposed) return;
		lock (_gate) {
			if (_disposed) return;
			_disposed = true;
			_vm.Dispose();
			_loadContext.Unload();
		}
	}
}
