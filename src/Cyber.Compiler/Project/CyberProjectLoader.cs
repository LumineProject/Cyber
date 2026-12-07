using Cyber.Compiler.Packages;
using System.Text.Json;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Project;

public static class CyberProjectLoader {
	public static CyberProject Load(string projectPath) {
		if (string.IsNullOrWhiteSpace(projectPath))
			throw new ArgumentException("Project path cannot be empty.", nameof(projectPath));
		var fullPath = CyberWorkspaceResolver.ResolveProjectPath(projectPath);

		using var stream = File.OpenRead(fullPath);
		using var document = JsonDocument.Parse(stream, new JsonDocumentOptions {
			AllowTrailingCommas = true,
			CommentHandling = JsonCommentHandling.Skip
		});

		if (document.RootElement.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("The .cyberproj root must be a JSON object.");

		var root = document.RootElement;
		ValidateKnownProperties(root, RootProperties, ".cyberproj");
		ValidateSchemaVersion(root, ".cyberproj");
		var directory = Path.GetDirectoryName(fullPath)!;
		var name = ReadString(root, "name") ?? Path.GetFileNameWithoutExtension(fullPath);
		ValidateProjectName(name);

		var outputType = ParseOutputType(ReadString(root, "outputType"));
		var rootRelative = ReadString(root, "root") ?? "main.cyber";
		var rootSource = ResolveInsideProject(directory, rootRelative, "root source");
		if (!string.Equals(Path.GetExtension(rootSource), ".cyber", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("The root Cyber source must use the .cyber extension.");

		var entryPoint = ReadString(root, "entryPoint") ?? "main";
		if (string.IsNullOrWhiteSpace(entryPoint))
			throw new InvalidDataException("entryPoint cannot be empty.");

		var target = root.TryGetProperty("target", out var targetElement)
			? ParseTarget(targetElement, directory)
			: new CyberTargetOptions();
		ValidateTarget(target);

		var optimization = ParseOptimization(ReadString(root, "optimization"));

		var language = root.TryGetProperty("language", out var languageElement)
			? ParseLanguageBindings(languageElement, target)
			: (target.Freestanding ? CyberLanguageBindings.Freestanding : target.Runtime == CyberRuntimeTarget.Lumine ? CyberLanguageBindings.Script : CyberLanguageBindings.Standard);
		// Compatibility migration for pre-v2 projects: a freestanding *surface syntax*
		// historically ran on the Lumine VM to avoid pulling in stdlib. It is still
		// a Script profile now (with pointer/C-string bindings), never a fourth runtime.
		if (target.Runtime == CyberRuntimeTarget.Lumine && language.Profile == CyberLanguageProfile.Freestanding)
			language = language with { Profile = CyberLanguageProfile.Script };
		if (target.IsNative && language.Profile == CyberLanguageProfile.Freestanding && !target.Freestanding) {
			if (targetElement.ValueKind == JsonValueKind.Object && targetElement.TryGetProperty("freestanding", out _))
				throw new InvalidDataException("target.freestanding=false contradicts language.profile='freestanding'.");
			target = target with { Freestanding = true };
		}
		ValidateLanguageTarget(language, target);
		var defaultOutput = GetDefaultOutput(name, outputType, target);
		var outputRelative = ReadString(root, "output") ?? defaultOutput;
		var outputPath = ResolveInsideProject(directory, outputRelative, "output path");
		ValidateOutputExtension(outputType, outputPath, target);

		var stringDefinition = root.TryGetProperty("string", out var stringElement)
			? ParseStringDefinition(stringElement)
			: (language.UsesZeroTerminatedStrings
				? new CyberStringDefinition(CyberStringMode.Custom, language.StringType ?? "char8*")
				: CyberStringDefinition.Default);

		var diagnostics = root.TryGetProperty("diagnostics", out var diagnosticsElement)
			? ParseDiagnostics(diagnosticsElement)
			: new CyberDiagnosticOptions();

		var features = root.TryGetProperty("features", out var featuresElement)
			? ParseFeatures(featuresElement)
			: new Dictionary<string, bool>(StringComparer.Ordinal);

		List<CyberPackageReference> dependencies = root.TryGetProperty("dependencies", out var dependenciesElement)
			? ParseDependencies(dependenciesElement, directory)
			: [];

		Dictionary<string, CpmRequirement>? packages = null;
		if (root.TryGetProperty("packages", out var packageElement)) {
			if (dependencies.Count != 0) throw new InvalidDataException("Do not mix legacy dependencies and CPM packages.");
			using var packageJson = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(packageElement.GetRawText()));
			packages = new(StringComparer.Ordinal);
			foreach (var (id, req) in CpmFormat.Read<Dictionary<string, CpmRequirement>>(packageJson)) {
				CpmFormat.ValidateRequirement(req);
				if (!packages.TryAdd(CpmFormat.Id(id),
					req with { Source = CpmFormat.Id(req.Source) })) throw new InvalidDataException("Duplicate package ID.");
			}
		}

		List<CyberProjectReference> projectReferences = root.TryGetProperty("projectReferences",
			out var projectReferencesElement)
			? ParseProjectReferences(projectReferencesElement, directory, fullPath)
			: [];

		var additionalPatterns = root.TryGetProperty("additionalFiles", out var additionalFilesElement)
			? ReadStringArray(root, "additionalFiles")
			: Array.Empty<string>();
		var additionalFiles = CyberWorkspaceResolver.ExpandAdditionalFiles(directory, additionalPatterns);

		List<CyberGeneratorReference> generators = root.TryGetProperty("generators", out var generatorsElement)
			? ParseGenerators(generatorsElement, directory)
			: [];

		var sandbox = root.TryGetProperty("sandbox", out var sandboxElement)
			? ParseSandbox(sandboxElement)
			: CyberSandboxOptions.Trusted;

		var cInterop = root.TryGetProperty("cInterop", out var cInteropElement)
			? ParseCInterop(cInteropElement, directory)
			: CyberCInteropOptions.Empty;

		var link = root.TryGetProperty("link", out var linkElement)
			? ParseLink(linkElement, directory)
			: CyberNativeLinkOptions.Empty;
		if (!target.IsNativeLlvm && (link.AssemblySources.Count != 0 || cInterop.Sources.Count != 0))
			throw new InvalidDataException("Native assembly and C/C++ source compilation currently requires the LLVM backend. External backends receive Low IR only.");
		if (target.Runtime != CyberRuntimeTarget.Native && link != CyberNativeLinkOptions.Empty)
			throw new InvalidDataException("link options require a native target.");
		if ((link.Script is not null || link.EntrySymbol is not null || link.MapFile is not null ||
			link.Formats.Count != 0)
			&& !target.Freestanding)
			throw new InvalidDataException("Linker scripts, entry overrides, maps and firmware formats require the freestanding profile.");
		if (target.Backend == CyberBackendKind.External && (link.AssemblySources.Count != 0 || link.Formats.Count != 0))
			throw new InvalidDataException("External backends own their assembler and artifact conversion; link.assemblySources and link.formats are LLVM-only.");
		if (link.Memory is not null && !target.IsNativeLlvm)
			throw new InvalidDataException("link.memory runtime hooks currently require the native LLVM backend.");
		if (link.Formats.Count != 0 && (outputType != CyberOutputType.Executable || !outputPath.EndsWith(".elf",
			StringComparison.OrdinalIgnoreCase)))
			throw new InvalidDataException("link.formats requires outputType=executable and an output path ending in '.elf'.");
		if (link.Driver == "direct" && !target.IsNativeLlvm)
			throw new InvalidDataException("link.driver='direct' currently requires the LLVM native backend.");
		ValidateSandbox(sandbox, target, cInterop, link);

		return new CyberProject(
			fullPath,
			name,
			outputType,
			rootSource,
			entryPoint,
			outputPath,
			language,
			stringDefinition,
			diagnostics,
			target,
			optimization,
			features,
			dependencies,
			sandbox,
			cInterop,
			link,
			generators,
			projectReferences,
			additionalFiles) { Packages = packages };
	}

	private static readonly HashSet<string> RootProperties = new(StringComparer.Ordinal) {
		"schemaVersion", "name", "outputType", "root", "entryPoint", "target", "optimization", "output",
		"language", "string", "diagnostics", "features", "dependencies", "packages", "projectReferences",
			"additionalFiles",
		"generators", "sandbox", "cInterop", "link", "mobile"
	};

	private static readonly HashSet<string> SandboxProperties = new(StringComparer.Ordinal) {
		"profile", "nativeTarget", "inlineAssembly", "nativeInterop", "nativeLibraries", "console",
		"threads", "asyncRuntime", "fileSystem", "network", "process", "environment", "osTime",
		"entropy", "unsafeMemory", "reflection", "managedClasses"
	};

	private static void ValidateKnownProperties(JsonElement element, HashSet<string> allowed, string context) {
		if (element.ValueKind != JsonValueKind.Object) return;
		foreach (var property in element.EnumerateObject())
			if (!allowed.Contains(property.Name))
				throw new InvalidDataException($"Unknown {context} property '{property.Name}'. Check the property spelling or schema version.");
	}

	private static void ValidateSchemaVersion(JsonElement element, string context) {
		if (!element.TryGetProperty("schemaVersion", out var version)) return;
		if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var value) || value != 1)
			throw new InvalidDataException($"{context}.schemaVersion must be 1.");
	}

