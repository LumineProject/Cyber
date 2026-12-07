using Cyber.Compiler.Packages;
using System.Diagnostics;
using System.Text.Json;
using Cyber.Compiler;
using Cyber.Compiler.Compilation;
using Cyber.Compiler.Deployment;
using Cyber.Compiler.Interop;
using Cyber.Compiler.Infrastructure;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;
using Lumine;

if (args.Length == 0) {
	PrintHelp();
	return;
}

try {
	switch (args[0]) {
		case "build":
			BuildCommand(args);
			break;

		case "check":
			CheckCommand(args);
			break;

		case "package":
		case "cpm":
			CpmCommands.Run(args[1..]);
			break;

		case "restore":
			RestoreCommand(args);
			break;

		case "run":
			RunProjectCommand(args);
			break;

		case "emit-llvm":
			EmitLlvmCommand(args);
			break;

		case "workspace-list":
			WorkspaceListCommand(args);
			break;

		case "parse":
			ParseCommand(args);
			break;

		case "exec":
			RunLumineCommand(args);
			break;

		case "ide-symbols":
			IdeSymbolsCommand(args);
			break;

		case "ide-project":
			IdeProjectCommand(args);
			break;

		case "ide-capabilities":
			Console.WriteLine(JsonSerializer.Serialize(new {
				protocolVersion = 1,
				compilerVersion = GetCompilerVersion(),
				commands = IdeProtocol.Commands,
				supportsOverlay = true,
				supportsProjectProfiles = true,
				supportsCpm = true,
				packageFormatVersion = 1,
				packageLockVersion = 1
			}));
			break;

		case "ide-analyze":
			IdeAnalyzeCommand(args);
			break;

		case "ide-syntax":
			IdeSyntaxCommand(args);
			break;

		case "ide-builtins":
			IdeBuiltinsCommand(args);
			break;

		case "library-view":
			LibraryViewCommand(args);
			break;

		case "cinterop-view":
			CInteropViewCommand(args);
			break;

		case "layout":
			LayoutCommand(args);
			break;

		case "ide-layout":
			IdeLayoutCommand(args);
			break;

		case "pack-library":
			PackLibraryCommand(args);
			break;

		case "pack-source-library":
			PackSourceLibraryCommand(args);
			break;

		case "pack-project-library":
			PackProjectLibraryCommand(args);
			break;

		case "pack-native-library":
			PackNativeLibraryCommand(args);
			break;

		case "library-verify":
			VerifyLibraryCommand(args);
			break;

		case "library-inspect":
			InspectLibraryCommand(args);
			break;

		case "version":
		case "--version":
		case "-v":
			PrintCompilerVersion();
			break;

		default:
			Console.Error.WriteLine($"Unknown command '{args[0]}'.");
			PrintHelp();
			Environment.ExitCode = 2;
			break;
	}
} catch (Exception ex) when (ex is LumineTrap or LumineLoadException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or System.Text.Json.JsonException or System.Net.Http.HttpRequestException or OperationCanceledException) {
	Console.Error.WriteLine($"error: {ex.Message}");
	Environment.ExitCode = 1;
}

static void WorkspaceListCommand(string[] args) {
	var start = args.Length >= 2 ? Path.GetFullPath(args[1]) : Environment.CurrentDirectory;
	CyberWorkspace? workspace;
	if (File.Exists(start))
		workspace = CyberWorkspaceResolver.Load(start);
	else
		workspace = CyberWorkspaceResolver.FindWorkspace(start);
	if (workspace is null)
		throw new FileNotFoundException($"No Cyber workspace was found from '{start}'.");

	Console.WriteLine($"{workspace.Name} ({workspace.FilePath})");
	foreach (var project in workspace.Projects.OrderBy(entry => entry.Key, StringComparer.Ordinal))
		Console.WriteLine($"  {project.Key} -> {Path.GetRelativePath(workspace.Directory, project.Value)}");
}

static CyberProject LoadWithDependencyOptions(string[] args, bool isRestore = false) {
	if (args.Length < 2) throw new ArgumentException("A Cyber project path is required.");
	var locked = args.Contains("--locked", StringComparer.Ordinal);
	var offline = args.Contains("--offline", StringComparer.Ordinal);
	var update = args.Contains("--update", StringComparer.Ordinal);
	if (locked && update) throw new ArgumentException("--locked and --update cannot be combined.");
	if (offline && update) throw new ArgumentException("--offline and --update cannot be combined.");
	if (update && !isRestore) throw new ArgumentException("--update is only supported by cyberc restore.");
	var configurationIndex = Array.FindIndex(args, arg => arg is "--configuration" or "-c");
	var configuration = configurationIndex < 0 ? null
		: configurationIndex + 1 < args.Length ? args[configurationIndex + 1]
		: throw new ArgumentException("--configuration/-c requires Debug or Release.");
	if (configurationIndex >= 0 && (configuration is null || configuration.StartsWith("--", StringComparison.Ordinal)))
		throw new ArgumentException("--configuration/-c requires Debug or Release.");
	if (args.Contains("--release", StringComparer.Ordinal)) {
		if (configuration is not null) throw new ArgumentException("Do not combine --release with --configuration/-c.");
		configuration = "Release";
	}
	CyberOptimizationLevel? optimization = configuration?.ToLowerInvariant() switch {
		null => null,
		"debug" => CyberOptimizationLevel.Debug,
		"release" => CyberOptimizationLevel.Release,
		_ => throw new ArgumentException("--configuration/-c must be Debug or Release.")
	};
	var project = CyberProjectLoader.Load(args[1]);
	return project with {
		Optimization = optimization ?? project.Optimization,
		DependencyLockMode = locked ? CyberDependencyLockMode.Frozen : CyberDependencyLockMode.Update,
		OfflineDependencies = offline,
		RefreshDependencies = update
	};
}

