using Cyber.Compiler.Infrastructure;
namespace Cyber.Compiler.Project;

public enum CyberOutputType {
	Executable,
	Library
}

public enum CyberRuntimeTarget {
	Lumine,
	Native
}

public enum CyberBackendKind {
	Lumine,
	Llvm,
	External
}

public enum CyberOptimizationLevel {
	Debug,
	Release
}

#pragma warning disable CA1720 // Object is the public native-library kind name.
public enum CyberNativeLibraryKind {
	Object,
	Static,
	Shared
}
#pragma warning restore CA1720

public sealed record CyberAssemblySource(
	string Path,
	IReadOnlyList<string> Architectures,
	IReadOnlyList<string> OperatingSystems,
	string? Cpu,
	string? MinimumCpu,
	IReadOnlyList<string> RequiredTargetFeatures,
	IReadOnlyList<string> RequiredProjectFeatures,
	IReadOnlyList<string> Arguments) {
	public static CyberAssemblySource Unconditional(string path) =>
		new(path, [], [], null, null, [], [], []);
}

/* Explicit freestanding runtime hooks: provided by ordinary exported Cyber functions. */
public sealed record CyberMemoryHooks(string Alloc, string Free, string Copy, string Set) {
	public static CyberMemoryHooks Hosted { get; } = new("malloc", "free", "memcpy", "memset");
	public static CyberMemoryHooks Freestanding { get; } = new("cyber_alloc", "cyber_free", "cyber_memcpy",
		"cyber_memset");
}

public sealed record CyberNativeLinkOptions(
	IReadOnlyList<string> SearchPaths,
	IReadOnlyList<string> Libraries,
	IReadOnlyList<string> Arguments,
	IReadOnlyList<CyberAssemblySource> AssemblySources) {
	public static CyberNativeLinkOptions Empty { get; } = new([], [], [], []);

	/// <summary>Clang-compatible driver (default) or direct ld-style linker.</summary>
	public string Driver { get; init; } = "clang";
	public string? Tool { get; init; }
	public string? Script { get; init; }
	public string? EntrySymbol { get; init; }
	public string? MapFile { get; init; }
	public string? ObjcopyTool { get; init; }
	public IReadOnlyList<string> Formats { get; init; } = [];
	public bool? NoStandardLibrary { get; init; }
	public CyberMemoryHooks? Memory { get; init; }
}


public sealed record CyberCInteropWrapperOptions(
	bool Enabled,
	IReadOnlyList<string> Variants,
	IReadOnlyList<string> ExcludeFunctions,
	IReadOnlyList<string> PointerOnlyFunctions) {
	public static CyberCInteropWrapperOptions Default { get; } = new(
		true, ["char8", "string8", "string"], [], []);

	public bool Allows(string function) => Enabled
		&& !ExcludeFunctions.Contains(function, StringComparer.Ordinal)
		&& !PointerOnlyFunctions.Contains(function, StringComparer.Ordinal);
}

public sealed record CyberCInteropOptions(
	string? ClangTool,
	string? ClangCppTool,
	string HeaderLanguage,
	string CStandard,
	string CppStandard,
	IReadOnlyList<string> IncludePaths,
	IReadOnlyList<string> Defines,
	IReadOnlyList<string> Arguments,
	IReadOnlyList<string> Sources,
	CyberCInteropWrapperOptions Wrappers) {
	public static CyberCInteropOptions Empty { get; } = new(
		null, null, "auto", "c17", "c++20", [], [], [], [], CyberCInteropWrapperOptions.Default);

	public bool HasNativeSources => Sources.Count != 0;
}


public enum CyberGeneratorPhase {
	Syntax,
	LowIr
}

public sealed record CyberGeneratorReference(string ProjectPath,
	CyberGeneratorPhase Phase = CyberGeneratorPhase.Syntax);