	private static CyberOutputType ParseOutputType(string? value) => value?.Trim().ToLowerInvariant() switch {
		null or "exe" or "executable" => CyberOutputType.Executable,
		"lib" or "library" => CyberOutputType.Library,
		_ => throw new InvalidDataException("outputType must be 'exe'/'executable' or 'lib'/'library'.")
	};

	private static CyberLanguageBindings ParseLanguageBindings(JsonElement element, CyberTargetOptions target) {
		if (element.ValueKind == JsonValueKind.String)
			return ParseLanguageProfile(element.GetString(), target);
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("language must be one of standard/freestanding/script, or a bindings object.");

		var profileText = ReadString(element,
			"profile") ?? (target.Freestanding ? "freestanding" : target.Runtime == CyberRuntimeTarget.Lumine ? "script" : "standard");
		var baseline = ParseLanguageProfile(profileText, target);

		var arrays = baseline.Arrays;
		string? arrayType = baseline.ArrayType;
		if (element.TryGetProperty("arrays", out var arraysElement)) {
			if (arraysElement.ValueKind == JsonValueKind.String) {
				var arraysMode = arraysElement.GetString();
				arrays = ParseArraySugarMode(arraysMode);
				if (string.Equals(arraysMode?.Trim(), "standard", StringComparison.OrdinalIgnoreCase))
					arrayType ??= "Array";
			} else if (arraysElement.ValueKind == JsonValueKind.Object) {
				var arraysMode = ReadString(arraysElement, "mode") ?? "custom";
				arrays = ParseArraySugarMode(arraysMode);
				arrayType = ReadString(arraysElement, "type") ?? arrayType;
				if (string.Equals(arraysMode.Trim(), "standard", StringComparison.OrdinalIgnoreCase))
					arrayType ??= "Array";
			} else throw new InvalidDataException("language.arrays must be a mode string or object.");
		}

		var strings = baseline.Strings;
		string? stringType = baseline.StringType;
		string? stringLiteralFactory = baseline.StringLiteralFactory;
		string? stringConcat = baseline.StringConcat;
		if (element.TryGetProperty("strings", out var stringsElement)) {
			if (stringsElement.ValueKind == JsonValueKind.String) {
				strings = ParseStringSugarMode(stringsElement.GetString());
			} else if (stringsElement.ValueKind == JsonValueKind.Object) {
				strings = ParseStringSugarMode(ReadString(stringsElement, "mode") ?? "custom");
				stringType = ReadString(stringsElement, "type") ?? stringType;
				stringLiteralFactory = ReadString(stringsElement, "literalFactory") ?? stringLiteralFactory;
				stringConcat = ReadString(stringsElement, "concat") ?? stringConcat;
			} else throw new InvalidDataException("language.strings must be a mode string or object.");
		}

		IReadOnlyList<string> modules = baseline.Modules;
		if (element.TryGetProperty("implicitModules", out var modulesElement)) {
			if (modulesElement.ValueKind != JsonValueKind.Array)
				throw new InvalidDataException("language.implicitModules must be an array of strings.");
			var parsedModules = new List<string>();
			foreach (var item in modulesElement.EnumerateArray()) {
				if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
					throw new InvalidDataException("language.implicitModules items must be non-empty strings.");
				parsedModules.Add(item.GetString()!.Trim());
			}
			modules = parsedModules;
		}

		if (arrays == CyberArraySugarMode.Custom && string.IsNullOrWhiteSpace(arrayType))
			throw new InvalidDataException("language.arrays custom mode requires 'type'. Use a generic source type name such as 'KernelArray'.");
		if (strings == CyberStringSugarMode.Custom && string.IsNullOrWhiteSpace(stringType))
			throw new InvalidDataException("language.strings custom mode requires 'type'.");

		return new CyberLanguageBindings(
			baseline.Profile,
			arrays, strings, arrayType, stringType, stringLiteralFactory, stringConcat, modules);
	}

	private static CyberLanguageBindings ParseLanguageProfile(string? value,
		CyberTargetOptions target) => value?.Trim().ToLowerInvariant() switch {
		null or "" or "standard" => CyberLanguageBindings.Standard,
		"freestanding" or "nostd" or "no-std" => CyberLanguageBindings.Freestanding,
		"script" or "scripting" => CyberLanguageBindings.Script,
		_ => throw new InvalidDataException("language.profile must be 'standard', 'freestanding', or 'script'. Custom array/string bindings belong inside one of these profiles.")
	};

	private static CyberArraySugarMode ParseArraySugarMode(string? value) => value?.Trim().ToLowerInvariant() switch {
		// 'standard' is only a configuration shorthand for the source-owned std Array<T>.
		"standard" => CyberArraySugarMode.Custom,
		"pointer" or "raw-pointer" or "raw" => CyberArraySugarMode.Pointer,
		"custom" => CyberArraySugarMode.Custom,
		_ => throw new InvalidDataException("language.arrays.mode must be 'standard', 'pointer', or 'custom'.")
	};