static void RestoreCommand(string[] args) {
	var project = LoadWithDependencyOptions(args, isRestore: true) with { RestoreDependencies = true };
	if (project.Packages is not null) {
		CpmCommands.Restore(project, project.DependencyLockMode == CyberDependencyLockMode.Frozen,
			project.OfflineDependencies, project.RefreshDependencies);
		return;
	}
	var graph = CyberSourceGraph.Load(project.RootSource, project.ProjectDirectory,
		CyberStandardLibrary.RootForProject(project), CyberStandardLibrary.GetImplicitSources(project),
		project: project);
	PrintDiagnostics(graph.Diagnostics);
	if (graph.Diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error)) {
		Environment.ExitCode = 1;
		return;
	}
	Console.WriteLine($"Resolved {graph.Libraries.Count(l => !l.Manifest.Module.StartsWith("std/", StringComparison.Ordinal))} package(s).");
	Console.WriteLine("Dependency lock: " + Path.Combine(project.ProjectDirectory, "cyber.lock"));
}

static void CheckCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("check requires a Cyber project name or .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	var result = CyberLowCompilation.Build(project);
	PrintDiagnostics(result.Diagnostics);
	if (!result.Success) {
		Environment.ExitCode = 1;
		return;
	}

	Console.WriteLine($"Checked {Path.GetRelativePath(Environment.CurrentDirectory, project.ProjectFile)}");
	Console.WriteLine($"  sources:   {result.SourceGraph.Files.Count}");
	Console.WriteLine($"  functions: {result.Module!.Functions.Length}");
	Console.WriteLine($"  target:    {DescribeTarget(project)}");
}

static void BuildCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("build requires a Cyber project name or .cyberproj path.");
	var project = ApplyNativeOverrides(LoadWithDependencyOptions(args), args);

	if (project.Target.Runtime == CyberRuntimeTarget.Lumine) {
		var result = CyberCompilation.Build(project);
		PrintDiagnostics(result.Diagnostics);
		if (!result.Success) {
			Environment.ExitCode = 1;
			return;
		}

		var deployment = LumineAppHostBuilder.Build(project, result.Assembly!);
		if (!deployment.Success) {
			Console.Error.WriteLine($"error: failed to build Lumine apphost: {deployment.StandardError.Trim()}");
			Environment.ExitCode = 1;
			return;
		}
		PrintBuildSummary(project, result.SourceGraph.Files.Count, null, deployment);
		return;
	}

	if (project.Target.Backend == CyberBackendKind.External) {
		var external = CyberExternalBackendCompilation.Build(project);
		PrintDiagnostics(external.Diagnostics);
		if (!external.Success) {
			Environment.ExitCode = 1;
			return;
		}
		PrintBuildSummary(project, external.SourceGraph.Files.Count, null);
		Console.WriteLine($"  low ir:  {Path.GetRelativePath(Environment.CurrentDirectory, external.LowIrPath!)}");
		Console.WriteLine($"  backend: {project.Target.BackendId}");
		return;
	}

	var native = CyberNativeCompilation.Build(project);
	PrintDiagnostics(native.Diagnostics);
	if (!native.Success) {
		Environment.ExitCode = 1;
		return;
	}

	PrintBuildSummary(project, native.SourceGraph.Files.Count, native.LlvmIrPath);
}

// The packaging CLI controls native output without editing the developer's .cyberproj.
// Overrides are intentionally limited to toolchain/output settings, not source or sandbox policy.
static CyberProject ApplyNativeOverrides(CyberProject project, string[] args) {
	string? Option(string name) => GetOptionValue(args, name);
	var triple = Option("--target-triple");
	var llvmTool = Option("--llvm-tool");
	var cxxTool = Option("--cxx-tool");
	var archiver = Option("--archiver-tool");
	var sysroot = Option("--sysroot");
	var kind = Option("--library-kind");
	var output = Option("--output") ?? Option("-o");
	var intermediate = Option("--intermediate");
	if (triple is null && llvmTool is null && cxxTool is null && archiver is null && sysroot is null
		&& kind is null && output is null && intermediate is null)
		return project;
	if (!project.Target.IsNativeLlvm)
		throw new ArgumentException("Native build overrides require a native/llvm Cyber project.");
	var libraryKind = kind is null ? project.Target.NativeLibraryKind : kind.ToLowerInvariant() switch {
		"object" or "obj" => CyberNativeLibraryKind.Object,
		"static" or "staticlib" => CyberNativeLibraryKind.Static,
		"shared" or "sharedlib" => CyberNativeLibraryKind.Shared,
		_ => throw new ArgumentException("--library-kind must be object, static or shared.")
	};
	if (kind is not null && project.OutputType != CyberOutputType.Library)
		throw new ArgumentException("--library-kind requires an outputType=library project.");
	var target = project.Target with {
		Triple = triple ?? project.Target.Triple,
		LlvmTool = llvmTool ?? project.Target.LlvmTool,
		ArchiverTool = archiver ?? project.Target.ArchiverTool,
		Sysroot = sysroot ?? project.Target.Sysroot,
		NativeLibraryKind = libraryKind
	};
	return project with {
		Target = target,
		CInterop = project.CInterop with {
			ClangTool = llvmTool ?? project.CInterop.ClangTool,
			ClangCppTool = cxxTool ?? project.CInterop.ClangCppTool
		},
		OutputPath = output is null ? project.OutputPath : Path.GetFullPath(output),
		IntermediateDirectoryOverride = intermediate is null ? null : Path.GetFullPath(intermediate)
	};
}