public sealed record CyberPackageReference(
	string Module,
	string? Path = null,
	string MinimumVersion = "0.0.0",
	string? MaximumVersionExclusive = null,
	bool Optional = false) {
	// Git dependencies are resolved to a full commit SHA and a content hash in cyber.lock.
	// File is a repository-relative .cylib or single-file .cyber source module.
	public string? Git { get; init; }
	public string? GitRef { get; init; }
	public string? GitFile { get; init; }
}

public enum CyberDependencyLockMode { Update, Frozen }


/// <summary>
/// Out-of-process backend contract v1. Cyber invokes a configured executable without a
/// shell, sends a versioned Low IR document, and checks the declared output artifact.
/// Backends are explicitly configured per project, never auto-loaded from the PATH.
/// </summary>
public sealed record CyberExternalBackendOptions(
	string Executable,
	IReadOnlyList<string> Arguments,
	IReadOnlyList<string> SupportedTriples,
	IReadOnlyList<string> SupportedProfiles,
	int TimeoutSeconds = 120);

public sealed record CyberCodegenOptions(
	bool NoRedZone = false,
	bool FramePointer = false,
	bool NoBuiltins = false,
	string CodeModel = "default",
	string RelocationModel = "default",
	bool FunctionSections = false,
	bool DataSections = false,
	string StackProtector = "default",
	bool NoUnwindTables = false);

public sealed record CyberTargetOptions(
	CyberRuntimeTarget Runtime = CyberRuntimeTarget.Lumine,
	CyberBackendKind Backend = CyberBackendKind.Lumine,
	string? Triple = null,
	string? Cpu = null,
	string? Features = null,
	string? LlvmTool = null,
	bool UseAppHost = true,
	string LumineRuntimeVersion = CyberToolchainInfo.MinimumLumineRuntimeVersion,
	string LumineRollForward = "latestPatch",
	string? AppHostTool = null,
	CyberNativeLibraryKind NativeLibraryKind = CyberNativeLibraryKind.Object,
	bool Freestanding = false,
	string? LinkerScript = null,
	string? ArchiverTool = null,
	string EntrySymbol = "main",
	string Endian = "auto",
	string? Sysroot = null) {
	public string BackendId { get; init; } = Backend switch {
		CyberBackendKind.Lumine => "lumine",
		CyberBackendKind.Llvm => "llvm",
		_ => "external"
	};
	/// <summary>Explicit pointer ABI for architectures not built into the compiler's target table.</summary>
	public CyberCodegenOptions Codegen { get; init; } = new();
	public int? PointerBitsOverride { get; init; }
	public CyberExternalBackendOptions? ExternalBackend { get; init; }
	public bool IsNativeLlvm => Runtime == CyberRuntimeTarget.Native && Backend == CyberBackendKind.Llvm;
	public bool IsNative => Runtime == CyberRuntimeTarget.Native;

	/// <summary>
	/// Stable key used to match CYLIB native payloads. A generic "host" key is
	/// intentionally avoided so a package produced on Linux cannot be mistaken
	/// for a Windows/macOS host payload. Explicit LLVM triples remain canonical.
	/// </summary>
	public string NativePackageTargetKey => !string.IsNullOrWhiteSpace(Triple)
		? Triple!
		: $"host-{HostArchitecture()}-{HostOperatingSystem()}";

	private static string HostOperatingSystem() {
		if (OperatingSystem.IsWindows()) return "windows";
		if (OperatingSystem.IsLinux()) return "linux";
		if (OperatingSystem.IsMacOS()) return "macos";
		if (OperatingSystem.IsFreeBSD()) return "freebsd";
		return "unknown";
	}

	private static string HostArchitecture() => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch {
		System.Runtime.InteropServices.Architecture.X64 => "x64",
		System.Runtime.InteropServices.Architecture.X86 => "x86",
		System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
		System.Runtime.InteropServices.Architecture.Arm => "arm",
		_ => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
	};
}


public enum CyberLanguageProfile {
	Standard,
	Freestanding,
	Script
}

#pragma warning disable CA1720 // Pointer is the language sugar mode name.
public enum CyberArraySugarMode {
	Pointer,
	Custom
}
#pragma warning restore CA1720