	private static CyberStringSugarMode ParseStringSugarMode(string? value) => value?.Trim().ToLowerInvariant() switch {
		"standard" => CyberStringSugarMode.Standard,
		"zt-utf8" or "zero-terminated-utf8" or "cstring" => CyberStringSugarMode.ZeroTerminatedUtf8,
		"custom" => CyberStringSugarMode.Custom,
		_ => throw new InvalidDataException("language.strings.mode must be 'standard', 'zt-utf8', or 'custom'.")
	};

	private static CyberStringDefinition ParseStringDefinition(JsonElement element) {
		if (element.ValueKind == JsonValueKind.Null)
			return new CyberStringDefinition(CyberStringMode.None);

		if (element.ValueKind == JsonValueKind.String)
			return ParseNamedStringMode(element.GetString());

		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("string must be null, a built-in mode name, or a custom string definition object.");

		if (element.TryGetProperty("custom", out var custom) && custom.ValueKind == JsonValueKind.String)
			return CreateCustom(custom.GetString());

		var mode = ReadString(element, "mode");
		if (string.Equals(mode, "custom", StringComparison.OrdinalIgnoreCase))
			return CreateCustom(ReadString(element, "type"));

		if (mode is not null)
			return ParseNamedStringMode(mode);

		throw new InvalidDataException("Custom string definition must use { \"custom\": \"Namespace.Type\" } or { \"mode\": \"custom\", \"type\": \"Namespace.Type\" }.");
	}

	private static CyberStringDefinition ParseNamedStringMode(string? value) => value?.Trim().ToLowerInvariant() switch {
		"ascii" => new(CyberStringMode.Ascii),
		"utf8" or "utf-8" => new(CyberStringMode.Utf8),
		"utf16" or "utf-16" => new(CyberStringMode.Utf16),
		"utf32" or "utf-32" => new(CyberStringMode.Utf32),
		"none" or "null" => new(CyberStringMode.None),
		null or "" => throw new InvalidDataException("string mode cannot be empty."),
		_ => throw new InvalidDataException("string must be ascii, utf8, utf16, utf32, null, or a custom type definition.")
	};

	private static CyberStringDefinition CreateCustom(string? typeName) {
		if (string.IsNullOrWhiteSpace(typeName))
			throw new InvalidDataException("Custom string type cannot be empty.");
		return new CyberStringDefinition(CyberStringMode.Custom, typeName.Trim());
	}

	private static Dictionary<string, bool> ParseFeatures(JsonElement element) {
		var result = new Dictionary<string, bool>(StringComparer.Ordinal);
		if (element.ValueKind == JsonValueKind.Array) {
			foreach (var item in element.EnumerateArray()) {
				if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
					throw new InvalidDataException("features array items must be non-empty strings.");
				result[item.GetString()!.Trim()] = true;
			}
			return result;
		}

		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("features must be an array of names or an object of boolean flags.");

		foreach (var property in element.EnumerateObject()) {
			if (string.IsNullOrWhiteSpace(property.Name))
				throw new InvalidDataException("feature names cannot be empty.");
			if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
				throw new InvalidDataException($"feature '{property.Name}' must be boolean.");
			result[property.Name] = property.Value.GetBoolean();
		}
		return result;
	}

	private static CyberSandboxOptions ParseSandbox(JsonElement element) {
		if (element.ValueKind == JsonValueKind.String)
			return ParseSandboxProfile(element.GetString());
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("sandbox must be 'trusted', 'gameScript', 'deterministicGameScript', or an object.");

		ValidateKnownProperties(element, SandboxProperties, "sandbox");
		var profileName = ReadString(element, "profile") ?? "trusted";
		var baseline = ParseSandboxProfile(profileName);
		bool Pick(string name, bool fallback) => ReadBool(element, name) ?? fallback;
		return baseline with {
			AllowNativeTarget = Pick("nativeTarget", baseline.AllowNativeTarget),
			AllowInlineAssembly = Pick("inlineAssembly", baseline.AllowInlineAssembly),
			AllowNativeInterop = Pick("nativeInterop", baseline.AllowNativeInterop),
			AllowNativeLibraries = Pick("nativeLibraries", baseline.AllowNativeLibraries),
			AllowConsole = Pick("console", baseline.AllowConsole),
			AllowThreads = Pick("threads", baseline.AllowThreads),
			AllowAsyncRuntime = Pick("asyncRuntime", baseline.AllowAsyncRuntime),
			AllowFileSystem = Pick("fileSystem", baseline.AllowFileSystem),
			AllowNetwork = Pick("network", baseline.AllowNetwork),
			AllowProcess = Pick("process", baseline.AllowProcess),
			AllowEnvironment = Pick("environment", baseline.AllowEnvironment),
			AllowOperatingSystemTime = Pick("osTime", baseline.AllowOperatingSystemTime),
			AllowEntropy = Pick("entropy", baseline.AllowEntropy),
			AllowUnsafeMemory = Pick("unsafeMemory", baseline.AllowUnsafeMemory),
			AllowReflection = Pick("reflection", baseline.AllowReflection),
			ManagedClassesByDefault = Pick("managedClasses", baseline.ManagedClassesByDefault)
		};
	}

	private static CyberSandboxOptions ParseSandboxProfile(string? value) => value?.Trim().ToLowerInvariant() switch {
		null or "" or "trusted" => CyberSandboxOptions.Trusted,
		"gamescript" or "game-script" or "game_script" or "script" => CyberSandboxOptions.GameScript,
		"deterministicgamescript" or "deterministic-game-script" or "deterministic_game_script" or "deterministic" => CyberSandboxOptions.DeterministicGameScript,
		_ => throw new InvalidDataException("sandbox.profile must be 'trusted', 'gameScript', or 'deterministicGameScript'.")
	};

	private static void ValidateSandbox(
		CyberSandboxOptions sandbox,
		CyberTargetOptions target,
		CyberCInteropOptions cInterop,
		CyberNativeLinkOptions link) {
		if (!sandbox.AllowNativeTarget && target.Runtime == CyberRuntimeTarget.Native)
			throw new InvalidDataException($"sandbox profile '{sandbox.Profile}' forbids native targets; use Lumine VM/JIT for isolated scripts.");
		if (!sandbox.AllowInlineAssembly && link.AssemblySources.Count != 0)
			throw new InvalidDataException($"sandbox profile '{sandbox.Profile}' forbids link.assemblySources.");
		if (!sandbox.AllowNativeInterop && cInterop.Sources.Count != 0)
			throw new InvalidDataException($"sandbox profile '{sandbox.Profile}' forbids C/C++ interop sources.");
		if (!sandbox.AllowNativeLibraries && link.Libraries.Count != 0)
			throw new InvalidDataException($"sandbox profile '{sandbox.Profile}' forbids native link libraries.");
	}