static void RunProjectCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("run requires a Cyber project name or .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	if (project.OutputType != CyberOutputType.Executable)
		throw new ArgumentException("run requires an executable Cyber project.");
	if (project.Target.Freestanding)
		throw new ArgumentException("run cannot launch freestanding firmware on the host. Build it and use the target device or an emulator.");

	if (project.Target.Runtime == CyberRuntimeTarget.Lumine) {
		var result = CyberCompilation.Build(project);
		PrintDiagnostics(result.Diagnostics);
		if (!result.Success) {
			Environment.ExitCode = 1;
			return;
		}

		var deployment = LumineAppHostBuilder.Build(project, result.Assembly!);
		if (!deployment.Success) {
			Console.Error.WriteLine($"error: failed to build Lumine apphost: {deployment.StandardError.Trim()}");
			Environment.ExitCode = 1;
			return;
		}

		var forceAppHost = args.Contains("--apphost", StringComparer.Ordinal);
		if (forceAppHost) {
			if (!project.UsesLumineAppHost)
				throw new ArgumentException("--apphost requires target.appHost=true for a Lumine executable project.");
			Environment.ExitCode = RunProcess(project.OutputPath);
		} else {
			// Development run: the compiler already carries Lumine.Runtime, so do not
			// require a machine-wide runtime installation merely to execute the project.
			// The produced apphost remains framework-dependent when launched directly.
			var value = LumineRuntime.Execute(deployment.PayloadPath);
			if (value.Type == LType.I32) Environment.ExitCode = checked((int)value.AsI64());
		}
		return;
	}

	if (project.Target.Backend == CyberBackendKind.External) {
		var external = CyberExternalBackendCompilation.Build(project);
		PrintDiagnostics(external.Diagnostics);
		if (!external.Success) {
			Environment.ExitCode = 1;
			return;
		}
	} else {
		var native = CyberNativeCompilation.Build(project);
		PrintDiagnostics(native.Diagnostics);
		if (!native.Success) {
			Environment.ExitCode = 1;
			return;
		}
	}
	Environment.ExitCode = RunProcess(project.OutputPath);
}

static void EmitLlvmCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("emit-llvm requires a native/llvm Cyber project name or .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	var (low, llvmIr) = CyberNativeCompilation.EmitLlvm(project);
	PrintDiagnostics(low.Diagnostics);
	if (!low.Success || llvmIr is null) {
		Environment.ExitCode = 1;
		return;
	}

	var requestedOutput = GetOptionValue(args, "-o") ?? GetOptionValue(args, "--output");
	var path = requestedOutput is null
		? Path.Combine(project.IntermediateDirectory, project.Name + ".ll")
		: Path.GetFullPath(requestedOutput);
	Directory.CreateDirectory(Path.GetDirectoryName(path)!);
	File.WriteAllText(path, llvmIr);
	Console.WriteLine($"LLVM IR: {Path.GetRelativePath(Environment.CurrentDirectory, path)}");
}

static void LayoutCommand(string[] args) {
	if (args.Length < 2)
		throw new ArgumentException("layout requires a .cyberproj path and optionally a type name.");

	var project = LoadWithDependencyOptions(args);
	var result = CyberLowCompilation.AnalyzeTypeLayouts(project);
	PrintDiagnostics(result.Diagnostics);
	if (!result.Success) {
		Environment.ExitCode = 1;
		return;
	}

	var requestedType = args.Length >= 3 && !args[2].StartsWith("--", StringComparison.Ordinal)
		? args[2]
		: null;
	IReadOnlyList<CyberTypeLayout> layouts = result.Layouts;
	if (!string.IsNullOrWhiteSpace(requestedType)) {
		layouts = result.Layouts
			.Where(layout => string.Equals(layout.Name, requestedType, StringComparison.Ordinal))
			.ToArray();
		if (layouts.Count == 0)
			throw new ArgumentException($"Type '{requestedType}' has no concrete inspectable layout. Generic types are not materialized until layout monomorphization is implemented.");
	}

	if (args.Contains("--json", StringComparer.Ordinal)) {
		Console.WriteLine(CyberTypeLayoutFormatter.ToJson(layouts));
		return;
	}

	if (layouts.Count == 0) {
		Console.WriteLine("No concrete object/C-ABI layouts were found.");
		return;
	}

	for (var i = 0; i < layouts.Count; i++) {
		if (i != 0) Console.WriteLine();
		Console.Write(CyberTypeLayoutFormatter.Format(layouts[i]));
	}
}