public enum CyberStringSugarMode {
	Standard,
	ZeroTerminatedUtf8,
	Custom
}

/// <summary>
/// Compiler-facing desugaring contract. These settings describe how surface syntax maps
/// to source-owned library/runtime types. The compiler does not implement the bound types.
/// </summary>
public sealed record CyberLanguageBindings(
	CyberLanguageProfile Profile,
	CyberArraySugarMode Arrays,
	CyberStringSugarMode Strings,
	string? ArrayType = null,
	string? StringType = null,
	string? StringLiteralFactory = null,
	string? StringConcat = null,
	IReadOnlyList<string>? ImplicitModules = null) {
	public static CyberLanguageBindings Standard { get; } = new(
		CyberLanguageProfile.Standard, CyberArraySugarMode.Custom, CyberStringSugarMode.Standard,
		ArrayType: "Array",
		ImplicitModules: ["std/core", "std/string", "std/system", "std/console"]);

	public static CyberLanguageBindings Freestanding { get; } = new(
		CyberLanguageProfile.Freestanding, CyberArraySugarMode.Pointer, CyberStringSugarMode.ZeroTerminatedUtf8,
		StringType: "char8*", ImplicitModules: []);

	// Scripts use the standard surface bindings, but always compile to Lumine bytecode.
	public static CyberLanguageBindings Script { get; } = Standard with { Profile = CyberLanguageProfile.Script };

	public IReadOnlyList<string> Modules => ImplicitModules ?? [];
	public bool UsesPointerArrays => Arrays == CyberArraySugarMode.Pointer;
	public bool UsesZeroTerminatedStrings => Strings == CyberStringSugarMode.ZeroTerminatedUtf8;
}

public enum CyberStringMode {
	None,
	Ascii,
	Utf8,
	Utf16,
	Utf32,
	Custom
}

/// <summary>
/// Project-level definition of the source-language <c>string</c> alias.
/// It is intentionally not a VM primitive: the compiler maps <c>string</c>
/// to an ordinary class supplied by the standard library or by the project.
/// </summary>
public sealed record CyberStringDefinition(CyberStringMode Mode, string? CustomType = null) {
	public static CyberStringDefinition Default { get; } = new(CyberStringMode.Utf16);

	public string? TypeName => Mode switch {
		CyberStringMode.None => null,
		CyberStringMode.Ascii => "String<u8, AsciiEncoding>",
		CyberStringMode.Utf8 => "String<u8, Utf8Encoding>",
		CyberStringMode.Utf16 => "String<u16, Utf16Encoding>",
		CyberStringMode.Utf32 => "String<u32, Utf32Encoding>",
		CyberStringMode.Custom => CustomType,
		_ => throw new InvalidOperationException($"Unsupported string mode {Mode}.")
	};

	public string AbiName => Mode switch {
		CyberStringMode.None => "cyber.string.none.v1",
		CyberStringMode.Ascii => "cyber.string.ascii.v1",
		CyberStringMode.Utf8 => "cyber.string.utf8.v1",
		CyberStringMode.Utf16 => "cyber.string.utf16.v1",
		CyberStringMode.Utf32 => "cyber.string.utf32.v1",
		CyberStringMode.Custom => $"cyber.string.custom:{CustomType}.v1",
		_ => throw new InvalidOperationException($"Unsupported string mode {Mode}.")
	};
}

public sealed record CyberDiagnosticOptions(
	string ThrowsDeclarations = "required",
	string NullForgiving = "off",
	string PossiblyNull = "warning");


