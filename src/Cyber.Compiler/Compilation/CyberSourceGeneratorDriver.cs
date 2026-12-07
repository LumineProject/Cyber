using Cyber.Compiler.Backends.Lumine;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;
using Lumine;
using Cyber.Compiler.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;

namespace Cyber.Compiler.Compilation;

/// <summary>
/// Executes Cyber source generators as isolated Lumine programs. Generators consume the
/// Cyber source graph and, for the lowIr phase, backend-neutral Cyber Low IR. LLVM IR is
/// intentionally never exposed as the semantic generator model.
/// </summary>
internal static class CyberSourceGeneratorDriver {
	private sealed record CachedGeneratorAssembly(string Fingerprint, LumineAssembly Assembly);
	private static readonly ConcurrentDictionary<string,
		CachedGeneratorAssembly> GeneratorAssemblyCache = new(CyberPath.Comparer);
	private sealed record GeneratorSnapshot(
		IReadOnlyList<CyberSourceFile> Sources,
		CyberLowModule? LowIr,
		CyberProject TargetProject,
		CyberGeneratorPhase Phase);

	private sealed class GeneratorOutput {
		public Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);
		public List<CyberCompilationDiagnostic> Diagnostics { get; } = [];
	}

	public static CyberLowBuildResult Build(
		CyberProject project,
		IReadOnlyDictionary<string, string>? initialOverrides) {
		var overrides = initialOverrides is null
			? new Dictionary<string, string>(CyberPath.Comparer)
			: initialOverrides.ToDictionary(pair => Path.GetFullPath(pair.Key), pair => pair.Value, CyberPath.Comparer);
		var generatorDiagnostics = new List<CyberCompilationDiagnostic>();

		foreach (var reference in project.Generators.Where(g => g.Phase == CyberGeneratorPhase.Syntax)) {
			var graph = LoadGraph(project, overrides);
			generatorDiagnostics.AddRange(graph.Diagnostics.Where(d => d.Severity == CyberDiagnosticSeverity.Warning));
			var snapshot = new GeneratorSnapshot(UserSources(project, graph), null, project, reference.Phase);
			var output = Execute(reference, snapshot);
			generatorDiagnostics.AddRange(output.Diagnostics);
			ApplyGeneratedSources(project, reference, output, overrides, generatorDiagnostics);
		}

		var current = CyberLowCompilation.BuildWithoutGenerators(project, overrides);
		if (!current.Success || current.Module is null)
			return MergeDiagnostics(current, generatorDiagnostics);

		var lowIrGenerators = project.Generators.Where(g => g.Phase == CyberGeneratorPhase.LowIr).ToArray();
		foreach (var reference in lowIrGenerators) {
			// Low-IR generators are deliberately ordered. Each generator observes the full
			// semantic result of every generator before it instead of sharing a stale baseline.
			var snapshot = new GeneratorSnapshot(UserSources(project, current.SourceGraph), current.Module, project,
				reference.Phase);
			var output = Execute(reference, snapshot);
			generatorDiagnostics.AddRange(output.Diagnostics);
			ApplyGeneratedSources(project, reference, output, overrides, generatorDiagnostics);
			if (generatorDiagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error))
				return new CyberLowBuildResult(project, current.SourceGraph, null,
					current.Diagnostics.Concat(generatorDiagnostics).ToArray());

			current = CyberLowCompilation.BuildWithoutGenerators(project, overrides);
			if (!current.Success || current.Module is null)
				return MergeDiagnostics(current, generatorDiagnostics);
		}

		return MergeDiagnostics(current, generatorDiagnostics);
	}

	private static CyberSourceGraph LoadGraph(CyberProject project, IReadOnlyDictionary<string, string> overrides) =>
		CyberSourceGraph.Load(
			project.RootSource,
			project.ProjectDirectory,
			CyberStandardLibrary.RootForProject(project),
			CyberStandardLibrary.GetImplicitSources(project),
			overrides,
			project);

	private static CyberSourceFile[] UserSources(CyberProject project, CyberSourceGraph graph) {
		var roots = new[] { project }.Concat(CyberProjectGraph.ReferenceClosure(project))
			.Select(item => Path.GetFullPath(item.ProjectDirectory))
			.ToArray();
		return graph.Files
			.Where(file => !file.Path.StartsWith("cylib://", StringComparison.Ordinal)
				&& roots.Any(root => CyberPath.IsInside(root, file.Path)))
			.OrderBy(file => file.Path, CyberPath.Comparer)
			.ToArray();
	}

	private static GeneratorOutput Execute(CyberGeneratorReference reference, GeneratorSnapshot snapshot) {
		var output = new GeneratorOutput();
		CyberProject generatorProject;
		try {
			generatorProject = CyberProjectLoader.Load(reference.ProjectPath);
		} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
			output.Diagnostics.Add(Error(snapshot.TargetProject.RootSource,
				$"Cannot load Cyber generator '{reference.ProjectPath}': {ex.Message}"));
			return output;
		}

		if (generatorProject.Target.Runtime != CyberRuntimeTarget.Lumine ||
			generatorProject.Target.Backend != CyberBackendKind.Lumine) {
			output.Diagnostics.Add(Error(snapshot.TargetProject.RootSource,
				$"Cyber generator '{generatorProject.Name}' must target Lumine (runtime='lumine', backend='lumine')."));
			return output;
		}
		if (generatorProject.OutputType != CyberOutputType.Executable) {
			output.Diagnostics.Add(Error(snapshot.TargetProject.RootSource,
				$"Cyber generator '{generatorProject.Name}' must be an executable project with main()."));
			return output;
		}
		if (generatorProject.Generators.Count != 0) {
			output.Diagnostics.Add(Error(snapshot.TargetProject.RootSource,
				$"Cyber generator '{generatorProject.Name}' cannot itself reference source generators."));
			return output;
		}

		LumineAssembly assembly;
		var generatorFingerprint = ComputeGeneratorFingerprint(generatorProject);
		var generatorPath = CyberPath.Normalize(generatorProject.ProjectFile);
		if (GeneratorAssemblyCache.TryGetValue(generatorPath, out var cached) && string.Equals(cached.Fingerprint,
			generatorFingerprint, StringComparison.Ordinal)) {
			assembly = cached.Assembly;
		} else {
			var low = CyberLowCompilation.BuildWithoutGenerators(generatorProject, null);
			if (!low.Success || low.Module is null) {
				foreach (var diagnostic in low.Diagnostics)
					output.Diagnostics.Add(new CyberCompilationDiagnostic(
						diagnostic.FilePath,
						diagnostic.Span,
						$"Generator '{generatorProject.Name}': {diagnostic.Message}",
						diagnostic.Severity));
				return output;
			}
			assembly = LumineBackend.Emit(generatorProject, low.Module);
			LumineVerifier.Verify(assembly);
			GeneratorAssemblyCache[generatorPath] = new CachedGeneratorAssembly(generatorFingerprint, assembly);
		}

		try {
			var host = LumineHost.CreateDefault();
			RegisterGeneratorHost(host, snapshot, output, generatorProject.Name);
			var security = new LumineSecurityPolicy(
				LumineCapability.HostCalls |
				LumineCapability.Console |
				LumineCapability.Reflection);
			foreach (var name in GeneratorHostNames) security.AllowHost(name);
			var limits = new LumineExecutionLimits(
				MaxInstructions: 50_000_000,
				MaxHostCalls: 1_000_000,
				MaxAllocations: 2_000_000,
				MaxWallTime: TimeSpan.FromSeconds(30));
			var memory = new LumineMemory(initialSize: 1024 * 1024, maxBytes: 128UL * 1024UL * 1024UL);
			using var vm = new LumineVm(assembly, host, memory: memory, securityPolicy: security,
				executionLimits: limits);
			vm.Run();
		} catch (Exception ex) when (ex is LumineTrap or LumineLoadException or LumineExecutionAbortException or InvalidOperationException or ArgumentException) {
			output.Diagnostics.Add(Error(snapshot.TargetProject.RootSource,
				$"Cyber generator '{generatorProject.Name}' failed: {ex.Message}"));
		}

		return output;
	}

	private static string ComputeGeneratorFingerprint(CyberProject project) {
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		void AddFile(string file) {
			var full = CyberPath.Normalize(file);
			var pathBytes = Encoding.UTF8.GetBytes(full);
			hash.AppendData(pathBytes);
			hash.AppendData([0]);
			if (!File.Exists(full)) {
				hash.AppendData(Encoding.UTF8.GetBytes("missing"));
				return;
			}
			using var stream = File.OpenRead(full);
			var buffer = new byte[64 * 1024];
			int read;
			while ((read = stream.Read(buffer, 0, buffer.Length)) != 0) hash.AppendData(buffer, 0, read);
			hash.AppendData([0]);
		}

		hash.AppendData(Encoding.UTF8.GetBytes(typeof(CyberSourceGeneratorDriver).Assembly.GetName().Version?.ToString() ?? "0"));
		var projects = new[] { project }.Concat(CyberProjectGraph.ReferenceClosure(project));
		foreach (var item in projects.OrderBy(p => p.ProjectFile, CyberPath.Comparer)) {
			AddFile(item.ProjectFile);
			foreach (var file in Directory.EnumerateFiles(item.ProjectDirectory, "*.cyber", SearchOption.AllDirectories)
				.Where(file => !file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "obj" or "bin"))
				.OrderBy(file => file, CyberPath.Comparer))
				AddFile(file);
			var lockFile = Path.Combine(item.ProjectDirectory, "cyber.lock");
			if (File.Exists(lockFile)) AddFile(lockFile);
		}
		var stdlibRoot = CyberStandardLibrary.RootForProject(project);
		if (!string.IsNullOrWhiteSpace(stdlibRoot) && Directory.Exists(stdlibRoot))
			foreach (var file in Directory.EnumerateFiles(stdlibRoot, "*.cylib",
				SearchOption.AllDirectories).OrderBy(file => file, CyberPath.Comparer))
				AddFile(file);
		return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
	}

	private static readonly string[] GeneratorHostNames =
	[
		"cyber.generator.source_count",
		"cyber.generator.source_path",
		"cyber.generator.source_text",
		"cyber.generator.ir_function_count",
		"cyber.generator.ir_function_name",
		"cyber.generator.ir_function_text",
		"cyber.generator.project_name",
		"cyber.generator.project_file",
		"cyber.generator.project_directory",
		"cyber.generator.workspace_name",
		"cyber.generator.workspace_file",
		"cyber.generator.output_type",
		"cyber.generator.output_path",
		"cyber.generator.entry_point",
		"cyber.generator.optimization",
		"cyber.generator.phase",
		"cyber.generator.target_runtime",
		"cyber.generator.target_backend",
		"cyber.generator.target_triple",
		"cyber.generator.target_cpu",
		"cyber.generator.target_features",
		"cyber.generator.target_freestanding",
		"cyber.generator.feature_enabled",
		"cyber.generator.feature_count",
		"cyber.generator.feature_name",
		"cyber.generator.feature_value",
		"cyber.generator.project_reference_count",
		"cyber.generator.project_reference_name",
		"cyber.generator.project_reference_file",
		"cyber.generator.additional_file_count",
		"cyber.generator.additional_file_path",
		"cyber.generator.additional_file_text",
		"cyber.generator.add_source",
		"cyber.generator.report_info",
		"cyber.generator.report_warning",
		"cyber.generator.report_error",
		"cyber.generator.report_info_at",
		"cyber.generator.report_warning_at",
		"cyber.generator.report_error_at"
	];

	private static void RegisterGeneratorHost(
		LumineHost host,
		GeneratorSnapshot snapshot,
		GeneratorOutput output,
		string generatorName) {
		var workspace = CyberWorkspaceResolver.FindWorkspace(snapshot.TargetProject.ProjectDirectory);
		var features = snapshot.TargetProject.Features.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
		var lowIrFunctions = snapshot.LowIr?.Functions ?? Array.Empty<CyberLowFunction>();
		var additionalFileTexts = new string?[snapshot.TargetProject.AdditionalFiles.Count];

		host.Register("cyber.generator.source_count", args => {
			RequireArgs(args, 0);
			return LValue.I32(snapshot.Sources.Count);
		});
		host.RegisterContextual("cyber.generator.source_path", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], snapshot.Sources.Count, "source");
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.Sources[index].Path));
		});
		host.RegisterContextual("cyber.generator.source_text", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], snapshot.Sources.Count, "source");
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.Sources[index].Text));
		});
		host.Register("cyber.generator.ir_function_count", args => {
			RequireArgs(args, 0);
			return LValue.I32(snapshot.LowIr?.Functions.Length ?? 0);
		});
		host.RegisterContextual("cyber.generator.ir_function_name", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], lowIrFunctions.Length, "Low IR function");
			return LValue.Ptr(vm.MaterializeHostString(module, lowIrFunctions[index].Name));
		});
		host.RegisterContextual("cyber.generator.ir_function_text", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], lowIrFunctions.Length, "Low IR function");
			return LValue.Ptr(vm.MaterializeHostString(module, RenderLowIrFunction(lowIrFunctions[index])));
		});
		host.RegisterContextual("cyber.generator.project_name", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Name));
		});
		host.RegisterContextual("cyber.generator.project_file", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.ProjectFile));
		});
		host.RegisterContextual("cyber.generator.project_directory", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.ProjectDirectory));
		});
		host.RegisterContextual("cyber.generator.workspace_name", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, workspace?.Name ?? string.Empty));
		});
		host.RegisterContextual("cyber.generator.workspace_file", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, workspace?.FilePath ?? string.Empty));
		});
		host.RegisterContextual("cyber.generator.output_type", (vm, module, args) => {
			RequireArgs(args, 0);
			var text = snapshot.TargetProject.OutputType == CyberOutputType.Library ? "library" : "executable";
			return LValue.Ptr(vm.MaterializeHostString(module, text));
		});
		host.RegisterContextual("cyber.generator.output_path", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.OutputPath));
		});
		host.RegisterContextual("cyber.generator.entry_point", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.EntryPoint));
		});
		host.RegisterContextual("cyber.generator.optimization", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Optimization.ToString().ToLowerInvariant()));
		});
		host.RegisterContextual("cyber.generator.phase", (vm, module, args) => {
			RequireArgs(args, 0);
			var text = snapshot.Phase == CyberGeneratorPhase.LowIr ? "lowIr" : "syntax";
			return LValue.Ptr(vm.MaterializeHostString(module, text));
		});
		host.RegisterContextual("cyber.generator.target_runtime", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Target.Runtime.ToString().ToLowerInvariant()));
		});
		host.RegisterContextual("cyber.generator.target_backend", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Target.BackendId));
		});
		host.RegisterContextual("cyber.generator.target_triple", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Target.Triple ?? string.Empty));
		});
		host.RegisterContextual("cyber.generator.target_cpu", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Target.Cpu ?? string.Empty));
		});
		host.RegisterContextual("cyber.generator.target_features", (vm, module, args) => {
			RequireArgs(args, 0);
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.Target.Features ?? string.Empty));
		});
		host.Register("cyber.generator.target_freestanding", args => {
			RequireArgs(args, 0);
			return LValue.Bool(snapshot.TargetProject.Target.Freestanding);
		});
		host.RegisterContextual("cyber.generator.feature_enabled", (vm, module, args) => {
			RequireArgs(args, 1);
			var name = Decode(vm, module, args[0]);
			return LValue.Bool(snapshot.TargetProject.FeatureEnabled(name));
		});
		host.Register("cyber.generator.feature_count", args => {
			RequireArgs(args, 0);
			return LValue.I32(snapshot.TargetProject.Features.Count);
		});
		host.RegisterContextual("cyber.generator.feature_name", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], features.Length, "feature");
			return LValue.Ptr(vm.MaterializeHostString(module, features[index].Key));
		});
		host.Register("cyber.generator.feature_value", args => {
			RequireArgs(args, 1);
			var index = Index(args[0], features.Length, "feature");
			return LValue.Bool(features[index].Value);
		});
		host.Register("cyber.generator.project_reference_count", args => {
			RequireArgs(args, 0);
			return LValue.I32(snapshot.TargetProject.ProjectReferences.Count);
		});
		host.RegisterContextual("cyber.generator.project_reference_name", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], snapshot.TargetProject.ProjectReferences.Count, "project reference");
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.ProjectReferences[index].Name));
		});
		host.RegisterContextual("cyber.generator.project_reference_file", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], snapshot.TargetProject.ProjectReferences.Count, "project reference");
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.ProjectReferences[index].ProjectPath));
		});
		host.Register("cyber.generator.additional_file_count", args => {
			RequireArgs(args, 0);
			return LValue.I32(snapshot.TargetProject.AdditionalFiles.Count);
		});
		host.RegisterContextual("cyber.generator.additional_file_path", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], snapshot.TargetProject.AdditionalFiles.Count, "additional file");
			return LValue.Ptr(vm.MaterializeHostString(module, snapshot.TargetProject.AdditionalFiles[index]));
		});
		host.RegisterContextual("cyber.generator.additional_file_text", (vm, module, args) => {
			RequireArgs(args, 1);
			var index = Index(args[0], snapshot.TargetProject.AdditionalFiles.Count, "additional file");
			var text = additionalFileTexts[index] ??= File.ReadAllText(snapshot.TargetProject.AdditionalFiles[index]);
			return LValue.Ptr(vm.MaterializeHostString(module, text));
		});
		host.RegisterContextual("cyber.generator.add_source", (vm, module, args) => {
			RequireArgs(args, 2);
			var hint = Decode(vm, module, args[0]);
			var source = Decode(vm, module, args[1]);
			hint = NormalizeGeneratedHint(hint);
			if (!output.Sources.TryAdd(hint, source))
				throw new LumineTrap($"Generator '{generatorName}' emitted duplicate source hint '{hint}'.");
			return LValue.Void;
		});
		host.RegisterContextual("cyber.generator.report_info", (vm, module, args) => {
			RequireArgs(args, 1);
			output.Diagnostics.Add(new CyberCompilationDiagnostic(
				snapshot.TargetProject.RootSource, default,
				$"generator {generatorName}: {Decode(vm, module, args[0])}",
				CyberDiagnosticSeverity.Info));
			return LValue.Void;
		});
		host.RegisterContextual("cyber.generator.report_warning", (vm, module, args) => {
			RequireArgs(args, 1);
			output.Diagnostics.Add(new CyberCompilationDiagnostic(
				snapshot.TargetProject.RootSource, default,
				$"generator {generatorName}: {Decode(vm, module, args[0])}",
				CyberDiagnosticSeverity.Warning));
			return LValue.Void;
		});
		host.RegisterContextual("cyber.generator.report_error", (vm, module, args) => {
			RequireArgs(args, 1);
			output.Diagnostics.Add(Error(snapshot.TargetProject.RootSource,
				$"generator {generatorName}: {Decode(vm, module, args[0])}"));
			return LValue.Void;
		});
		host.RegisterContextual("cyber.generator.report_info_at", (vm, module, args) => {
			RequireArgs(args, 4);
			var sourceIndex = Index(args[0], snapshot.Sources.Count, "source");
			var span = GeneratorSpan(args[1], args[2], snapshot.Sources[sourceIndex].Text.Length);
			output.Diagnostics.Add(new CyberCompilationDiagnostic(
				snapshot.Sources[sourceIndex].Path, span,
				$"generator {generatorName}: {Decode(vm, module, args[3])}",
				CyberDiagnosticSeverity.Info));
			return LValue.Void;
		});
		host.RegisterContextual("cyber.generator.report_warning_at", (vm, module, args) => {
			RequireArgs(args, 4);
			var sourceIndex = Index(args[0], snapshot.Sources.Count, "source");
			var span = GeneratorSpan(args[1], args[2], snapshot.Sources[sourceIndex].Text.Length);
			output.Diagnostics.Add(new CyberCompilationDiagnostic(
				snapshot.Sources[sourceIndex].Path, span,
				$"generator {generatorName}: {Decode(vm, module, args[3])}",
				CyberDiagnosticSeverity.Warning));
			return LValue.Void;
		});
		host.RegisterContextual("cyber.generator.report_error_at", (vm, module, args) => {
			RequireArgs(args, 4);
			var sourceIndex = Index(args[0], snapshot.Sources.Count, "source");
			var span = GeneratorSpan(args[1], args[2], snapshot.Sources[sourceIndex].Text.Length);
			output.Diagnostics.Add(new CyberCompilationDiagnostic(
				snapshot.Sources[sourceIndex].Path, span,
				$"generator {generatorName}: {Decode(vm, module, args[3])}",
				CyberDiagnosticSeverity.Error));
			return LValue.Void;
		});
	}

	private static string Decode(LumineVm vm, LumineAssembly module, LValue value) =>
		LumineHost.DecodeStandardString(vm.Memory, module.Abi.StringAbi, value.AsU64());

	private static int Index(LValue value, int count, string kind) {
		var index = checked((int)value.AsI64());
		if ((uint)index >= (uint)count) throw new LumineTrap($"Generator {kind} index {index} is outside [0, {count}).");
		return index;
	}

	private static TextSpan GeneratorSpan(LValue startValue, LValue lengthValue, int sourceLength) {
		var start = checked((int)startValue.AsI64());
		var length = checked((int)lengthValue.AsI64());
		if (start < 0 || length < 0 || start > sourceLength || length > sourceLength - start)
			throw new LumineTrap($"Generator diagnostic span [{start}, {start + length}) is outside source length {sourceLength}.");
		return new TextSpan(start, length);
	}

	private static string RenderLowIrFunction(CyberLowFunction function) {
		var lines = new List<string> {
			$"fn {function.Name}({string.Join(", ", function.ParameterTypes)}) -> {function.ReturnType}"
		};
		for (var i = 0; i < function.Code.Length; i++)
			lines.Add($"{i:D4}: {function.Code[i]}");
		return string.Join(Environment.NewLine, lines);
	}

	private static void ApplyGeneratedSources(
		CyberProject project,
		CyberGeneratorReference reference,
		GeneratorOutput output,
		Dictionary<string, string> overrides,
		IList<CyberCompilationDiagnostic> diagnostics) {
		var generatorBaseName = Sanitize(Path.GetFileNameWithoutExtension(reference.ProjectPath));
		var canonicalGeneratorPath = CyberPath.Normalize(reference.ProjectPath);
		var identityBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalGeneratorPath));
		var generatorIdentity = $"{generatorBaseName}-{Convert.ToHexString(identityBytes.AsSpan(0, 6)).ToLowerInvariant()}";
		var directory = Path.Combine(project.IntermediateDirectory, "generated", generatorIdentity);
		Directory.CreateDirectory(directory);

		var manifestPath = Path.Combine(directory, ".generated-manifest");
		var previous = File.Exists(manifestPath)
			? File.ReadAllLines(manifestPath).Where(line => !string.IsNullOrWhiteSpace(line)).ToHashSet(StringComparer.Ordinal)
			: new HashSet<string>(StringComparer.Ordinal);
		var current = new HashSet<string>(StringComparer.Ordinal);

		var rootPath = Path.GetFullPath(project.RootSource);
		var rootText = overrides.TryGetValue(rootPath,
			out var overlaidRoot) ? overlaidRoot : File.ReadAllText(rootPath);
		var imports = new List<string>();
		foreach (var (hint, source) in output.Sources.OrderBy(pair => pair.Key, StringComparer.Ordinal)) {
			var normalizedHint = NormalizeGeneratedHint(hint);
			var generatedPath = Path.GetFullPath(Path.Combine(directory, normalizedHint.Replace('/',
				Path.DirectorySeparatorChar)));
			if (!CyberPath.IsInside(directory, generatedPath))
				throw new InvalidDataException($"Generator '{generatorBaseName}' emitted a source path outside its generated directory: '{hint}'.");
			Directory.CreateDirectory(Path.GetDirectoryName(generatedPath)!);
			WriteTextIfChanged(generatedPath, source);
			overrides[generatedPath] = source;
			current.Add(normalizedHint);
			var relative = Path.GetRelativePath(Path.GetDirectoryName(rootPath)!, generatedPath).Replace('\\', '/');
			imports.Add($"import \"{relative}\";");
		}

		foreach (var stale in previous.Except(current, StringComparer.Ordinal)) {
			var stalePath = Path.GetFullPath(Path.Combine(directory, stale.Replace('/', Path.DirectorySeparatorChar)));
			if (CyberPath.IsInside(directory, stalePath) && File.Exists(stalePath)) File.Delete(stalePath);
			overrides.Remove(stalePath);
		}
		WriteTextIfChanged(manifestPath, string.Join(Environment.NewLine,
			current.Order(StringComparer.Ordinal)) + (current.Count == 0 ? string.Empty : Environment.NewLine));

		if (imports.Count != 0) {
			rootText = string.Join(Environment.NewLine, imports) + Environment.NewLine + rootText;
			overrides[rootPath] = rootText;
		}
	}

	private static void WriteTextIfChanged(string path, string content) {
		if (File.Exists(path)) {
			try {
				var info = new FileInfo(path);
				var byteCount = Encoding.UTF8.GetByteCount(content);
				if (info.Length == byteCount && string.Equals(File.ReadAllText(path), content,
					StringComparison.Ordinal)) return;
			} catch (IOException) { }
		}
		var temporary = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
		File.WriteAllText(temporary, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		File.Move(temporary, path, overwrite: true);
	}

	private static CyberLowBuildResult MergeDiagnostics(CyberLowBuildResult build,
		List<CyberCompilationDiagnostic> generatorDiagnostics) {
		if (generatorDiagnostics.Count == 0) return build;
		var diagnostics = build.Diagnostics.Concat(generatorDiagnostics).ToArray();
		var module = diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error) ? null : build.Module;
		return new CyberLowBuildResult(build.Project, build.SourceGraph, module, diagnostics);
	}

	private static CyberCompilationDiagnostic Error(string path, string message) =>
		new(path, default, message, CyberDiagnosticSeverity.Error);

	private static void RequireArgs(ReadOnlySpan<LValue> args, int count) {
		if (args.Length != count) throw new LumineTrap($"Generator host call expected {count} argument(s), got {args.Length}.");
	}

	private static string NormalizeGeneratedHint(string hint) {
		if (string.IsNullOrWhiteSpace(hint)) throw new LumineTrap("Generator AddSource hint name cannot be empty.");
		var normalized = hint.Trim().Replace('\\', '/');
		if (Path.IsPathRooted(normalized) || normalized.Contains(':'))
			throw new LumineTrap("Generator AddSource hint must be a relative generated path.");
		var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
			throw new LumineTrap("Generator AddSource hint cannot contain '.' or '..' path segments.");
		normalized = string.Join('/', segments);
		if (!normalized.EndsWith(".cyber", StringComparison.OrdinalIgnoreCase)) normalized += ".cyber";
		return normalized;
	}

	private static string Sanitize(string value) {
		var chars = value.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_').ToArray();
		return chars.Length == 0 ? "generator" : new string(chars);
	}
}