static void IdeLayoutCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("ide-layout requires a .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	IReadOnlyDictionary<string, string>? overlays = null;
	var overlayPath = GetOptionValue(args, "--overlay");
	if (!string.IsNullOrWhiteSpace(overlayPath)) {
		var json = File.ReadAllText(Path.GetFullPath(overlayPath));
		overlays = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
			?? throw new InvalidDataException("IDE overlay JSON must be an object mapping source paths to source text.");
	}

	var result = CyberLowCompilation.AnalyzeTypeLayouts(project, overlays);
	if (!result.Success) {
		PrintDiagnostics(result.Diagnostics);
		Environment.ExitCode = 1;
		return;
	}
	Console.WriteLine(CyberTypeLayoutFormatter.ToJson(result.Layouts));
}

static void CInteropViewCommand(string[] args) {
	if (args.Length < 3)
		throw new ArgumentException("cinterop-view requires a .cyberproj path and a C/C++ header path.");

	var project = LoadWithDependencyOptions(args);
	if (!project.Target.IsNativeLlvm)
		throw new ArgumentException("cinterop-view requires target runtime=native, backend=llvm.");

	var header = Path.GetFullPath(args[2]);
	if (!File.Exists(header))
		throw new FileNotFoundException($"C/C++ header not found: {header}", header);
	if (!ClangHeaderImporter.IsHeaderPath(header))
		throw new ArgumentException($"Unsupported C/C++ header extension: {Path.GetExtension(header)}");

	var imported = ClangHeaderImporter.Import(project, project.RootSource, header, Array.Empty<string>());
	Console.Write(imported.SourceText);
}

static string? GetOptionValue(string[] args, string option) {
	for (var i = 0; i + 1 < args.Length; i++)
		if (string.Equals(args[i], option, StringComparison.Ordinal))
			return args[i + 1];
	return null;
}

static void PrintBuildSummary(
	CyberProject project,
	int sourceCount,
	string? llvmIrPath,
	LumineAppHostBuildResult? lumine = null) {
	Console.WriteLine($"Built {Path.GetRelativePath(Environment.CurrentDirectory, project.OutputPath)}");
	Console.WriteLine($"  sources: {sourceCount}");
	Console.WriteLine($"  target:  {DescribeTarget(project)}");
	Console.WriteLine($"  string:  {DescribeString(project.StringDefinition)}");
	if (llvmIrPath is not null)
		Console.WriteLine($"  llvm ir: {Path.GetRelativePath(Environment.CurrentDirectory, llvmIrPath)}");
	if (lumine is not null) {
		Console.WriteLine($"  payload: {Path.GetRelativePath(Environment.CurrentDirectory, lumine.PayloadPath)}");
		if (lumine.RuntimeConfigPath is not null)
			Console.WriteLine($"  runtime: {Path.GetRelativePath(Environment.CurrentDirectory, lumine.RuntimeConfigPath)}");
		if (lumine.AppHostPath is not null)
			Console.WriteLine($"  apphost: {Path.GetRelativePath(Environment.CurrentDirectory, lumine.AppHostPath)}");
	}
}

static int RunProcess(string path) {
	var start = new ProcessStartInfo {
		FileName = path,
		UseShellExecute = false
	};
	using var process = Process.Start(start)
		?? throw new IOException($"Failed to start Cyber executable '{path}'.");
	process.WaitForExit();
	return process.ExitCode;
}

static string DescribeTarget(CyberProject project) {
	if (project.Target.Runtime == CyberRuntimeTarget.Lumine)
		return project.UsesLumineAppHost
			? $"lumine / lumine (framework-dependent apphost, runtime {project.Target.LumineRuntimeVersion})"
			: $"lumine / lumine (payload-only, runtime {project.Target.LumineRuntimeVersion})";
	var triple = project.Target.Triple is null ? "host" : project.Target.Triple;
	return $"native / {project.Target.BackendId} ({triple}, {project.Optimization.ToString().ToLowerInvariant()})";
}

static void PrintDiagnostics(IReadOnlyList<CyberCompilationDiagnostic> diagnostics) {
	var sourceCache = new Dictionary<string, string?>(CyberPath.Comparer);
	foreach (var diagnostic in diagnostics) {
		var writer = diagnostic.Severity == CyberDiagnosticSeverity.Error ? Console.Error : Console.Out;
		writer.WriteLine(CyberDiagnosticFormatter.Format(
			diagnostic,
			includeSourceExcerpt: true,
			sourceProvider: path => GetCachedSource(path, sourceCache)));
	}
}

static string? GetCachedSource(string path, Dictionary<string, string?> cache) {
	if (cache.TryGetValue(path, out var cached)) return cached;
	try {
		cached = File.Exists(path) ? File.ReadAllText(path) : null;
	} catch (IOException) {
		cached = null;
	} catch (UnauthorizedAccessException) {
		cached = null;
	}
	cache[path] = cached;
	return cached;
}