public sealed record CyberSandboxOptions(
	string Profile,
	bool AllowNativeTarget,
	bool AllowInlineAssembly,
	bool AllowNativeInterop,
	bool AllowNativeLibraries,
	bool AllowConsole,
	bool AllowThreads,
	bool AllowAsyncRuntime,
	bool AllowFileSystem,
	bool AllowNetwork,
	bool AllowProcess,
	bool AllowEnvironment,
	bool AllowOperatingSystemTime,
	bool AllowEntropy,
	bool AllowUnsafeMemory,
	bool AllowReflection,
	bool ManagedClassesByDefault) {
	/// <summary>Full systems profile. Raw pointers, FFI and manual class lifetime remain available.</summary>
	public static CyberSandboxOptions Trusted { get; } = new(
		"trusted", true, true, true, true,
		true, true, true, true, true, true, true, true, true,
		true, true, false);

	/// <summary>High-level gameplay profile. User classes are GC managed and raw pointers/unsafe memory are unavailable.</summary>
	public static CyberSandboxOptions GameScript { get; } = new(
		"gameScript", false, false, false, false,
		true, false, true, false, false, false, false, false, false,
		false, true, true);

	/// <summary>Deterministic gameplay profile: GameScript plus no async runtime or OS-facing nondeterminism.</summary>
	public static CyberSandboxOptions DeterministicGameScript { get; } = new(
		"deterministicGameScript", false, false, false, false,
		true, false, false, false, false, false, false, false, false,
		false, true, true);

	public bool IsGameScript => Profile is "gameScript" or "deterministicGameScript";

	public bool IsRuntimeImportAllowed(string name, out string? reason) {
		if ((name.StartsWith("cyber.console.", StringComparison.Ordinal) || name.StartsWith("cyber.sys.console.",
			StringComparison.Ordinal) || name.StartsWith("std.io.print", StringComparison.Ordinal) ||
			name.StartsWith("std.io.println", StringComparison.Ordinal)) && !AllowConsole)
			return Deny("console I/O", out reason);
		if (name.StartsWith("cyber.thread.", StringComparison.Ordinal) && !AllowThreads)
			return Deny("OS threads", out reason);
		if ((name.StartsWith("cyber.task.", StringComparison.Ordinal) || name.StartsWith("cyber.actor.",
			StringComparison.Ordinal) || name.StartsWith("cyber.channel.", StringComparison.Ordinal)) &&
			!AllowAsyncRuntime)
			return Deny("async runtime", out reason);
		if ((name.StartsWith("cyber.fs.", StringComparison.Ordinal) || name.StartsWith("std.fs.",
			StringComparison.Ordinal) || name.StartsWith("cyber.file.", StringComparison.Ordinal)) && !AllowFileSystem)
			return Deny("file system", out reason);
		if ((name.StartsWith("cyber.net.", StringComparison.Ordinal) || name.StartsWith("std.net.",
			StringComparison.Ordinal) || name.StartsWith("cyber.socket.", StringComparison.Ordinal)) && !AllowNetwork)
			return Deny("network", out reason);
		if ((name.StartsWith("cyber.process.", StringComparison.Ordinal) || name.StartsWith("std.process.",
			StringComparison.Ordinal)) && !AllowProcess)
			return Deny("process control", out reason);
		if ((name.StartsWith("cyber.env.", StringComparison.Ordinal) || name.StartsWith("std.env.",
			StringComparison.Ordinal) || name.StartsWith("cyber.os.environment.", StringComparison.Ordinal)) &&
			!AllowEnvironment)
			return Deny("environment/OS state", out reason);
		if ((name.StartsWith("cyber.time.wall.", StringComparison.Ordinal) || name.StartsWith("cyber.time.zone.",
			StringComparison.Ordinal) || name.StartsWith("cyber.time.monotonic.", StringComparison.Ordinal) ||
			name.StartsWith("std.time.wall.", StringComparison.Ordinal) || name.StartsWith("std.time.zone.",
			StringComparison.Ordinal) || name.StartsWith("std.time.monotonic.", StringComparison.Ordinal)) &&
			!AllowOperatingSystemTime)
			return Deny("wall-clock/time-zone/monotonic OS services", out reason);
		if ((name.StartsWith("cyber.random.secure.", StringComparison.Ordinal) ||
			name.StartsWith("cyber.crypto.random.", StringComparison.Ordinal) || name.StartsWith("std.random.secure.",
			StringComparison.Ordinal) || name.StartsWith("std.crypto.random.", StringComparison.Ordinal)) &&
			!AllowEntropy)
			return Deny("operating-system entropy", out reason);
		if ((name.StartsWith("native.", StringComparison.Ordinal) || name.StartsWith("native.c:",
			StringComparison.Ordinal)) && !AllowNativeInterop)
			return Deny("native interop", out reason);
		reason = null;
		return true;
	}

	private static bool Deny(string capability, out string? reason) {
		reason = capability;
		return false;
	}
}

