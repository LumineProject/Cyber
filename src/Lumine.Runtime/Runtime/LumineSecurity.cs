namespace Lumine;

/// <summary>
/// Runtime capabilities granted to a Lumine script. Capabilities are checked by the VM itself,
/// therefore the same policy applies to interpreter, runtime JIT and NativeAOT embedding.
/// </summary>
[Flags]
public enum LumineCapability : ulong {
	None = 0,

	/// <summary>Allow the runtime to allocate executable memory and use the runtime JIT.</summary>
	RuntimeJit = 1UL << 0,

	/// <summary>Allow arbitrary engine/application host imports, subject to the optional allow-list.</summary>
	HostCalls = 1UL << 1,

	/// <summary>Allow console/stdout/stderr host services.</summary>
	Console = 1UL << 2,

	/// <summary>Allow tasks, actors and channels that may schedule work.</summary>
	AsyncRuntime = 1UL << 3,

	/// <summary>Allow OS-backed thread creation/sleep/yield runtime services.</summary>
	Threads = 1UL << 4,

	/// <summary>Allow runtime reflection/type metadata host services.</summary>
	Reflection = 1UL << 5,

	/// <summary>Allow loading referenced Lumine assemblies by probing the host file system.</summary>
	AssemblyFileLoading = 1UL << 6,

	/// <summary>Allow file-system host services (reserved prefixes cyber.fs/std.fs).</summary>
	FileSystem = 1UL << 7,

	/// <summary>Allow network host services (reserved prefixes cyber.net/std.net).</summary>
	Network = 1UL << 8,

	/// <summary>Allow process creation/control host services.</summary>
	Process = 1UL << 9,

	/// <summary>Allow environment-variable/current-directory style host services.</summary>
	Environment = 1UL << 10,

	/// <summary>Allow wall-clock/time-zone host services. Pure deterministic timers can be supplied as custom host APIs instead.</summary>
	OperatingSystemTime = 1UL << 11,

	/// <summary>Allow native/dynamic-library host bridges if an embedding host provides them.</summary>
	NativeLibraryLoading = 1UL << 12,

	/// <summary>Allow native ABI/FFI host bridges if an embedding host provides them.</summary>
	NativeInterop = 1UL << 13,

	/// <summary>Allow access to operating-system cryptographic entropy.</summary>
	Entropy = 1UL << 14,

	All = ulong.MaxValue,
}

/// <summary>
/// Mutable per-VM sandbox policy. Mutating the policy affects subsequent calls immediately;
/// already allocated VM memory remains valid. Revoking RuntimeJit causes dispatch to fall back
/// to the interpreter, so policy changes never make ordinary bytecode unexecutable.
/// </summary>
public sealed class LumineSecurityPolicy {
	private readonly HashSet<string> _allowedHostImports = new(StringComparer.Ordinal);
	private readonly HashSet<string> _deniedHostImports = new(StringComparer.Ordinal);
	private readonly HashSet<string> _allowedAssemblies = new(StringComparer.Ordinal);

	public LumineSecurityPolicy(LumineCapability capabilities = LumineCapability.All) {
		Capabilities = capabilities;
	}

	public LumineCapability Capabilities { get; set; }

	/// <summary>
	/// When false (default), an empty host allow-list means "no additional name restriction".
	/// When true, every host import must also be explicitly present in AllowedHostImports.
	/// </summary>
	public bool EnforceHostAllowList { get; set; }

	/// <summary>
	/// When false (default), an empty assembly allow-list means "no additional name restriction".
	/// When true, every referenced assembly must also be explicitly present in AllowedAssemblies.
	/// </summary>
	public bool EnforceAssemblyAllowList { get; set; }

	public IReadOnlyCollection<string> AllowedHostImports => _allowedHostImports;
	public IReadOnlyCollection<string> DeniedHostImports => _deniedHostImports;
	public IReadOnlyCollection<string> AllowedAssemblies => _allowedAssemblies;

	public static LumineSecurityPolicy Trusted() => new(LumineCapability.All);

	/// <summary>
	/// Game-script profile: console diagnostics remain available; file/network/process/environment access and thread creation are disabled,
	/// no native-library bridge and no file-system dependency probing. The host may explicitly expose
	/// engine callbacks through HostCalls. Runtime JIT is allowed because it does not grant the script
	/// access to the host address space by itself.
	/// </summary>
	public static LumineSecurityPolicy GameScriptSandbox() => new(
		LumineCapability.RuntimeJit |
		LumineCapability.HostCalls |
		LumineCapability.Console |
		LumineCapability.AsyncRuntime |
		LumineCapability.Reflection) {
		// Engine/application callbacks are an explicit authority boundary. Reserved runtime
		// services are controlled by their dedicated capability bits; arbitrary host imports
		// must be named explicitly by the embedding host.
		EnforceHostAllowList = true
	};