static void ParseCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("parse requires a .cyber source path.");
	var tree = CyberFrontend.ParseFile(args[1]);

	if (args.Contains("--tokens", StringComparer.Ordinal)) {
		foreach (var token in tree.Tokens)
			Console.WriteLine($"{token.Kind,-28} {token.Span.Start,6}..{token.Span.End,-6} {Escape(token.Text)}");
		Console.WriteLine();
	}

	Console.WriteLine(AstPrinter.Print(tree.Root));
	if (tree.Diagnostics.Count != 0) {
		Console.Error.WriteLine("Diagnostics:");
		foreach (var diagnostic in tree.Diagnostics)
			Console.Error.WriteLine(CyberDiagnosticFormatter.Format(
				new CyberCompilationDiagnostic(Path.GetFullPath(args[1]), diagnostic.Span, diagnostic.Message),
				includeSourceExcerpt: true));
		Environment.ExitCode = 1;
	}
}

static void RunLumineCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("exec requires a compiled Lumine assembly path (.dll/.lumexe).");
	var result = LumineRuntime.Execute(args[1]);
	if (result.Type != LType.Void) Console.WriteLine($"[Lumine returned {result}]");
}

static string DescribeString(CyberStringDefinition definition) => definition.Mode switch {
	CyberStringMode.None => "null (string alias disabled)",
	CyberStringMode.Custom => $"custom -> {definition.TypeName}",
	_ => $"{definition.Mode.ToString().ToLowerInvariant()} -> {definition.TypeName}"
};

static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n",
	"\\n").Replace("\t", "\\t");


// Small, stable project metadata contract. No build, no codegen, no file writes.
// IDEs can use this to display exactly the target/profile selected by cyberc.
static void IdeProjectCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("ide-project requires a .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	Console.WriteLine(JsonSerializer.Serialize(new {
		schemaVersion = 1,
		project = project.ProjectFile,
		name = project.Name,
		root = project.RootSource,
		output = project.OutputPath,
		outputType = project.OutputType.ToString().ToLowerInvariant(),
		language = project.Language.Profile.ToString().ToLowerInvariant(),
		runtime = project.Target.Runtime.ToString().ToLowerInvariant(),
		backend = project.Target.Backend.ToString().ToLowerInvariant(),
		targetTriple = project.Target.Triple,
		optimization = project.Optimization.ToString().ToLowerInvariant(),
		dependencyCount = project.Packages?.Count ?? project.Dependencies.Count,
		dependencySystem = project.Packages is null ? "legacy" : "cpm",
		packageLockVersion = 1,
		projectReferences = project.ProjectReferences.Count
	}));
}

static void IdeSymbolsCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("ide-symbols requires a .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	var model = CyberIdeSymbolCollector.Collect(project);
	Console.WriteLine(CyberIdeSymbolCollector.ToJson(model));
}

static void IdeAnalyzeCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("ide-analyze requires a .cyberproj path.");
	var project = LoadWithDependencyOptions(args);
	IReadOnlyDictionary<string, string>? overlays = null;
	var overlayPath = GetOptionValue(args, "--overlay");
	if (!string.IsNullOrWhiteSpace(overlayPath)) {
		var json = File.ReadAllText(Path.GetFullPath(overlayPath));
		overlays = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
			?? throw new InvalidDataException("IDE overlay JSON must be an object mapping source paths to source text.");
	}

	var model = CyberIdeAnalyzer.Analyze(project, overlays);
	Console.WriteLine(CyberIdeAnalyzer.ToJson(model));
}

static void IdeBuiltinsCommand(string[] args) {
	CyberStringDefinition stringDefinition = CyberStringDefinition.Default;
	if (args.Length >= 2 && !args[1].StartsWith("--", StringComparison.Ordinal)) {
		var project = LoadWithDependencyOptions(args);
		stringDefinition = project.StringDefinition;
	}
	Console.WriteLine(CyberBuiltinMetadata.ToJson(CyberBuiltinMetadata.Create(stringDefinition)));
}

static void IdeSyntaxCommand(string[] args) {
	if (args.Length < 3) throw new ArgumentException("ide-syntax requires <project.cyberproj> <source.cyber>.");
	var project = LoadWithDependencyOptions(args);
	IReadOnlyDictionary<string, string>? overlays = null;
	var overlayPath = GetOptionValue(args, "--overlay");
	if (!string.IsNullOrWhiteSpace(overlayPath)) {
		var json = File.ReadAllText(Path.GetFullPath(overlayPath));
		overlays = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
			?? throw new InvalidDataException("IDE overlay JSON must be an object mapping source paths to source text.");
	}

	var model = CyberIdeAnalyzer.AnalyzeSyntax(project, args[2], overlays);
	Console.WriteLine(CyberIdeAnalyzer.ToJson(model));
}

static void LibraryViewCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("library-view requires std/<module> or a .cylib path.");
	var target = args[1];
	var signaturesOnly = args.Contains("--signatures", StringComparer.Ordinal);
	CyberCompiledLibrary library;
	if (target.StartsWith("std/", StringComparison.Ordinal))
		library = CyberStandardLibrary.LoadModule(CyberStandardLibrary.Root, target);
	else
		library = CyberCompiledLibrary.Load(target);
	Console.Write(library.RenderInterface(includeImplementationNotes: !signaturesOnly));
}