public sealed record CyberProject(
	string ProjectFile,
	string Name,
	CyberOutputType OutputType,
	string RootSource,
	string EntryPoint,
	string OutputPath,
	CyberLanguageBindings Language,
	CyberStringDefinition StringDefinition,
	CyberDiagnosticOptions Diagnostics,
	CyberTargetOptions Target,
	CyberOptimizationLevel Optimization,
	IReadOnlyDictionary<string, bool> Features,
	IReadOnlyList<CyberPackageReference> Dependencies,
	CyberSandboxOptions Sandbox,
	CyberCInteropOptions CInterop,
	CyberNativeLinkOptions Link,
	IReadOnlyList<CyberGeneratorReference> Generators,
	IReadOnlyList<CyberProjectReference> ProjectReferences,
	IReadOnlyList<string> AdditionalFiles) {
	internal IReadOnlyDictionary<string, Cyber.Compiler.Packages.CpmRequirement>? Packages { get; init; }

	// Dependency resolution is per invocation; never stored in shared mutable globals.
	public CyberDependencyLockMode DependencyLockMode { get; init; } = CyberDependencyLockMode.Update;
	public bool OfflineDependencies { get; init; }
	public bool RefreshDependencies { get; init; }
	public bool RestoreDependencies { get; init; }

	// Used by the CYLIB packer: compile only explicitly imported modules, not the
	// normal application profile, and permit compiler-owned stdlib intrinsics.
	public bool IsStandardLibraryBuild { get; init; }

	// Separate object caches for different cross-compilation targets.
	public string? IntermediateDirectoryOverride { get; init; }
	public string ProjectDirectory => Path.GetDirectoryName(ProjectFile)
		?? throw new InvalidOperationException("Project path has no directory.");

	public string IntermediateDirectory => IntermediateDirectoryOverride ?? Path.Combine(ProjectDirectory,
		"obj", "cyber");

	public bool FeatureEnabled(string name) =>
		Features.TryGetValue(name, out var enabled) && enabled;

	public bool UsesLumineAppHost => Target.Runtime == CyberRuntimeTarget.Lumine
		&& OutputType == CyberOutputType.Executable
		&& Target.UseAppHost;

	/// <summary>
	/// Portable Lumine assembly payload. Like a framework-dependent .NET app,
	/// executable and library payloads use .dll; the Lumine header determines
	/// whether the file is an executable assembly or a library.
	/// </summary>
	public string LuminePayloadPath {
		get {
			if (Target.Runtime != CyberRuntimeTarget.Lumine)
				throw new InvalidOperationException("Native projects do not have a Lumine payload.");
			if (!UsesLumineAppHost)
				return OutputPath;

			var windows = Target.Triple?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
				|| (Target.Triple is null && OperatingSystem.IsWindows());
			if (windows)
				return Path.ChangeExtension(OutputPath, ".dll");

			return OutputPath + ".dll";
		}
	}

	public string? LumineRuntimeConfigPath {
		get {
			if (Target.Runtime != CyberRuntimeTarget.Lumine || OutputType != CyberOutputType.Executable)
				return null;
			var payload = LuminePayloadPath;
			var directory = Path.GetDirectoryName(payload)!;
			var file = Path.GetFileNameWithoutExtension(payload) + ".runtimeconfig.json";
			return Path.Combine(directory, file);
		}
	}
}