	private static List<CyberProjectReference> ParseProjectReferences(JsonElement element, string projectDirectory,
		string ownerProjectPath) {
		if (element.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException("projectReferences must be an array of workspace project names or { name, optional } objects.");

		var result = new List<CyberProjectReference>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in element.EnumerateArray()) {
			string? name;
			var optional = false;
			if (item.ValueKind == JsonValueKind.String) {
				name = item.GetString();
			} else if (item.ValueKind == JsonValueKind.Object) {
				name = ReadString(item, "name") ?? ReadString(item, "project");
				optional = ReadBool(item, "optional") ?? false;
			} else {
				throw new InvalidDataException("projectReferences entries must be project-name strings or objects.");
			}

			if (string.IsNullOrWhiteSpace(name))
				throw new InvalidDataException("projectReferences project name cannot be empty.");
			name = name.Trim();
			if (!seen.Add(name))
				throw new InvalidDataException($"Duplicate project reference '{name}'.");

			string resolved;
			try {
				resolved = CyberWorkspaceResolver.ResolveProjectPath(name, projectDirectory);
			} catch (FileNotFoundException) when (optional) {
				continue;
			}
			if (CyberPath.Equals(resolved, ownerProjectPath))
				throw new InvalidDataException($"Project '{name}' cannot reference itself.");
			result.Add(new CyberProjectReference(name, resolved, optional));
		}
		return result;
	}

	private static List<CyberGeneratorReference> ParseGenerators(JsonElement element, string projectDirectory) {
		if (element.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException("generators must be an array of project names/.cyberproj paths or { project|path, phase } objects.");

		var result = new List<CyberGeneratorReference>();
		foreach (var item in element.EnumerateArray()) {
			string? path;
			var phase = CyberGeneratorPhase.Syntax;
			if (item.ValueKind == JsonValueKind.String) {
				path = item.GetString();
			} else if (item.ValueKind == JsonValueKind.Object) {
				path = ReadString(item, "project") ?? ReadString(item, "path");
				var phaseText = ReadString(item, "phase")?.Trim().ToLowerInvariant();
				phase = phaseText switch {
					null or "" or "syntax" => CyberGeneratorPhase.Syntax,
					"lowir" or "low-ir" or "ir" => CyberGeneratorPhase.LowIr,
					_ => throw new InvalidDataException("generator phase must be 'syntax' or 'lowIr'.")
				};
			} else {
				throw new InvalidDataException("generator entries must be strings or objects.");
			}

			if (string.IsNullOrWhiteSpace(path))
				throw new InvalidDataException("generator path cannot be empty.");
			var full = CyberWorkspaceResolver.ResolveProjectPath(path, projectDirectory);
			result.Add(new CyberGeneratorReference(full, phase));
		}
		return result;
	}

	private static List<CyberPackageReference> ParseDependencies(JsonElement element, string projectDirectory) {
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("dependencies must be an object keyed by Cyber module name.");

		var result = new List<CyberPackageReference>();
		var seenModules = new HashSet<string>(StringComparer.Ordinal);
		foreach (var property in element.EnumerateObject()) {
			var module = property.Name.Replace('\\', '/').Trim().Trim('/');
			if (module.Length == 0 || module.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".."))
				throw new InvalidDataException($"Invalid dependency module name '{property.Name}'.");
			if (!seenModules.Add(module))
				throw new InvalidDataException($"Duplicate dependency module '{module}'.");

			string? path = null;
			string? git = null;
			string? gitRef = null;
			string? gitFile = null;
			string minimum = "0.0.0";
			string? maximum = null;
			var optional = false;

			if (property.Value.ValueKind == JsonValueKind.String) {
				path = ResolveDependencyPath(projectDirectory, property.Value.GetString(), module);
			} else if (property.Value.ValueKind == JsonValueKind.Object) {
				var dep = property.Value;
				var rawPath = ReadString(dep, "path");
				path = rawPath is null ? null : ResolveDependencyPath(projectDirectory, rawPath, module);
				git = NullIfBlank(ReadString(dep, "git"));
				gitRef = NullIfBlank(ReadString(dep, "ref"));
				gitFile = NullIfBlank(ReadString(dep, "file"));
				if (git is not null) {
					if (path is not null)
						throw new InvalidDataException($"Dependency '{module}' cannot specify both path and git.");
					if (gitFile is null)
						throw new InvalidDataException($"Git dependency '{module}' requires a repository-relative 'file'.");
					Cyber.Compiler.Compilation.CyberGitPackageResolver.ValidateSource(git, gitRef ?? "HEAD", gitFile);
					gitRef ??= "HEAD";
				} else if (gitRef is not null || gitFile is not null)
					throw new InvalidDataException($"Dependency '{module}' specifies 'ref' or 'file' without 'git'.");
				minimum = NullIfBlank(ReadString(dep, "minVersion")) ?? "0.0.0";
				maximum = NullIfBlank(ReadString(dep, "maxVersionExclusive"));
				optional = ReadBool(dep, "optional") ?? false;
			} else {
				throw new InvalidDataException($"Dependency '{module}' must be a path string or an object.");
			}

			if (!Version.TryParse(minimum, out _))
				throw new InvalidDataException($"Dependency '{module}' minVersion must be numeric.");
			if (maximum is not null && !Version.TryParse(maximum, out _))
				throw new InvalidDataException($"Dependency '{module}' maxVersionExclusive must be numeric.");
			if (maximum is not null && Version.Parse(minimum) >= Version.Parse(maximum))
				throw new InvalidDataException($"Dependency '{module}' minVersion must be less than maxVersionExclusive.");

			result.Add(new CyberPackageReference(module, path, minimum, maximum, optional) {
				Git = git, GitRef = gitRef, GitFile = gitFile
			});
		}
		return result;
	}