static void PackLibraryCommand(string[] args) {
	if (args.Length < 4) throw new ArgumentException("pack-library requires <module> <interface.cyber> <output.cylib>.");
	var version = args.Length >= 5 && !args[4].StartsWith("--",
		StringComparison.Ordinal) ? args[4] : CyberToolchainInfo.DefaultPackageVersion;
	var minimumRuntime = GetOptionValue(args, "--min-runtime") ?? LumineRuntimeInfo.InformationalVersion;
	var maximumRuntime = GetOptionValue(args, "--max-runtime");
	var description = GetOptionValue(args, "--description") ?? string.Empty;
	CyberLibraryPacker.PackInterface(args[1], args[2], args[3], version, description, minimumRuntime, maximumRuntime);
	var library = CyberCompiledLibrary.Load(args[3]);
	Console.WriteLine($"Packed CYLIB v{library.Manifest.FormatVersion} {library.Manifest.Module} {library.Manifest.Version} -> {Path.GetFullPath(args[3])}");
	Console.WriteLine($"  sections: {string.Join(", ", library.Sections.OrderBy(x => x, StringComparer.Ordinal))}");
	Console.WriteLine($"  runtime:  {library.Manifest.RuntimeFramework} >= {library.Manifest.MinimumRuntimeVersion}{(library.Manifest.MaximumRuntimeVersionExclusive is null ? string.Empty : $" and < {library.Manifest.MaximumRuntimeVersionExclusive}")}");
}

static void PackSourceLibraryCommand(string[] args) {
	if (args.Length < 4) throw new ArgumentException("pack-source-library requires <module> <source.cyber> <output.cylib>.");
	var version = args.Length >= 5 && !args[4].StartsWith("--",
		StringComparison.Ordinal) ? args[4] : CyberToolchainInfo.DefaultPackageVersion;
	var minimumRuntime = GetOptionValue(args, "--min-runtime") ?? LumineRuntimeInfo.InformationalVersion;
	var maximumRuntime = GetOptionValue(args, "--max-runtime");
	var description = GetOptionValue(args, "--description") ?? string.Empty;
	CyberLibraryPacker.PackSource(args[1], args[2], args[3], version, description, minimumRuntime, maximumRuntime);
	var library = CyberCompiledLibrary.Load(args[3]);
	Console.WriteLine($"Packed source CYLIB v{library.Manifest.FormatVersion} {library.Manifest.Module} {library.Manifest.Version} -> {Path.GetFullPath(args[3])}");
	Console.WriteLine($"  sections: {string.Join(", ", library.Sections.OrderBy(x => x, StringComparer.Ordinal))}");
	Console.WriteLine($"  source:   {(library.HasEmbeddedSource ? "embedded Cyber (CSRC)" : "missing")}");
	Console.WriteLine($"  runtime:  {library.Manifest.RuntimeFramework} >= {library.Manifest.MinimumRuntimeVersion}{(library.Manifest.MaximumRuntimeVersionExclusive is null ? string.Empty : $" and < {library.Manifest.MaximumRuntimeVersionExclusive}")}");
}