	/// <summary>
	/// Deterministic game-script profile. In addition to the normal OS isolation this disables
	/// tasks/actors/channels so scheduling cannot introduce runtime nondeterminism. Engine time,
	/// seeded RNG and simulation APIs can still be exposed explicitly through the host allow-list.
	/// </summary>
	public static LumineSecurityPolicy DeterministicGameScriptSandbox() => new(
		LumineCapability.RuntimeJit |
		LumineCapability.HostCalls |
		LumineCapability.Console |
		LumineCapability.Reflection) {
		EnforceHostAllowList = true
	};

	public bool Has(LumineCapability capability) => (Capabilities & capability) == capability;

	public void AllowHost(string name) {
		ValidateName(name, nameof(name));
		_deniedHostImports.Remove(name);
		_allowedHostImports.Add(name);
	}

	public void DenyHost(string name) {
		ValidateName(name, nameof(name));
		_allowedHostImports.Remove(name);
		_deniedHostImports.Add(name);
	}

	public void ClearHostAccessRules() {
		_allowedHostImports.Clear();
		_deniedHostImports.Clear();
		EnforceHostAllowList = false;
	}

	public void AllowAssembly(string name) {
		ValidateName(name, nameof(name));
		_allowedAssemblies.Add(name);
	}

	public void ClearAssemblyAllowList() {
		_allowedAssemblies.Clear();
		EnforceAssemblyAllowList = false;
	}

	public bool IsAssemblyAllowed(string name) {
		if (!EnforceAssemblyAllowList) return true;
		return _allowedAssemblies.Contains(name);
	}

	public bool IsHostImportAllowed(string name, out string? reason) {
		if (_deniedHostImports.Contains(name)) {
			reason = $"host import '{name}' is explicitly denied";
			return false;
		}

		var required = RequiredCapabilityForHostImport(name);
		if (required != LumineCapability.None && !Has(required)) {
			reason = $"host import '{name}' requires capability {required}";
			return false;
		}

		// The name allow-list protects arbitrary application/engine callbacks. Reserved
		// runtime namespaces are already isolated by dedicated capability bits (Console,
		// FileSystem, Network, Threads, ...), so math/memory/runtime services do not need to
		// be duplicated in a host-name allow-list.
		if (EnforceHostAllowList && required == LumineCapability.HostCalls && !_allowedHostImports.Contains(name)) {
			reason = $"application host import '{name}' is not present in the VM host allow-list";
			return false;
		}

		reason = null;
		return true;
	}

	public void DemandHostImport(string name) {
		if (!IsHostImportAllowed(name, out var reason))
			throw new LumineTrap($"Sandbox denied {reason}.");
	}

	public void DemandAssemblyReference(string name) {
		if (!IsAssemblyAllowed(name))
			throw new LumineLoadException($"Sandbox denied Lumine assembly reference '{name}'.");
	}

	/// <summary>Maps standard/reserved host-import namespaces to explicit capabilities.</summary>
	public static LumineCapability RequiredCapabilityForHostImport(string name) {
		if (StartsAny(name, "cyber.console.", "cyber.sys.console.", "std.io.print",
			"std.io.println")) return LumineCapability.Console;
		if (StartsAny(name, "cyber.thread.")) return LumineCapability.Threads;
		if (StartsAny(name, "cyber.task.", "cyber.actor.", "cyber.channel.")) return LumineCapability.AsyncRuntime;
		if (StartsAny(name, "cyber.reflect.", "std.reflect.")) return LumineCapability.Reflection;
		if (StartsAny(name, "cyber.fs.", "std.fs.", "cyber.file.", "std.file.")) return LumineCapability.FileSystem;
		if (StartsAny(name, "cyber.net.", "std.net.", "cyber.socket.", "std.socket.")) return LumineCapability.Network;
		if (StartsAny(name, "cyber.process.", "std.process.")) return LumineCapability.Process;
		if (StartsAny(name, "cyber.env.", "std.env.", "cyber.os.environment.")) return LumineCapability.Environment;
		if (StartsAny(name, "cyber.time.wall.", "cyber.time.zone.", "cyber.time.monotonic.", "std.time.wall.",
			"std.time.zone.")) return LumineCapability.OperatingSystemTime;
		if (StartsAny(name, "cyber.random.secure.", "cyber.crypto.random.", "std.random.secure.",
			"std.crypto.random.")) return LumineCapability.Entropy;
		if (StartsAny(name, "native.load:", "native.dll:", "native.so:",
			"native.dylib:")) return LumineCapability.NativeLibraryLoading;
		if (StartsAny(name, "native.c:", "native.ffi:", "native.call:")) return LumineCapability.NativeInterop;

		// Pure math and VM-internal services are deterministic and do not escape the VM address
		// space. Collections and numerics are per-VM handle stores, not application host callbacks.
		// Network is intentionally handled above and remains capability-gated.
		if (StartsAny(name, "std.math.", "cyber.memory.", "cyber.collections.", "cyber.numerics.", "cyber.convert.",
			"cyber.value."))
			return LumineCapability.None;
		return LumineCapability.HostCalls;
	}

	private static bool StartsAny(string value, params string[] prefixes) =>
		prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.Ordinal));

	private static void ValidateName(string name, string parameterName) {
		if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name cannot be empty.", parameterName);
	}
}