	private static string ResolveDependencyPath(string projectDirectory, string? rawPath, string module) {
		if (string.IsNullOrWhiteSpace(rawPath))
			throw new InvalidDataException($"Dependency '{module}' path cannot be empty.");
		var full = Path.IsPathRooted(rawPath)
			? Path.GetFullPath(rawPath)
			: Path.GetFullPath(Path.Combine(projectDirectory, rawPath));
		if (!string.Equals(Path.GetExtension(full), ".cylib", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException($"Dependency '{module}' path must point to a .cylib file.");
		return full;
	}

	private static CyberCInteropOptions ParseCInterop(JsonElement element, string projectDirectory) {
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("cInterop must be an object.");

		var clang = NullIfBlank(ReadString(element, "clang"));
		var clangCpp = NullIfBlank(ReadString(element, "clangCpp")) ?? NullIfBlank(ReadString(element, "clang++"));
		var headerLanguage = (ReadString(element, "headerLanguage") ?? "auto").Trim().ToLowerInvariant();
		if (headerLanguage is not ("auto" or "c" or "c++" or "cpp"))
			throw new InvalidDataException("cInterop.headerLanguage must be 'auto', 'c', or 'c++'.");
		if (headerLanguage == "cpp") headerLanguage = "c++";

		var cStandard = (ReadString(element, "cStandard") ?? "c17").Trim();
		var cppStandard = (ReadString(element, "cppStandard") ?? "c++20").Trim();
		if (cStandard.Length == 0 || cppStandard.Length == 0)
			throw new InvalidDataException("cInterop language standards cannot be empty.");

		var includePaths = ReadStringArray(element, "includePaths")
			.Select(path => ResolveInteropPath(projectDirectory, path, requireExisting: false))
			.ToArray();
		var defines = ReadStringArray(element, "defines");
		var arguments = ReadStringArray(element, "arguments");
		var sources = ReadStringArray(element, "sources")
			.Select(path => ResolveInteropSource(projectDirectory, path))
			.ToArray();

		var wrappers = CyberCInteropWrapperOptions.Default;
		if (element.TryGetProperty("wrappers", out var wrapperElement)) {
			if (wrapperElement.ValueKind != JsonValueKind.Object)
				throw new InvalidDataException("cInterop.wrappers must be an object.");
			var enabled = !wrapperElement.TryGetProperty("enabled", out var enabledElement) ||
				enabledElement.ValueKind != JsonValueKind.False;
			var variants = ReadStringArray(wrapperElement, "variants");
			if (variants.Length == 0) variants = CyberCInteropWrapperOptions.Default.Variants.ToArray();
			var allowed = new HashSet<string>(["char8", "string8", "string"], StringComparer.OrdinalIgnoreCase);
			if (variants.Any(v => !allowed.Contains(v)))
				throw new InvalidDataException("cInterop.wrappers.variants supports only char8, string8, and string.");
			wrappers = new CyberCInteropWrapperOptions(
				enabled,
				variants.Select(v => v.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray(),
				ReadStringArray(wrapperElement, "excludeFunctions"),
				ReadStringArray(wrapperElement, "pointerOnlyFunctions"));
		}

		return new CyberCInteropOptions(
			clang,
			clangCpp,
			headerLanguage,
			cStandard,
			cppStandard,
			includePaths,
			defines,
			arguments,
			sources,
			wrappers);
	}

	private static string ResolveInteropSource(string projectDirectory, string rawPath) {
		var full = ResolveInteropPath(projectDirectory, rawPath, requireExisting: true);
		var extension = Path.GetExtension(full).ToLowerInvariant();
		if (extension is not (".c" or ".cc" or ".cpp" or ".cxx" or ".c++"))
			throw new InvalidDataException($"C/C++ source '{rawPath}' must use .c, .cc, .cpp, .cxx, or .c++.");
		return full;
	}

	private static string ResolveInteropPath(string projectDirectory, string rawPath, bool requireExisting) {
		if (string.IsNullOrWhiteSpace(rawPath))
			throw new InvalidDataException("C/C++ interop path cannot be empty.");
		var expanded = ExpandProjectVariables(rawPath.Trim());
		var full = Path.IsPathRooted(expanded)
			? Path.GetFullPath(expanded)
			: Path.GetFullPath(Path.Combine(projectDirectory, expanded));
		if (requireExisting && !File.Exists(full) && !Directory.Exists(full))
			throw new FileNotFoundException($"C/C++ interop path not found: {full}", full);
		return full;
	}

	private static string ExpandProjectVariables(string value) {
		value = Environment.ExpandEnvironmentVariables(value);
		const string prefix = "${env:";
		var index = 0;
		while ((index = value.IndexOf(prefix, index, StringComparison.OrdinalIgnoreCase)) >= 0) {
			var end = value.IndexOf('}', index + prefix.Length);
			if (end < 0) break;
			var name = value[(index + prefix.Length)..end];
			var replacement = Environment.GetEnvironmentVariable(name) ?? string.Empty;
			value = value[..index] + replacement + value[(end + 1)..];
			index += replacement.Length;
		}
		return value;
	}

	private static CyberNativeLinkOptions ParseLink(JsonElement element, string projectDirectory) {
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("link must be an object.");

		var searchPaths = ReadStringArray(element, "searchPaths")
			.Select(path => ResolveInteropPath(projectDirectory, path, requireExisting: false))
			.ToArray();
		var libraries = ReadStringArray(element, "libraries");
		var arguments = ReadStringArray(element, "arguments");
		var assemblySources = ParseAssemblySources(element, projectDirectory);
		var driver = (ReadString(element, "driver") ?? "clang").Trim().ToLowerInvariant();
		if (driver is not ("clang" or "direct"))
			throw new InvalidDataException("link.driver must be 'clang' or 'direct'.");
		var formats = ReadStringArray(element, "formats").Select(x => x.ToLowerInvariant()).ToArray();
		if (formats.Any(x => x is not ("elf" or "bin" or "hex")) ||
			formats.Distinct(StringComparer.Ordinal).Count() != formats.Length)
			throw new InvalidDataException("link.formats supports distinct 'elf', 'bin' and 'hex' values.");
		var scriptText = NullIfBlank(ReadString(element, "script"));
		var mapText = NullIfBlank(ReadString(element, "mapFile"));
		var entry = NullIfBlank(ReadString(element, "entrySymbol"));
		if (entry is not null && entry.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '$' or '@')))
			throw new InvalidDataException("link.entrySymbol must be a native linker symbol.");
		return new CyberNativeLinkOptions(searchPaths, libraries, arguments, assemblySources) {
			Driver = driver,
			Tool = NullIfBlank(ReadString(element, "tool")),
			Script = scriptText is null ? null : ResolveInteropPath(projectDirectory, scriptText,
				requireExisting: true),
			EntrySymbol = entry,
			MapFile = mapText is null ? null : ResolveInteropPath(projectDirectory, mapText, requireExisting: false),
			ObjcopyTool = NullIfBlank(ReadString(element, "objcopyTool")),
			Formats = formats,
			NoStandardLibrary = ReadBool(element, "noStandardLibrary"),
			Memory = element.TryGetProperty("memory", out var hooks) ? ParseMemoryHooks(hooks) : null
		};
	}

	private static CyberMemoryHooks ParseMemoryHooks(JsonElement element) {
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("link.memory must be an object containing alloc/free/copy/set symbols.");
		foreach (var property in element.EnumerateObject())
			if (property.Name is not ("alloc" or "free" or "copy" or "set"))
				throw new InvalidDataException($"Unknown link.memory property '{property.Name}'.");
		string Symbol(string key) {
			var value = ReadString(element, key)?.Trim();
			if (string.IsNullOrEmpty(value) || !(char.IsLetter(value[0]) || value[0] == '_')
				|| value.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '_')))
				throw new InvalidDataException($"link.memory.{key} must be a C-compatible external symbol.");
			return value;
		}
		var memory = new CyberMemoryHooks(Symbol("alloc"), Symbol("free"), Symbol("copy"), Symbol("set"));
		if (new[] { memory.Alloc, memory.Free, memory.Copy, memory.Set }.Distinct(StringComparer.Ordinal).Count() != 4)
			throw new InvalidDataException("link.memory hooks must have distinct symbols and compatible ABIs.");
		return memory;
	}

	private static IReadOnlyList<CyberAssemblySource> ParseAssemblySources(JsonElement link, string projectDirectory) {
		if (!link.TryGetProperty("assemblySources", out var element))
			return Array.Empty<CyberAssemblySource>();
		if (element.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException("link.assemblySources must be an array of source paths or conditional source objects.");

		var result = new List<CyberAssemblySource>();
		foreach (var item in element.EnumerateArray()) {
			if (item.ValueKind == JsonValueKind.String) {
				result.Add(CyberAssemblySource.Unconditional(ResolveAssemblySource(projectDirectory,
					item.GetString())));
				continue;
			}
			if (item.ValueKind != JsonValueKind.Object)
				throw new InvalidDataException("link.assemblySources items must be strings or objects.");

			var rawPath = ReadString(item, "path");
			var path = ResolveAssemblySource(projectDirectory, rawPath);
			var architectures = ReadStringOrArray(item, "arch");
			var operatingSystems = ReadStringOrArray(item, "os");
			var cpu = NullIfBlank(ReadString(item, "cpu"));
			var minimumCpu = NullIfBlank(ReadString(item, "minCpu")) ?? NullIfBlank(ReadString(item, "min_cpu"));
			var requiredTargetFeatures = ReadStringOrArray(item, "requires");
			var requiredProjectFeatures = ReadStringOrArray(item, "whenFeatures");
			var sourceArguments = ReadStringArray(item, "arguments");
			result.Add(new CyberAssemblySource(
				path,
				architectures,
				operatingSystems,
				cpu,
				minimumCpu,
				requiredTargetFeatures,
				requiredProjectFeatures,
				sourceArguments));
		}
		return result;
	}

	private static string ResolveAssemblySource(string projectDirectory, string? rawPath) {
		if (string.IsNullOrWhiteSpace(rawPath))
			throw new InvalidDataException("link.assemblySources path cannot be empty.");
		var full = Path.IsPathRooted(rawPath)
			? Path.GetFullPath(rawPath)
			: Path.GetFullPath(Path.Combine(projectDirectory, rawPath));
		var extension = Path.GetExtension(full);
		if (!extension.Equals(".s", StringComparison.OrdinalIgnoreCase)
			&& !extension.Equals(".asm", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException($"Assembly source '{rawPath}' must use .s, .S or .asm.");
		if (!File.Exists(full))
			throw new FileNotFoundException($"Assembly source not found: {full}", full);
		return full;
	}

	private static string[] ReadStringOrArray(JsonElement element, string property) {
		if (!element.TryGetProperty(property, out var value)) return [];
		if (value.ValueKind == JsonValueKind.String) {
			var text = value.GetString();
			if (string.IsNullOrWhiteSpace(text))
				throw new InvalidDataException($"{property} cannot be empty.");
			return [text.Trim()];
		}
		if (value.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException($"{property} must be a string or array of strings.");
		var result = new List<string>();
		foreach (var item in value.EnumerateArray()) {
			if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
				throw new InvalidDataException($"{property} items must be non-empty strings.");
			result.Add(item.GetString()!.Trim());
		}
		return result.ToArray();
	}

	private static string[] ReadStringArray(JsonElement element, string property) {
		if (!element.TryGetProperty(property, out var value)) return [];
		if (value.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException($"{property} must be an array of strings.");
		var result = new List<string>();
		foreach (var item in value.EnumerateArray()) {
			if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
				throw new InvalidDataException($"{property} items must be non-empty strings.");
			result.Add(item.GetString()!.Trim());
		}
		return result.ToArray();
	}

	private static CyberDiagnosticOptions ParseDiagnostics(JsonElement element) {
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("diagnostics must be an object.");

		var throws = (ReadString(element, "throwsDeclarations") ?? "required").Trim().ToLowerInvariant();
		if (throws is not ("required" or "inferred"))
			throw new InvalidDataException("diagnostics.throwsDeclarations must be 'required' or 'inferred'.");

		var nullForgiving = NormalizeSeverity(ReadString(element, "nullForgiving") ?? "off",
			"diagnostics.nullForgiving");
		var possiblyNull = NormalizeSeverity(ReadString(element, "possiblyNull") ?? "warning",
			"diagnostics.possiblyNull");
		return new CyberDiagnosticOptions(throws, nullForgiving, possiblyNull);
	}

	private static string NormalizeSeverity(string value, string property) {
		var normalized = value.Trim().ToLowerInvariant();
		if (normalized is not ("off" or "warning" or "error"))
			throw new InvalidDataException($"{property} must be 'off', 'warning', or 'error'.");
		return normalized;
	}

	private static string? ReadString(JsonElement element, string property) {
		if (!element.TryGetProperty(property, out var value)) return null;
		if (value.ValueKind == JsonValueKind.Null) return null;
		if (value.ValueKind != JsonValueKind.String)
			throw new InvalidDataException($"{property} must be a string.");
		return value.GetString();
	}

	private static string ResolveInsideProject(string projectDirectory, string relativePath, string what) {
		if (Path.IsPathRooted(relativePath))
			throw new InvalidDataException($"{what} must be relative to the .cyberproj directory.");

		var full = Path.GetFullPath(Path.Combine(projectDirectory, relativePath));
		if (!CyberPath.IsInside(projectDirectory, full))
			throw new InvalidDataException($"{what} cannot escape the project directory.");
		return full;
	}

	private static void ValidateProjectName(string name) {
		if (string.IsNullOrWhiteSpace(name))
			throw new InvalidDataException("Project name cannot be empty.");
		if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
			throw new InvalidDataException($"Project name '{name}' contains invalid file-name characters.");
	}

	private static CyberTargetOptions ParseTarget(JsonElement element, string projectDirectory) {
		if (element.ValueKind == JsonValueKind.String) {
			return element.GetString()?.Trim().ToLowerInvariant() switch {
				"lumine" => new CyberTargetOptions(CyberRuntimeTarget.Lumine, CyberBackendKind.Lumine),
				"native" or "llvm" => new CyberTargetOptions(CyberRuntimeTarget.Native, CyberBackendKind.Llvm,
					UseAppHost: false) { BackendId = "llvm" },
				_ => throw new InvalidDataException("target must be 'lumine', 'native'/'llvm', or an object.")
			};
		}

		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("target must be a string or object.");

		var runtimeText = (ReadString(element, "runtime") ?? "lumine").Trim().ToLowerInvariant();
		var runtime = runtimeText switch {
			"lumine" => CyberRuntimeTarget.Lumine,
			"native" => CyberRuntimeTarget.Native,
			_ => throw new InvalidDataException("target.runtime must be 'lumine' or 'native'.")
		};

		var backendText = (ReadString(element,
			"backend") ?? (runtime == CyberRuntimeTarget.Native ? "llvm" : "lumine")).Trim().ToLowerInvariant();
		if (backendText.Length == 0 || backendText.Any(ch => !(char.IsAsciiLetterOrDigit(ch) ||
			ch is '-' or '_' or '.')))
			throw new InvalidDataException("target.backend must be a nonempty identifier containing letters, digits, '-', '_' or '.'.");
		var backend = backendText switch {
			"lumine" => CyberBackendKind.Lumine,
			"llvm" => CyberBackendKind.Llvm,
			_ => CyberBackendKind.External
		};
		CyberExternalBackendOptions? externalBackend = null;
		if (backend == CyberBackendKind.External) {
			if (!element.TryGetProperty("backendPlugin", out var plugin) || plugin.ValueKind != JsonValueKind.Object)
				throw new InvalidDataException($"External backend '{backendText}' requires target.backendPlugin object.");
			var executable = NullIfBlank(ReadString(plugin, "executable"));
			if (executable is null)
				throw new InvalidDataException("target.backendPlugin.executable is required.");
			var triples = ReadStringArray(plugin, "supportedTriples");
			var profiles = ReadStringArray(plugin, "supportedProfiles").Select(x => x.ToLowerInvariant()).ToArray();
			if (profiles.Any(x => x is not ("standard" or "freestanding")))
				throw new InvalidDataException("External native backend supports only standard/freestanding profiles.");
			var timeout = 120;
			if (plugin.TryGetProperty("timeoutSeconds", out var timeoutElement)
				&& (timeoutElement.ValueKind != JsonValueKind.Number || !timeoutElement.TryGetInt32(out timeout)))
				throw new InvalidDataException("target.backendPlugin.timeoutSeconds must be an integer.");
			if (timeout is < 1 or > 3600)
				throw new InvalidDataException("target.backendPlugin.timeoutSeconds must be between 1 and 3600.");
			externalBackend = new CyberExternalBackendOptions(
				executable.Contains('/') || executable.Contains('\\') || executable.StartsWith('.')
					? ResolveInteropPath(projectDirectory, executable, requireExisting: false)
					: executable,
				ReadStringArray(plugin, "arguments"), triples, profiles, timeout);
		} else if (element.TryGetProperty("backendPlugin", out _))
			throw new InvalidDataException("target.backendPlugin is only valid for external backends.");

		var useAppHost = runtime == CyberRuntimeTarget.Lumine
			? ReadBool(element, "appHost") ?? true
			: false;
		var runtimeVersion = runtime == CyberRuntimeTarget.Lumine
			? NullIfBlank(ReadString(element, "runtimeVersion")) ?? CyberToolchainInfo.MinimumLumineRuntimeVersion
			: CyberToolchainInfo.MinimumLumineRuntimeVersion;
		if (!Version.TryParse(runtimeVersion, out _))
			throw new InvalidDataException("target.runtimeVersion must be a numeric version such as '0.1.0'.");
		var rollForward = runtime == CyberRuntimeTarget.Lumine
			? (ReadString(element, "rollForward") ?? "latestPatch").Trim()
			: "latestPatch";
		if (rollForward.ToLowerInvariant() is not ("disable" or "latestpatch" or "minor" or "major"))
			throw new InvalidDataException("target.rollForward must be 'disable', 'latestPatch', 'minor', or 'major'.");

		return new CyberTargetOptions(
			runtime,
			backend,
			NullIfBlank(ReadString(element, "triple")),
			NullIfBlank(ReadString(element, "cpu")),
			NullIfBlank(ReadString(element, "features")),
			NullIfBlank(ReadString(element, "llvmTool")),
			useAppHost,
			runtimeVersion,
			rollForward,
			NullIfBlank(ReadString(element, "appHostTool")),
			ParseNativeLibraryKind(ReadString(element, "libraryKind")),
			ReadBool(element, "freestanding") ?? false,
			NullIfBlank(ReadString(element, "linkerScript")),
			NullIfBlank(ReadString(element, "archiverTool")),
			NullIfBlank(ReadString(element, "entrySymbol")) ?? "main",
			(NullIfBlank(ReadString(element, "endian")) ?? "auto").ToLowerInvariant(),
			NullIfBlank(ReadString(element, "sysroot"))) {
			BackendId = backendText,
			ExternalBackend = externalBackend,
			Codegen = element.TryGetProperty("codegen",
				out var codegenElement) ? ParseCodegen(codegenElement) : new CyberCodegenOptions(),
			PointerBitsOverride = element.TryGetProperty("pointerBits", out var pointerBitsElement)
				? (pointerBitsElement.ValueKind == JsonValueKind.Number && pointerBitsElement.TryGetInt32(out var bits)
					? bits : throw new InvalidDataException("target.pointerBits must be an integer."))
				: null
		};
	}

	private static CyberCodegenOptions ParseCodegen(JsonElement element) {
		if (element.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("target.codegen must be an object.");
		foreach (var property in element.EnumerateObject())
			if (property.Name is not ("noRedZone" or "framePointer" or "noBuiltins" or "codeModel" or "relocationModel" or "functionSections" or "dataSections" or "stackProtector" or "noUnwindTables"))
				throw new InvalidDataException($"Unknown target.codegen property '{property.Name}'.");
		var codeModel = (ReadString(element, "codeModel") ?? "default").Trim().ToLowerInvariant();
		var reloc = (ReadString(element, "relocationModel") ?? "default").Trim().ToLowerInvariant();
		if (codeModel is not ("default" or "tiny" or "small" or "kernel" or "medium" or "large"))
			throw new InvalidDataException("target.codegen.codeModel must be default/tiny/small/kernel/medium/large.");
		if (reloc is not ("default" or "static" or "pic" or "pie"))
			throw new InvalidDataException("target.codegen.relocationModel must be default/static/pic/pie.");
		var stackProtector = (ReadString(element, "stackProtector") ?? "default").Trim().ToLowerInvariant();
		if (stackProtector is not ("default" or "off" or "basic" or "strong" or "all"))
			throw new InvalidDataException("target.codegen.stackProtector must be default/off/basic/strong/all.");
		return new CyberCodegenOptions(
			ReadBool(element, "noRedZone") ?? false,
			ReadBool(element, "framePointer") ?? false,
			ReadBool(element, "noBuiltins") ?? false,
			codeModel, reloc,
			ReadBool(element, "functionSections") ?? false,
			ReadBool(element, "dataSections") ?? false,
			stackProtector,
			ReadBool(element, "noUnwindTables") ?? false);
	}

	private static CyberNativeLibraryKind ParseNativeLibraryKind(string? value) => value?.Trim().ToLowerInvariant() switch {
		null or "" or "object" or "obj" => CyberNativeLibraryKind.Object,
		"static" or "staticlib" or "archive" => CyberNativeLibraryKind.Static,
		"shared" or "sharedlib" or "dynamic" => CyberNativeLibraryKind.Shared,
		_ => throw new InvalidDataException("target.libraryKind must be 'object', 'static', or 'shared'.")
	};

	private static void ValidateTarget(CyberTargetOptions target) {
		if (target.Runtime == CyberRuntimeTarget.Lumine && target.Backend != CyberBackendKind.Lumine)
			throw new InvalidDataException("The Lumine runtime requires backend='lumine'.");
		if (target.Runtime == CyberRuntimeTarget.Native && target.Backend == CyberBackendKind.Lumine)
			throw new InvalidDataException("Native targets require LLVM or a configured external backend.");
		if (!target.IsNativeLlvm && target.Codegen != new CyberCodegenOptions())
			throw new InvalidDataException("target.codegen options currently require the native LLVM backend.");
		if (target.Backend == CyberBackendKind.External && target.ExternalBackend is null)
			throw new InvalidDataException("External backend requires backendPlugin configuration.");
		if (target.Runtime != CyberRuntimeTarget.Native && target.Freestanding)
			throw new InvalidDataException("target.freestanding is available only for native/LLVM projects.");
		if (target.Runtime != CyberRuntimeTarget.Native && target.NativeLibraryKind != CyberNativeLibraryKind.Object)
			throw new InvalidDataException("target.libraryKind is available only for native/LLVM projects.");
		if (string.IsNullOrWhiteSpace(target.EntrySymbol)
			|| target.EntrySymbol.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '$' or '@')))
			throw new InvalidDataException("target.entrySymbol must be a non-empty native linker symbol.");
		if (target.Endian is not ("auto" or "little" or "big"))
			throw new InvalidDataException("target.endian must be 'auto', 'little', or 'big'.");
		if (target.PointerBitsOverride is not null && target.PointerBitsOverride is not (32 or 64))
			throw new InvalidDataException("target.pointerBits currently supports only 32 or 64.");
		if (target.PointerBitsOverride is not null && target.Backend != CyberBackendKind.External)
			throw new InvalidDataException("target.pointerBits override is supported only by external native backends to avoid LLVM ABI mismatches.");
	}

	private static void ValidateLanguageTarget(CyberLanguageBindings language, CyberTargetOptions target) {
		if (language.Profile == CyberLanguageProfile.Script && target.Runtime != CyberRuntimeTarget.Lumine)
			throw new InvalidDataException("The 'script' language profile executes exclusively on LumineVM (target.runtime='lumine').");
		if (language.Profile == CyberLanguageProfile.Freestanding && (!target.IsNative || !target.Freestanding))
			throw new InvalidDataException("The 'freestanding' profile requires target.runtime='native' and target.freestanding=true.");
		if (language.Profile == CyberLanguageProfile.Standard && target.Runtime != CyberRuntimeTarget.Native)
			throw new InvalidDataException("The 'standard' profile targets native operating systems. Use 'script' for LumineVM.");
		if (target.Freestanding != (language.Profile == CyberLanguageProfile.Freestanding))
			throw new InvalidDataException("target.freestanding and language.profile='freestanding' must agree.");
		if (target.Backend == CyberBackendKind.External && target.ExternalBackend is { } plugin) {
			var profile = language.Profile.ToString().ToLowerInvariant();
			if (plugin.SupportedProfiles.Count != 0 && !plugin.SupportedProfiles.Contains(profile,
				StringComparer.Ordinal))
				throw new InvalidDataException($"Backend '{target.BackendId}' does not support profile '{profile}'.");
			if (plugin.SupportedTriples.Count != 0 && !plugin.SupportedTriples.Contains(target.Triple ?? "host",
				StringComparer.OrdinalIgnoreCase))
				throw new InvalidDataException($"Backend '{target.BackendId}' does not support target triple '{target.Triple ?? "host"}'.");
		}
	}

	private static CyberOptimizationLevel ParseOptimization(string? value) => value?.Trim().ToLowerInvariant() switch {
		null or "debug" or "none" or "o0" => CyberOptimizationLevel.Debug,
		"release" or "optimized" or "o2" or "o3" => CyberOptimizationLevel.Release,
		_ => throw new InvalidDataException("optimization must be 'debug' or 'release'.")
	};

	private static string GetDefaultOutput(string name, CyberOutputType outputType, CyberTargetOptions target) {
		if (target.Runtime == CyberRuntimeTarget.Lumine) {
			if (outputType == CyberOutputType.Library || !target.UseAppHost)
				return Path.Combine("bin", $"{name}.dll");

			var windows = target.Triple?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
				|| (target.Triple is null && OperatingSystem.IsWindows());
			return Path.Combine("bin", windows ? $"{name}.exe" : name);
		}

		var nativeWindows = IsWindowsTarget(target);
		var nativeMac = target.Triple?.Contains("darwin", StringComparison.OrdinalIgnoreCase) == true
			|| target.Triple?.Contains("apple", StringComparison.OrdinalIgnoreCase) == true
			|| (target.Triple is null && OperatingSystem.IsMacOS());

		if (outputType == CyberOutputType.Library) {
			var file = target.NativeLibraryKind switch {
				CyberNativeLibraryKind.Object => nativeWindows ? $"{name}.obj" : $"{name}.o",
				CyberNativeLibraryKind.Static => nativeWindows ? $"{name}.lib" : $"lib{name}.a",
				CyberNativeLibraryKind.Shared => nativeWindows ? $"{name}.dll" : nativeMac ? $"lib{name}.dylib" : $"lib{name}.so",
				_ => throw new InvalidOperationException("Unsupported native library kind.")
			};
			return Path.Combine("bin", file);
		}

		return Path.Combine("bin", target.Freestanding ? $"{name}.elf" : nativeWindows ? $"{name}.exe" : name);
	}

	private static void ValidateOutputExtension(CyberOutputType outputType, string outputPath,
		CyberTargetOptions target) {
		if (target.Runtime == CyberRuntimeTarget.Lumine) {
			if (outputType == CyberOutputType.Library || !target.UseAppHost) {
				if (!string.Equals(Path.GetExtension(outputPath), ".dll", StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException("Portable Lumine assembly output must use the .dll extension.");
			} else {
				if (string.Equals(Path.GetExtension(outputPath), ".dll", StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException("A Lumine apphost executable cannot use .dll as its output path. Set target.appHost=false for payload-only output.");
				if (IsWindowsTarget(target) && !string.Equals(Path.GetExtension(outputPath), ".exe",
					StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException("A Windows Lumine apphost output must use the .exe extension.");
			}
			return;
		}

		if (outputType == CyberOutputType.Library) {
			var extension = Path.GetExtension(outputPath).ToLowerInvariant();
			var expected = target.NativeLibraryKind switch {
				CyberNativeLibraryKind.Object => IsWindowsTarget(target) ? new[] { ".obj", ".o" } : new[] { ".o" },
				CyberNativeLibraryKind.Static => IsWindowsTarget(target) ? new[] { ".lib", ".a" } : new[] { ".a" },
				CyberNativeLibraryKind.Shared => IsWindowsTarget(target) ? new[] { ".dll" } :
					target.Triple?.Contains("darwin", StringComparison.OrdinalIgnoreCase) == true ||
						target.Triple?.Contains("apple", StringComparison.OrdinalIgnoreCase) == true
						? new[] { ".dylib" }
						: new[] { ".so" },
				_ => Array.Empty<string>()
			};
			if (!expected.Contains(extension, StringComparer.OrdinalIgnoreCase))
				throw new InvalidDataException($"Native {target.NativeLibraryKind.ToString().ToLowerInvariant()} library output must use: {string.Join(", ", expected)}.");
		}
	}

	private static bool? ReadBool(JsonElement element, string property) {
		if (!element.TryGetProperty(property, out var value)) return null;
		if (value.ValueKind == JsonValueKind.Null) return null;
		if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
			throw new InvalidDataException($"{property} must be a boolean.");
		return value.GetBoolean();
	}

	private static bool IsWindowsTarget(CyberTargetOptions target) =>
		target.Triple?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
		|| (target.Triple is null && OperatingSystem.IsWindows());

	private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