static void PackProjectLibraryCommand(string[] args) {
	if (args.Length < 3) throw new ArgumentException("pack-project-library requires <project.cyberproj> <output.cylib>.");
	var project = LoadWithDependencyOptions(args);
	var module = GetOptionValue(args, "--module") ?? project.Name;
	var version = GetOptionValue(args, "--version") ?? CyberToolchainInfo.DefaultPackageVersion;
	var minimumRuntime = GetOptionValue(args, "--min-runtime") ?? LumineRuntimeInfo.InformationalVersion;
	var maximumRuntime = GetOptionValue(args, "--max-runtime");
	var description = GetOptionValue(args, "--description") ?? string.Empty;
	var debugText = GetOptionValue(args, "--debug-info")
		?? (project.Optimization == CyberOptimizationLevel.Debug ? "embedded" : "none");
	var debugMode = debugText.ToLowerInvariant() switch {
		"none" => CyberLibraryDebugMode.None,
		"embedded" => CyberLibraryDebugMode.Embedded,
		"sidecar" => CyberLibraryDebugMode.Sidecar,
		"both" => CyberLibraryDebugMode.Both,
		_ => throw new ArgumentException("--debug-info must be one of: none, embedded, sidecar, both.")
	};
	var result = CyberLibraryPacker.PackProject(project, module, args[2], version, description, minimumRuntime,
		maximumRuntime, debugMode);
	PrintDiagnostics(result.Diagnostics);
	if (!result.Success) {
		Environment.ExitCode = 1;
		return;
	}

	var library = CyberCompiledLibrary.Load(args[2]);
	_ = library.LoadPortableIr();
	Console.WriteLine($"Packed project CYLIB v{library.Manifest.FormatVersion} {library.Manifest.Module} {library.Manifest.Version} -> {Path.GetFullPath(args[2])}");
	Console.WriteLine($"  sources:  {result.SourceGraph.Files.Count(file => !file.Path.StartsWith("cylib://", StringComparison.Ordinal))}");
	Console.WriteLine($"  sections: {string.Join(", ", library.Sections.OrderBy(x => x, StringComparer.Ordinal))}");
	Console.WriteLine($"  IR funcs: {result.Module!.Functions.Length}");
	Console.WriteLine($"  debug:    {debugMode.ToString().ToLowerInvariant()}");
	if (debugMode is CyberLibraryDebugMode.Sidecar or CyberLibraryDebugMode.Both)
		Console.WriteLine($"  symbols:  {Path.ChangeExtension(Path.GetFullPath(args[2]), ".cydbg")}");
}

static void PackNativeLibraryCommand(string[] args) {
	if (args.Length < 3) throw new ArgumentException("pack-native-library requires <project.cyberproj> <output.cylib>.");
	var project = LoadWithDependencyOptions(args);
	var module = GetOptionValue(args, "--module") ?? project.Name;
	var version = GetOptionValue(args, "--version") ?? CyberToolchainInfo.DefaultPackageVersion;
	var description = GetOptionValue(args, "--description") ?? string.Empty;
	var append = args.Contains("--append", StringComparer.Ordinal);
	var result = CyberLibraryPacker.PackNativeProject(project, module, args[2], version, description, append);
	PrintDiagnostics(result.Diagnostics);
	if (!result.Success) {
		Environment.ExitCode = 1;
		return;
	}

	var library = CyberCompiledLibrary.Load(args[2]);
	_ = library.LoadNativePayloads();
	Console.WriteLine($"Packed native CYLIB v{library.Manifest.FormatVersion} {library.Manifest.Module} {library.Manifest.Version} -> {Path.GetFullPath(args[2])}");
	Console.WriteLine($"  binary:   {Path.GetFullPath(project.OutputPath)}");
	Console.WriteLine($"  target:   {project.Target.NativePackageTargetKey}");
	Console.WriteLine($"  format:   {project.Target.NativeLibraryKind.ToString().ToLowerInvariant()}");
	Console.WriteLine($"  exports:  {library.Symbols.Functions.Count}");
	Console.WriteLine($"  payloads: {library.LoadNativePayloads().Count}");
}

static void VerifyLibraryCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("library-verify requires a .cylib path.");
	var library = CyberCompiledLibrary.Load(args[1]);
	if (library.HasPortableIr) _ = library.LoadPortableIr();
	if (library.HasPortableIr && (library.HasEmbeddedDebugInfo || library.HasDebugSidecar)) _ = library.LoadDebugInfo();
	if (library.HasNativePayloads) _ = library.LoadNativePayloads();
	Console.WriteLine($"OK: {library.Manifest.Module} {library.Manifest.Version} (CYLIB v{library.Manifest.FormatVersion})");
}

static void InspectLibraryCommand(string[] args) {
	if (args.Length < 2) throw new ArgumentException("library-inspect requires std/<module> or a .cylib path.");
	var target = args[1];
	var library = target.StartsWith("std/", StringComparison.Ordinal)
		? CyberStandardLibrary.LoadModule(CyberStandardLibrary.Root, target)
		: CyberCompiledLibrary.Load(target);
	Console.WriteLine($"module:       {library.Manifest.Module}");
	Console.WriteLine($"version:      {library.Manifest.Version}");
	Console.WriteLine($"format:       CYLIB v{library.Manifest.FormatVersion}");
	Console.WriteLine($"implementation: {library.Manifest.ImplementationKind}");
	Console.WriteLine($"runtime:      {library.Manifest.RuntimeFramework} >= {library.Manifest.MinimumRuntimeVersion}{(library.Manifest.MaximumRuntimeVersionExclusive is null ? string.Empty : $", < {library.Manifest.MaximumRuntimeVersionExclusive}")}");
	Console.WriteLine($"sections:     {string.Join(", ", library.Sections.OrderBy(x => x, StringComparer.Ordinal))}");
	Console.WriteLine($"dependencies: {library.Dependencies.Count}");
	foreach (var dependency in library.Dependencies)
		Console.WriteLine($"  - {dependency.Module} >= {dependency.MinimumVersion}{(dependency.MaximumVersionExclusive is null ? string.Empty : $", < {dependency.MaximumVersionExclusive}")}{(dependency.Optional ? " (optional)" : string.Empty)}");
	Console.WriteLine($"types:        {library.Symbols.Types.Count}");
	Console.WriteLine($"functions:    {library.Symbols.Functions.Count + library.Symbols.Types.Sum(t => t.Functions.Count)}");
	Console.WriteLine($"portable IR:  {(library.HasPortableIr ? "yes" : "no")}");
	Console.WriteLine($"native:       {(library.HasNativePayloads ? "yes" : "no")}");
	Console.WriteLine($"debug:        {(library.HasEmbeddedDebugInfo ? "embedded" : library.HasDebugSidecar ? "sidecar" : "no")}");
	if (library.HasPortableIr && (library.HasEmbeddedDebugInfo || library.HasDebugSidecar)) {
		var debug = library.LoadDebugInfo();
		Console.WriteLine($"debug funcs:  {debug?.Functions.Count ?? 0}");
	}
	if (library.HasNativePayloads) {
		foreach (var payload in library.LoadNativePayloads())
			Console.WriteLine($"  - {payload.TargetTriple} / {payload.Format} / {payload.Data.Length} bytes{(payload.EntryPoint is null ? string.Empty : $" / entry {payload.EntryPoint}")}");
	}
}

static string GetCompilerVersion() {
	var assembly = typeof(CyberProject).Assembly;
	var informational = assembly
		.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
		.OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
		.FirstOrDefault()?.InformationalVersion;
	return string.IsNullOrWhiteSpace(informational)
		? assembly.GetName().Version?.ToString() ?? "unknown"
		: informational;
}

static void PrintCompilerVersion() {
	Console.WriteLine($"Cyber Compiler {GetCompilerVersion()}");
	Console.WriteLine("capabilities: contextual-identifiers, escaped-identifiers, named-fnptr-parameters, compile-time-when-statements, compile-time-when-members, cabi-alias-resolution, stringless-stdlib-profile, language-profiles-v3, external-backend-v1, freestanding-link-v2");
}

static void PrintHelp() {
	Console.WriteLine($"Cyber Compiler {GetCompilerVersion()}");
	Console.WriteLine();
	Console.WriteLine("Commands:");
	Console.WriteLine("  cyberc version | --version | -v              Print the exact compiler build/version");
	Console.WriteLine("  cyberc package <command>   Cyber Package Manager (run package help)");
	Console.WriteLine("  cyberc restore <project> [--locked|--offline|--update]   Resolve and lock dependencies");
	Console.WriteLine("  Dependency flags: --locked (immutable lock), --offline (no Git network), --update (explicit refresh)");
	Console.WriteLine("  cyberc check <project|name>           Frontend + semantic/effect analysis + Low IR verification only");
	Console.WriteLine("  cyberc build <project|name> [-c Debug|Release] [--target-triple <triple> --llvm-tool <clang> --cxx-tool <clang++> --archiver-tool <ar> --sysroot <dir> --library-kind static|shared|object --output <file> --intermediate <dir>]");
	Console.WriteLine("  cyberc run <project|name>             Build and run main (LumineVM or host-native; not firmware)");
	Console.WriteLine("  cyberc run <project|name> --apphost   Run the built framework-dependent Lumine apphost");
	Console.WriteLine("  cyberc emit-llvm <project|name> [-o]  Emit LLVM IR without invoking clang");
	Console.WriteLine("  profiles: freestanding (bare metal), standard (native OS), script (LumineVM)");
	Console.WriteLine("  backend:  llvm / lumine / configured external backendPlugin (protocol v1)");
	Console.WriteLine("  linker:   link.driver=clang|direct, link.script, link.formats=elf/bin/hex");
	Console.WriteLine("  cyberc workspace-list [path]              List logical project names in the nearest workspace");
	Console.WriteLine("  cyberc parse <file.cyber> [--tokens]       Print lexer/parser output");
	Console.WriteLine("  cyberc exec <app.dll>                      Execute a compiled Lumine payload directly");
	Console.WriteLine("  cyberc ide-symbols <project.cyberproj>     Emit IDE symbol metadata as JSON");
	Console.WriteLine("  cyberc ide-project <project.cyberproj>     Emit project profile/target metadata as JSON");
	Console.WriteLine("  cyberc ide-capabilities                 Describe the IDE JSON protocol and supported commands");
	Console.WriteLine("  cyberc ide-analyze <project.cyberproj>    Emit IDE symbols + semantic diagnostics as JSON (supports --overlay file.json)");
	Console.WriteLine("  cyberc ide-syntax <project.cyberproj> <file.cyber>  Parse only one Cyber source file for fast incremental IDE syntax diagnostics");
	Console.WriteLine("  cyberc ide-builtins [project.cyberproj]  Emit compiler intrinsic type/attribute metadata-as-source JSON for IDE navigation");
	Console.WriteLine("  cyberc library-view <std/x|file.cylib>     Show decompiled/signature view of a compiled library");
	Console.WriteLine("  cyberc cinterop-view <proj> <header>       Print the virtual Cyber projection of a C/C++ header");
	Console.WriteLine("  cyberc layout <proj> [type] [--json]      Show exact object/C-ABI field offsets, alignment and padding");
	Console.WriteLine("  cyberc ide-layout <proj>                  Emit memory layouts as IDE JSON (supports --overlay file.json)");
	Console.WriteLine("  cyberc pack-library <module> <src> <out>   Pack a declaration-only CYLIB v1 interface");
	Console.WriteLine("  cyberc pack-source-library <module> <src> <out>  Compile verified CYLIB v1 IRBC + generic CSRC");
	Console.WriteLine("  cyberc pack-project-library <proj> <out>   Compile a library project into CYLIB v1 + IRBC");
	Console.WriteLine("  cyberc pack-native-library <proj> <out>    Build .o/.a/.lib/.so/.dll and pack it as a target CYLIB payload");
	Console.WriteLine("      [--append]                             Merge/replace this target payload in an existing native CYLIB");
	Console.WriteLine("      [--debug-info none|embedded|sidecar|both]  Emit PDB-like Cyber debug metadata (Debug projects default embedded)");
	Console.WriteLine("  cyberc library-verify <file.cylib>         Strictly verify header/sections/runtime/IR/native payloads");
	Console.WriteLine("  cyberc library-inspect <std/x|file.cylib> Inspect CYLIB metadata, dependencies and payload sections");
}

file static class IdeProtocol {
	internal static readonly string[] Commands = ["ide-analyze", "ide-symbols", "ide-syntax", "ide-builtins",
		"ide-layout", "ide-project"];
}
