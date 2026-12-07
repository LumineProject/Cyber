using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cyber.Compiler.Project;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Interop;

public sealed record ClangHeaderImportResult(
	string GeneratedPath,
	string SourceText,
	IReadOnlyList<string> Warnings);

/// <summary>
/// Imports C/C++ declarations through Clang rather than trying to parse headers
/// with the Cyber parser. Clang remains the authority for preprocessing,
/// typedef desugaring and the target ABI; this class only projects the resulting
/// declarations into Cyber's native ABI surface.
/// </summary>
public static class ClangHeaderImporter {
	private static readonly HashSet<string> CyberKeywords = new(StringComparer.Ordinal) {
		"fn", "var", "let", "const", "type", "struct", "union", "class", "ref", "interface", "impl", "enum",
		"new", "delete", "finally", "using", "defer", "if", "else", "while", "do", "for", "in", "loop",
		"match", "return", "break", "continue", "try", "catch", "throw", "throws", "throwable", "true",
		"false", "null", "pub", "priv", "prot", "intern", "export", "import", "from", "as",
		"is", "virtual", "override", "abstract", "sealed", "static", "readonly", "out", "move", "unsafe",
		"asm", "async", "await", "pure", "lazy", "extern", "where", "when", "pin", "prop", "oper",
		"delegate", "event", "yield", "typeof", "get", "set"
	};

	private sealed record NodeInfo(JsonElement Node, string? File);

	public static bool IsHeaderPath(string importPath) {
		var clean = importPath.Split('?', '#')[0];
		var extension = Path.GetExtension(clean).ToLowerInvariant();
		return extension is ".h" or ".hh" or ".hpp" or ".hxx" or ".h++" or ".inc";
	}

	public static ClangHeaderImportResult Import(
		CyberProject project,
		string importerPath,
		string importPath,
		IReadOnlyList<string> selectors,
		CancellationToken cancellationToken = default) {
		if (!project.Target.IsNativeLlvm)
			throw new InvalidDataException("C/C++ header imports require target runtime=native and backend=llvm.");

		var warnings = new List<string>();
		var resolvedHeader = ResolveHeader(project, importerPath, importPath);
		var language = HeaderLanguage(project, resolvedHeader ?? importPath);
		var tool = language == "c++"
			? project.CInterop.ClangCppTool ?? Environment.GetEnvironmentVariable("CYBER_CXX_TOOL") ?? "clang++"
			: project.CInterop.ClangTool ?? project.Target.LlvmTool ?? Environment.GetEnvironmentVariable("CYBER_LLVM_TOOL") ?? "clang";

		Directory.CreateDirectory(Path.Combine(project.IntermediateDirectory, "cinterop"));
		var toolIdentity = CyberToolIdentity.Get(tool);
		var dependencyFingerprint = resolvedHeader is null ? string.Empty : ComputeDependencyFingerprint(project, tool,
			language, resolvedHeader, cancellationToken);
		var keyInput = new StringBuilder()
			.Append("cyber-cinterop-v7|").Append(toolIdentity).Append('|')
			.Append(importPath).Append('|').Append(resolvedHeader).Append('|').Append(language).Append('|')
			.Append(project.Target.Triple).Append('|').Append(project.Target.Cpu).Append('|').Append(project.Target.Features).Append('|')
			.Append(string.Join(';', selectors)).Append('|').Append(string.Join(';',
				project.CInterop.IncludePaths)).Append('|')
			.Append(string.Join(';', project.CInterop.Defines)).Append('|').Append(string.Join(';',
				project.CInterop.Arguments)).Append('|')
			.Append(project.CInterop.Wrappers.Enabled).Append('|')
			.Append(string.Join(';', project.CInterop.Wrappers.Variants)).Append('|')
			.Append(string.Join(';', project.CInterop.Wrappers.ExcludeFunctions)).Append('|')
			.Append(string.Join(';', project.CInterop.Wrappers.PointerOnlyFunctions));
		if (resolvedHeader is not null && File.Exists(resolvedHeader))
			keyInput.Append('|').Append(dependencyFingerprint);
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput.ToString())))[..20].ToLowerInvariant();
		// Keep a deterministic synthetic .cyber path for diagnostics/debug info,
		// but do not materialize the generated binding as a real source file.
		// The IDE exposes the projection through a virtual cyberinterop: document.
		var generatedPath = Path.Combine(project.IntermediateDirectory, "cinterop", $"virtual-header-{key}.cyber");
		var cachePath = Path.Combine(project.IntermediateDirectory, "cinterop", $"header-{key}.cibind.json");
		if (File.Exists(cachePath)) {
			try {
				using var cache = JsonDocument.Parse(File.ReadAllText(cachePath));
				var cachedSource = cache.RootElement.GetProperty("source").GetString();
				if (!string.IsNullOrEmpty(cachedSource)) {
					if (cache.RootElement.TryGetProperty("warnings", out var cachedWarnings) &&
						cachedWarnings.ValueKind == JsonValueKind.Array)
						foreach (var warning in cachedWarnings.EnumerateArray())
							if (warning.GetString() is { Length: > 0 } text) warnings.Add(text);
					return new ClangHeaderImportResult(generatedPath, cachedSource, warnings);
				}
			} catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException) {
				// Corrupt/stale cache is disposable. Regenerate it from Clang.
				try { File.Delete(cachePath); } catch { /* best effort */ }
			}
		}

		var translationUnit = resolvedHeader;
		string? temporarySource = null;
		if (translationUnit is null) {
			var extension = language == "c++" ? ".cpp" : ".c";
			temporarySource = Path.Combine(project.IntermediateDirectory, "cinterop", $"include-{key}{extension}");
			var includeName = importPath.Replace('\\', '/');
			File.WriteAllText(temporarySource, $"#include <{includeName}>\n");
			translationUnit = temporarySource;
		}

		var args = BuildClangArguments(project, language, astDump: true);
		args.Add(translationUnit);
		var (exitCode, stdout, stderr) = Run(tool, args, project.ProjectDirectory, cancellationToken);
		if (exitCode != 0) {
			var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
			throw new InvalidDataException(
				$"Clang could not import C/C++ header '{importPath}'. {detail.Trim()}");
		}
		if (string.IsNullOrWhiteSpace(stdout))
			throw new InvalidDataException($"Clang returned an empty AST for header '{importPath}'.");

		using var document = JsonDocument.Parse(stdout);
		var source = GenerateCyberSource(project, importPath, resolvedHeader, selectors,
			document.RootElement, warnings);
		try {
			WriteCacheAtomically(cachePath, JsonSerializer.Serialize(new { source, warnings,
				header = resolvedHeader ?? importPath }));
		} catch (IOException) {
			// Cache writes are an optimization only; compilation must not depend on them.
		}
		if (temporarySource is not null) {
			try { File.Delete(temporarySource); } catch { /* cache cleanup is best-effort */ }
		}
		return new ClangHeaderImportResult(generatedPath, source, warnings);
	}

	private static List<string> BuildClangArguments(CyberProject project, string language, bool astDump) {
		var args = new List<string>();
		if (!string.IsNullOrWhiteSpace(project.Target.Triple)) {
			args.Add("-target");
			args.Add(project.Target.Triple!);
		}
		if (!string.IsNullOrWhiteSpace(project.Target.Cpu)) {
			args.Add("-mcpu=" + project.Target.Cpu);
		}
		args.Add("-x");
		args.Add(language == "c++" ? "c++" : "c");
		args.Add("-std=" + (language == "c++" ? project.CInterop.CppStandard : project.CInterop.CStandard));
		args.Add("-fsyntax-only");
		args.Add("-Wno-everything");
		if (astDump) {
			args.Add("-Xclang");
			args.Add("-ast-dump=json");
		}
		foreach (var includePath in EffectiveIncludePaths(project)) {
			args.Add("-I");
			args.Add(includePath);
		}
		foreach (var define in project.CInterop.Defines)
			args.Add("-D" + define);
		args.AddRange(project.CInterop.Arguments);
		return args;
	}

	private static IEnumerable<string> EffectiveIncludePaths(CyberProject project) {
		var seen = new HashSet<string>(CyberPath.Comparer);
		foreach (var path in project.CInterop.IncludePaths) {
			if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path) && seen.Add(Path.GetFullPath(path)))
				yield return Path.GetFullPath(path);
		}
		var vulkanSdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
		if (!string.IsNullOrWhiteSpace(vulkanSdk)) {
			var include = Path.Combine(vulkanSdk, "Include");
			if (Directory.Exists(include) && seen.Add(Path.GetFullPath(include)))
				yield return Path.GetFullPath(include);
		}
	}

	private static string? ResolveHeader(CyberProject project, string importerPath, string importPath) {
		if (Path.IsPathRooted(importPath) && File.Exists(importPath))
			return Path.GetFullPath(importPath);

		var candidates = new List<string>();
		if (!importerPath.StartsWith("cylib://", StringComparison.Ordinal))
		{
			var importerDirectory = Path.GetDirectoryName(importerPath);
			if (!string.IsNullOrWhiteSpace(importerDirectory))
				candidates.Add(Path.Combine(importerDirectory, importPath));
		}
		candidates.Add(Path.Combine(project.ProjectDirectory, importPath));
		candidates.AddRange(EffectiveIncludePaths(project).Select(path => Path.Combine(path, importPath)));
		return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
	}

	private static string HeaderLanguage(CyberProject project, string path) {
		if (project.CInterop.HeaderLanguage is "c" or "c++")
			return project.CInterop.HeaderLanguage;
		var extension = Path.GetExtension(path).ToLowerInvariant();
		return extension is ".hh" or ".hpp" or ".hxx" or ".h++" ? "c++" : "c";
	}

	private static string GenerateCyberSource(
		CyberProject project,
		string importPath,
		string? resolvedHeader,
		IReadOnlyList<string> selectors,
		JsonElement root,
		List<string> warnings) {
		var top = new List<NodeInfo>();
		// Clang commonly writes the file only on the first declaration from a source file and
		// then omits it on following siblings. Track that source context in NodeInfo; do not
		// seed it with the main header because Clang's implicit builtin declarations precede
		// user code and must not be mistaken for declarations owned by the imported header.
		string? currentFile = null;
		if (root.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array) {
			foreach (var node in inner.EnumerateArray()) {
				var explicitFile = NodeFile(node);
				if (!string.IsNullOrWhiteSpace(explicitFile)) currentFile = explicitFile;
				top.Add(new NodeInfo(node, explicitFile ?? currentFile));
			}
		}

		var typedefs = new Dictionary<string, string>(StringComparer.Ordinal);
		var typedefFiles = new Dictionary<string, string?>(StringComparer.Ordinal);
		var typedefRecordIds = new Dictionary<string, string>(StringComparer.Ordinal);
		var records = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
		var recordsById = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
		var enums = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
		var functions = new Dictionary<string, List<NodeInfo>>(StringComparer.Ordinal);

		foreach (var info in top) {
			var node = info.Node;
			var kind = StringProperty(node, "kind");
			var name = StringProperty(node, "name");
			if (kind == "TypedefDecl" && !string.IsNullOrWhiteSpace(name)) {
				var type = TypeString(node);
				if (!string.IsNullOrWhiteSpace(type)) {
					typedefs[name!] = type!;
					typedefFiles[name!] = info.File;
				}
				var ownedTagId = FindOwnedTagDeclId(node);
				if (!string.IsNullOrWhiteSpace(ownedTagId)) typedefRecordIds[name!] = ownedTagId!;
				continue;
			}
			if (kind is "RecordDecl" or "CXXRecordDecl") {
				if (BoolProperty(node, "isImplicit")) continue;
				var id = StringProperty(node, "id");
				if (!string.IsNullOrWhiteSpace(id)) recordsById[id!] = info;
				if (string.IsNullOrWhiteSpace(name)) continue;
				if (!records.TryGetValue(name!, out var existing) || IsComplete(node) && !IsComplete(existing.Node))
					records[name!] = info;
				continue;
			}
			if (kind == "EnumDecl" && !string.IsNullOrWhiteSpace(name)) {
				enums[name!] = info;
				continue;
			}
			if (kind == "FunctionDecl" && !string.IsNullOrWhiteSpace(name)) {
				if (!functions.TryGetValue(name!, out var list)) functions[name!] = list = [];
				list.Add(info);
			}
		}

		// Clang represents `typedef struct { ... } Foo` as an unnamed RecordDecl
		// plus a TypedefDecl that owns that tag. Reattach the user-facing typedef
		// name so Cyber can expose Foo as an ordinary [Layout(.C)] aggregate.
		foreach (var (alias, recordId) in typedefRecordIds)
			if (!records.ContainsKey(alias) && recordsById.TryGetValue(recordId, out var record))
				records[alias] = record;

		var selectedTypes = new HashSet<string>(StringComparer.Ordinal);
		var selectedFunctions = new List<NodeInfo>();
		var exposedAliases = new HashSet<string>(StringComparer.Ordinal);
		var selectedSet = selectors.Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.Ordinal);

		if (selectedSet.Count != 0) {
			foreach (var selector in selectedSet) {
				if (records.ContainsKey(selector) || enums.ContainsKey(selector) || typedefs.ContainsKey(selector))
					AddTypeDependency(selector, typedefs, records, enums, selectedTypes, warnings);
				if (typedefs.ContainsKey(selector))
					exposedAliases.Add(selector);
				if (functions.TryGetValue(selector, out var overloads)) {
					if (overloads.Count > 1)
						warnings.Add($"C++ overload set '{selector}' contains {overloads.Count} functions; Cyber imports every ABI-distinct overload with a generated suffix.");
					selectedFunctions.AddRange(overloads);
					foreach (var fn in overloads)
						AddFunctionDependencies(fn.Node, typedefs, records, enums, selectedTypes, warnings);
				}
				if (!records.ContainsKey(selector) && !enums.ContainsKey(selector) && !typedefs.ContainsKey(selector) &&
					!functions.ContainsKey(selector))
					warnings.Add($"Header selector '{selector}' was not found as a C/C++ type or function. Function-like macros are not imported as functions.");
			}
		} else {
			var roots = ImportRoots(project, resolvedHeader);
			foreach (var (name, record) in records)
				if (IsUserDeclaration(record.File, roots)) AddTypeDependency(name, typedefs, records, enums,
					selectedTypes, warnings);
			foreach (var (name, @enum) in enums)
				if (IsUserDeclaration(@enum.File, roots)) AddTypeDependency(name, typedefs, records, enums,
					selectedTypes, warnings);
			foreach (var (name, file) in typedefFiles) {
				if (!IsUserDeclaration(file, roots)) continue;
				exposedAliases.Add(name);
				AddTypeDependency(name, typedefs, records, enums, selectedTypes, warnings);
			}
			foreach (var list in functions.Values) {
				foreach (var fn in list.Where(fn => IsUserDeclaration(fn.File, roots))) {
					selectedFunctions.Add(fn);
					AddFunctionDependencies(fn.Node, typedefs, records, enums, selectedTypes, warnings);
				}
			}
		}

		var sb = new StringBuilder();
		sb.AppendLine("// Generated by cyberc from a C/C++ header through Clang. DO NOT EDIT.");
		sb.Append("// source: ").AppendLine(resolvedHeader ?? importPath);
		sb.AppendLine("// ABI declarations below are native/LLVM-only.");
		sb.AppendLine();

		var emittedTypes = new HashSet<string>(StringComparer.Ordinal);
		foreach (var name in selectedTypes.OrderBy(n => n, StringComparer.Ordinal)) {
			var canonical = ResolveTypeAliasName(name, typedefs);
			var plain = StripElaborated(canonical);
			if (enums.TryGetValue(plain, out var enumInfo) || enums.TryGetValue(name, out enumInfo)) {
				var emittedName = CyberIdentifier(enums.ContainsKey(name) ? name : plain);
				if (emittedTypes.Add("enum:" + emittedName)) EmitEnum(project, sb, emittedName, enumInfo.Node, typedefs,
					warnings, enumInfo.File ?? resolvedHeader);
				continue;
			}
			if (records.TryGetValue(plain, out var recordInfo) || records.TryGetValue(name, out recordInfo)) {
				var emittedName = CyberIdentifier(records.ContainsKey(name) ? name : plain);
				if (emittedTypes.Add("record:" + emittedName)) EmitRecord(project, sb, emittedName, recordInfo.Node,
					typedefs, warnings, recordInfo.File ?? resolvedHeader);
			}
		}

		foreach (var alias in exposedAliases.OrderBy(n => n, StringComparer.Ordinal)) {
			if (!typedefs.TryGetValue(alias, out var target)) continue;
			if (IsRedundantTagTypedef(alias, target, records, enums)) continue;
			if (ContainsUnsupportedAbiType(target)) {
				warnings.Add($"Typedef '{alias}' uses an ABI type Cyber cannot represent exactly yet ('{target}') and was skipped.");
				continue;
			}
			var mapped = MapType(project, target, typedefs, warnings);
			if (mapped == CyberIdentifier(alias)) continue;
			sb.Append("type ").Append(CyberIdentifier(alias)).Append(" = ").Append(mapped).AppendLine(";");
		}
		if (exposedAliases.Count != 0) sb.AppendLine();

		var functionNameCounts = selectedFunctions
			.GroupBy(fn => StringProperty(fn.Node, "name") ?? string.Empty, StringComparer.Ordinal)
			.ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
		var functionOrdinal = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var fn in selectedFunctions.OrderBy(fn => StringProperty(fn.Node, "name"), StringComparer.Ordinal)) {
			EmitFunction(project, sb, fn.Node, typedefs, records, functionNameCounts, functionOrdinal, warnings,
				fn.File ?? resolvedHeader);
		}

		if (warnings.Count != 0) {
			sb.AppendLine();
			sb.AppendLine("// Import notes:");
			foreach (var warning in warnings.Distinct(StringComparer.Ordinal))
				sb.Append("// - ").AppendLine(warning.Replace("\r", " ").Replace("\n", " "));
		}
		return sb.ToString();
	}

	private static bool IsRedundantTagTypedef(
		string alias,
		string target,
		IReadOnlyDictionary<string, NodeInfo> records,
		IReadOnlyDictionary<string, NodeInfo> enums) {
        var normalized = Regex.Replace(target, @"\b(const|volatile|restrict|__restrict|__restrict__)\b", " ");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
		if (normalized.Contains('*') || normalized.Contains('&') || normalized.Contains('[') ||
			normalized.Contains('('))
			return false;
		var plain = StripElaborated(normalized);
		return string.Equals(plain, alias, StringComparison.Ordinal)
			&& (records.ContainsKey(alias) || enums.ContainsKey(alias));
	}

	private static string[] ImportRoots(CyberProject project, string? resolvedHeader) {
		var roots = new List<string> { Path.GetFullPath(project.ProjectDirectory) };
		roots.AddRange(EffectiveIncludePaths(project));
		if (!string.IsNullOrWhiteSpace(resolvedHeader)) {
			var directory = Path.GetDirectoryName(resolvedHeader);
			if (!string.IsNullOrWhiteSpace(directory)) roots.Add(Path.GetFullPath(directory));
		}
		return roots.Distinct(CyberPath.Comparer).ToArray();
	}

	private static bool IsUserDeclaration(string? file, IReadOnlyList<string> roots) {
		if (string.IsNullOrWhiteSpace(file)) return false;
		var full = Path.GetFullPath(file);
		return roots.Any(root => CyberPath.IsInside(root, full));
	}

	private static void AddFunctionDependencies(
		JsonElement function,
		IReadOnlyDictionary<string, string> typedefs,
		IReadOnlyDictionary<string, NodeInfo> records,
		IReadOnlyDictionary<string, NodeInfo> enums,
		HashSet<string> selectedTypes,
		List<string> warnings) {
		var functionType = TypeString(function);
		if (!string.IsNullOrWhiteSpace(functionType)) {
			var open = functionType!.IndexOf(" (", StringComparison.Ordinal);
			if (open > 0) AddTypeDependenciesFromQualType(functionType[..open], typedefs, records, enums,
				selectedTypes, warnings);
		}
		if (function.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array) {
			foreach (var child in inner.EnumerateArray())
				if (StringProperty(child, "kind") == "ParmVarDecl")
					AddTypeDependenciesFromQualType(TypeString(child) ?? "", typedefs, records, enums,
						selectedTypes, warnings);
		}
	}

	private static void AddTypeDependency(
		string name,
		IReadOnlyDictionary<string, string> typedefs,
		IReadOnlyDictionary<string, NodeInfo> records,
		IReadOnlyDictionary<string, NodeInfo> enums,
		HashSet<string> selectedTypes,
		List<string> warnings) {
		if (selectedTypes.Contains(name)) return;
		selectedTypes.Add(name);
		if (typedefs.TryGetValue(name, out var alias))
			AddTypeDependenciesFromQualType(alias, typedefs, records, enums, selectedTypes, warnings);
		var plain = StripElaborated(ResolveTypeAliasName(name, typedefs));
		if (records.TryGetValue(plain, out var record) && record.Node.TryGetProperty("inner", out var inner) &&
			inner.ValueKind == JsonValueKind.Array) {
			foreach (var field in inner.EnumerateArray()) {
				if (StringProperty(field, "kind") != "FieldDecl") continue;
				if (BoolProperty(field, "isBitfield")) {
					warnings.Add($"C bit-field '{plain}.{StringProperty(field, "name")}' is not representable by Cyber [Layout(.C)] yet; the aggregate is omitted.");
					continue;
				}
				AddTypeDependenciesFromQualType(TypeString(field) ?? "", typedefs, records, enums,
					selectedTypes, warnings);
			}
		}
		if (enums.ContainsKey(plain)) selectedTypes.Add(plain);
	}

	private static void AddTypeDependenciesFromQualType(
		string type,
		IReadOnlyDictionary<string, string> typedefs,
		IReadOnlyDictionary<string, NodeInfo> records,
		IReadOnlyDictionary<string, NodeInfo> enums,
		HashSet<string> selectedTypes,
		List<string> warnings) {
        foreach (Match match in Regex.Matches(type, @"\b[A-Za-z_]\w*\b"))
		{
			var token = match.Value;
			if (IsBuiltinCTypeToken(token)) continue;
			if (typedefs.ContainsKey(token) || records.ContainsKey(token) || enums.ContainsKey(token))
				AddTypeDependency(token, typedefs, records, enums, selectedTypes, warnings);
		}
	}

	private static void EmitRecord(CyberProject project, StringBuilder sb, string name, JsonElement node,
		IReadOnlyDictionary<string, string> typedefs, List<string> warnings, string? sourceFile) {
		EmitSourceLocationAttribute(sb, node, fallbackFile: sourceFile);
		var tag = StringProperty(node, "tagUsed") ?? "struct";
		var fields = new List<JsonElement>();
		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array)
			fields.AddRange(inner.EnumerateArray().Where(child => StringProperty(child, "kind") == "FieldDecl"));

		if (!IsComplete(node) || fields.Count == 0) {
			EmitOpaqueRecord(sb, name);
			return;
		}

		var unsupportedLayoutReason = UnsupportedRecordLayoutReason(node, fields);
		if (unsupportedLayoutReason is not null) {
			warnings.Add($"Aggregate '{name}' was emitted opaque: {unsupportedLayoutReason}.");
			EmitOpaqueRecord(sb, name);
			return;
		}

		foreach (var field in fields) {
			var fieldType = TypeString(field) ?? "void *";
			if (ContainsUnsupportedAbiType(fieldType)) {
				warnings.Add($"Aggregate '{name}' contains field '{StringProperty(field, "name") ?? "<anonymous>"}' with unsupported ABI type '{fieldType}' and was emitted opaque.");
				EmitOpaqueRecord(sb, name);
				return;
			}
		}

		sb.AppendLine("[Layout(.C)]");
		sb.Append(tag == "union" ? "union " : "struct ").Append(name).AppendLine(" {");
		var index = 0;
		foreach (var field in fields) {
			var fieldName = StringProperty(field, "name");
			if (string.IsNullOrWhiteSpace(fieldName)) fieldName = "__anonymous" + index;
			var mapped = MapType(project, TypeString(field) ?? "void *", typedefs, warnings);
			EmitSourceLocationAttribute(sb, field, "    ", sourceFile);
			sb.Append("    var ").Append(CyberIdentifier(fieldName!)).Append(": ").Append(mapped).AppendLine(";");
			index++;
		}
		sb.AppendLine("}");
		sb.AppendLine();
	}

	private static void EmitOpaqueRecord(StringBuilder sb, string name) {
		sb.AppendLine("[Opaque]");
		sb.Append("struct ").Append(name).AppendLine(" {");
		sb.AppendLine("}");
		sb.AppendLine();
	}

	private static string? UnsupportedRecordLayoutReason(JsonElement node, IReadOnlyList<JsonElement> fields) {
		if (fields.Any(field => BoolProperty(field, "isBitfield")))
			return "C/C++ bit-fields are not representable by Cyber [Layout(.C)] yet";
		if (fields.Any(field => string.IsNullOrWhiteSpace(StringProperty(field, "name"))))
			return "anonymous aggregate fields are not representable safely yet";

		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array) {
			foreach (var child in inner.EnumerateArray()) {
				var kind = StringProperty(child, "kind");
				if (kind is "PackedAttr" or "AlignedAttr" or "MaxFieldAlignmentAttr")
					return $"layout attribute {kind} requires explicit pack/alignment metadata";
			}
		}

		if (StringProperty(node, "kind") == "CXXRecordDecl") {
			if (node.TryGetProperty("bases", out var bases) && bases.ValueKind == JsonValueKind.Array &&
				bases.GetArrayLength() != 0)
				return "C++ inheritance is not projected into the Cyber C-layout model";
			if (node.TryGetProperty("definitionData", out var definition) &&
				definition.ValueKind == JsonValueKind.Object) {
				if (!BoolProperty(definition, "isStandardLayout"))
					return "C++ type is not standard-layout";
				if (!BoolProperty(definition, "isTriviallyCopyable"))
					return "C++ type is not trivially copyable";
			}
		}
		return null;
	}

	private static void EmitEnum(CyberProject project, StringBuilder sb, string name, JsonElement node,
		IReadOnlyDictionary<string, string> typedefs, List<string> warnings, string? sourceFile) {
		EmitSourceLocationAttribute(sb, node, fallbackFile: sourceFile);
		var underlying = EnumUnderlyingType(project, node, name, typedefs, warnings);
		sb.AppendLine("[Layout(.C)]");
		sb.Append("enum ").Append(name).Append(" : ").Append(underlying).AppendLine(" {");
		var values = new List<(string Name, string Value)>();
		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array) {
			long next = 0;
			foreach (var item in inner.EnumerateArray()) {
				if (StringProperty(item, "kind") != "EnumConstantDecl") continue;
				var variant = StringProperty(item, "name") ?? "Value" + values.Count;
				var explicitValue = FindIntegerValue(item);
				var value = explicitValue ?? next.ToString(System.Globalization.CultureInfo.InvariantCulture);
				if (long.TryParse(value, out var parsed)) next = parsed + 1;
				else next++;
				values.Add((CyberIdentifier(variant), value));
			}
		}
		for (var i = 0; i < values.Count; i++) {
			sb.Append("    ").Append(values[i].Name).Append(" = ").Append(values[i].Value);
			if (i + 1 < values.Count) sb.Append(',');
			sb.AppendLine();
		}
		sb.AppendLine("}");
		sb.AppendLine();
	}

	private static string EnumUnderlyingType(CyberProject project, JsonElement node, string enumName,
		IReadOnlyDictionary<string, string> typedefs, List<string> warnings) {
		if (node.TryGetProperty("fixedUnderlyingType", out var fixedType) &&
			fixedType.ValueKind == JsonValueKind.Object) {
			var fixedName = StringProperty(fixedType, "desugaredQualType") ?? StringProperty(fixedType, "qualType");
			if (!string.IsNullOrWhiteSpace(fixedName))
				return MapType(project, fixedName!, typedefs, warnings);
		}

		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array) {
			foreach (var constant in inner.EnumerateArray()) {
				if (StringProperty(constant, "kind") != "EnumConstantDecl") continue;
				var integer = FindEnumIntegerType(constant, enumName);
				if (!string.IsNullOrWhiteSpace(integer))
					return MapType(project, integer!, typedefs, warnings);
			}
		}
		return "i32";
	}

	private static string? FindEnumIntegerType(JsonElement node, string enumName) {
		var type = TypeString(node);
		if (!string.IsNullOrWhiteSpace(type)) {
            var clean = Regex.Replace(type!, @"\b(const|volatile)\b", " ");
            clean = Regex.Replace(clean, @"\s+", " ").Trim();
			if (!string.Equals(clean, enumName, StringComparison.Ordinal)
				&& clean is "char" or "signed char" or "unsigned char" or "short" or "short int" or "unsigned short" or "unsigned short int"
					or "int" or "signed int" or "unsigned int" or "long" or "long int" or "unsigned long" or "unsigned long int"
					or "long long" or "long long int" or "unsigned long long" or "unsigned long long int"
					or "int8_t" or "uint8_t" or "int16_t" or "uint16_t" or "int32_t" or "uint32_t" or "int64_t" or "uint64_t")
				return clean;
		}
		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array)
			foreach (var child in inner.EnumerateArray()) {
				var nested = FindEnumIntegerType(child, enumName);
				if (!string.IsNullOrWhiteSpace(nested)) return nested;
			}
		return null;
	}

	private static void EmitFunction(
		CyberProject project,
		StringBuilder sb,
		JsonElement node,
		IReadOnlyDictionary<string, string> typedefs,
		IReadOnlyDictionary<string, NodeInfo> records,
		Dictionary<string, int> nameCounts,
		Dictionary<string, int> ordinals,
		List<string> warnings,
		string? sourceFile) {
		var nativeName = StringProperty(node, "mangledName") ?? StringProperty(node, "name");
		var sourceName = StringProperty(node, "name") ?? "native_function";
		if (string.IsNullOrWhiteSpace(nativeName)) return;
		if (BoolProperty(node, "variadic")) {
			warnings.Add($"Variadic function '{sourceName}' was skipped because Cyber native varargs are not implemented yet.");
			return;
		}

		var cyberName = CyberIdentifier(sourceName);
		if (nameCounts.TryGetValue(sourceName, out var count) && count > 1) {
			var ordinal = ordinals.TryGetValue(sourceName, out var old) ? old + 1 : 1;
			ordinals[sourceName] = ordinal;
			cyberName += "__overload" + ordinal;
		}

		var functionType = TypeString(node) ?? "void ()";
		var open = functionType.IndexOf(" (", StringComparison.Ordinal);
		var returnC = open > 0 ? functionType[..open] : "void";
		if (ContainsUnsupportedAbiType(returnC)) {
			warnings.Add($"Function '{sourceName}' was skipped because return type '{returnC}' is not ABI-representable by Cyber yet.");
			return;
		}
		if (IsAggregateByValue(returnC, typedefs, records)) {
			warnings.Add($"Function '{sourceName}' was skipped because returning a C/C++ aggregate by value requires target ABI classification that Cyber native imports do not model yet. Use a pointer/out-parameter bridge.");
			return;
		}
		var returnType = MapType(project, returnC, typedefs, warnings, returnPosition: true);
		var parameters = new List<string>();
		var parameterInfos = new List<(string Name, string C, string Cyber, bool ConstCharPointer)>();
		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array) {
			var parameterIndex = 0;
			foreach (var child in inner.EnumerateArray()) {
				if (StringProperty(child, "kind") != "ParmVarDecl") continue;
				var parameterName = StringProperty(child, "name");
				if (string.IsNullOrWhiteSpace(parameterName)) parameterName = "arg" + parameterIndex;
				var parameterC = TypeString(child) ?? "void*";
				if (ContainsUnsupportedAbiType(parameterC)) {
					warnings.Add($"Function '{sourceName}' was skipped because parameter '{parameterName}' uses unsupported ABI type '{parameterC}'.");
					return;
				}
				if (IsAggregateByValue(parameterC, typedefs, records)) {
					warnings.Add($"Function '{sourceName}' was skipped because parameter '{parameterName}' passes a C/C++ aggregate by value. Use a pointer/reference bridge for an ABI-stable import.");
					return;
				}
				var parameterCyberName = CyberIdentifier(parameterName!);
				var mappedParameter = MapType(project, parameterC, typedefs, warnings);
				parameters.Add($"{parameterCyberName}: {mappedParameter}");
				parameterInfos.Add((parameterCyberName, parameterC, mappedParameter, IsConstCharPointer(parameterC)));
				parameterIndex++;
			}
		}
		EmitSourceLocationAttribute(sb, node, fallbackFile: sourceFile);
		var nativeParameterText = parameterInfos.Count == 0
			? "void"
			: string.Join(", ", parameterInfos.Select(parameter => $"{parameter.C} {parameter.Name}"));
		var nativeSignature = $"{returnC} {sourceName}({nativeParameterText})";
		sb.Append("[NativeSignature(\"").Append(EscapeString(nativeSignature)).AppendLine("\")]");
		sb.Append("[NativeImport(\"").Append(EscapeString(nativeName!)).AppendLine("\")]");
		sb.Append("extern fn ").Append(cyberName).Append('(').Append(string.Join(", ", parameters)).Append(')');
		if (returnType != "void") sb.Append(" -> ").Append(returnType);
		sb.AppendLine(";");
		EmitConvenienceWrappers(project, sb, node, sourceName, cyberName, returnType, parameterInfos, warnings,
			sourceFile);
		sb.AppendLine();
	}

	private static void EmitConvenienceWrappers(
		CyberProject project,
		StringBuilder sb,
		JsonElement sourceNode,
		string sourceName,
		string rawCyberName,
		string returnType,
		IReadOnlyList<(string Name, string C, string Cyber, bool ConstCharPointer)> parameters,
		List<string> warnings,
		string? sourceFile) {
		if (!parameters.Any(parameter => parameter.ConstCharPointer) ||
			!project.CInterop.Wrappers.Allows(sourceName)) return;

		// Cyber runtime strings are length-delimited. Their backing storage does not
		// promise a trailing NUL byte, so cptr(string) is a raw data view and cannot
		// safely implement a generic const char* convenience wrapper. Keep the raw
		// imported pointer contract: compile-time literals can be passed directly
		// ("text") or explicitly (c"text"). A future owned/pinned CString adapter
		// can re-enable runtime-string wrappers with a well-defined lifetime.
		warnings.Add($"Convenience wrappers for '{sourceName}' were not generated because const char* requires a NUL-terminated buffer while Cyber runtime strings are length-delimited. Pass a compile-time literal directly/c\"...\", or use an explicit CString adapter when runtime conversion is implemented.");
	}

	private static bool IsConstCharPointer(string type) {
        var normalized = Regex.Replace(type, @"\s+", " ").Trim();
        return Regex.IsMatch(normalized, @"^const\s+(?:signed\s+|unsigned\s+)?char\s*\*$")
            || Regex.IsMatch(normalized, @"^(?:signed\s+|unsigned\s+)?char\s+const\s*\*$");
	}

	private static bool ContainsUnsupportedAbiType(string type) {
        var normalized = Regex.Replace(type, @"\s+", " ").Trim();
        return Regex.IsMatch(normalized, @"(^|\s)long double($|\s|\*|&)")
			|| normalized.Contains("__int128", StringComparison.Ordinal)
			|| normalized.Contains("_Float16", StringComparison.Ordinal)
			|| normalized.Contains("__fp16", StringComparison.Ordinal)
			|| normalized.Contains(" vector_size(", StringComparison.Ordinal)
			|| normalized.Contains(" ext_vector_type(", StringComparison.Ordinal);
	}

	private static bool IsAggregateByValue(
		string type,
		IReadOnlyDictionary<string, string> typedefs,
		IReadOnlyDictionary<string, NodeInfo> records) {
        var normalized = Regex.Replace(type, @"\b(const|volatile|restrict|__restrict|__restrict__)\b", " ");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
		if (normalized.Contains('*') || normalized.Contains('&') || normalized.Contains('[')) return false;
		var clean = StripElaborated(normalized);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		while (typedefs.TryGetValue(clean, out var alias) && seen.Add(clean)) {
            var aliasNormalized = Regex.Replace(alias, @"\b(const|volatile|restrict|__restrict|__restrict__)\b", " ");
            aliasNormalized = Regex.Replace(aliasNormalized, @"\s+", " ").Trim();
			if (aliasNormalized.Contains('*') || aliasNormalized.Contains('&') ||
				aliasNormalized.Contains('[')) return false;
			if (aliasNormalized.StartsWith("struct ", StringComparison.Ordinal)
				|| aliasNormalized.StartsWith("union ", StringComparison.Ordinal)
				|| aliasNormalized.StartsWith("class ", StringComparison.Ordinal))
				return true;
			clean = StripElaborated(aliasNormalized);
		}
		if (IsBuiltinCTypeToken(clean)) return false;
		if (records.ContainsKey(clean)) return true;
		return normalized.StartsWith("struct ", StringComparison.Ordinal)
			|| normalized.StartsWith("union ", StringComparison.Ordinal)
			|| normalized.StartsWith("class ", StringComparison.Ordinal);
	}

	private static string MapType(CyberProject project, string original, IReadOnlyDictionary<string, string> typedefs,
		List<string> warnings, bool returnPosition = false, HashSet<string>? stack = null) {
        var type = Regex.Replace(original.Trim(), @"\b(const|volatile|restrict|__restrict|__restrict__|_Atomic)\b", " ");
        type = Regex.Replace(type, @"\s+", " ").Trim();
		stack ??= new HashSet<string>(StringComparer.Ordinal);

		// Function pointer typedef / direct function pointer.
        var functionPointer = Regex.Match(type, @"^(?<ret>.+?)\s*\(\s*\*[^)]*\)\s*\((?<args>.*)\)$");
		if (functionPointer.Success) {
			var ret = MapType(project, functionPointer.Groups["ret"].Value, typedefs, warnings,
				returnPosition: true, stack);
			var rawArgs = SplitCParameters(functionPointer.Groups["args"].Value);
			var args = rawArgs.Count == 1 && rawArgs[0].Trim() == "void"
				? Array.Empty<string>()
				: rawArgs.Select(arg => MapType(project, arg, typedefs, warnings, stack: stack)).ToArray();
			return $"fn*({string.Join(", ", args)}) -> {ret}";
		}

		var arrayDimensions = new List<string>();
		while (true) {
            var array = Regex.Match(type, @"\[\s*(\d+)\s*\]\s*$");
			if (!array.Success) break;
			arrayDimensions.Insert(0, array.Groups[1].Value);
			type = type[..array.Index].TrimEnd();
		}

		var pointerDepth = 0;
		while (type.EndsWith('*')) {
			pointerDepth++;
			type = type[..^1].TrimEnd();
		}
		while (type.EndsWith('&')) {
			pointerDepth++;
			type = type[..^1].TrimEnd();
		}

		var cleanName = StripElaborated(type);
		string mapped;
		if (typedefs.TryGetValue(cleanName, out var alias) && stack.Add(cleanName)) {
			mapped = MapType(project, alias, typedefs, warnings, returnPosition, stack);
			stack.Remove(cleanName);
		} else {
			mapped = MapBuiltinOrNamed(project, cleanName);
		}

		if (pointerDepth != 0) {
			// A typedef may already have resolved to a function pointer.
			if (mapped.StartsWith("fn*(", StringComparison.Ordinal)) {
				if (pointerDepth > 0)
					warnings.Add($"Pointer-to-function-pointer type '{original}' was flattened to void* because nested fn* pointers are not modeled yet.");
				mapped = "void*?";
			} else {
				mapped = mapped.TrimEnd('?') + new string('*', pointerDepth) + "?";
			}
		}
		foreach (var dimension in arrayDimensions)
			mapped = mapped.TrimEnd('?') + $"[{dimension}]";
		if (returnPosition && mapped == "void?") return "void";
		return mapped;
	}

	private static string MapBuiltinOrNamed(CyberProject project, string type) => type switch {
		"void" => "void",
		// Cyber does not expose a parallel c_* primitive family. Imported C/C++
		// scalars are normalized to ordinary Cyber fixed-width/code-unit types.
		"char" => "char8",
		"signed char" => "i8",
		"unsigned char" => "u8",
		"char8_t" => "char8",
		"char16_t" => "char16",
		"char32_t" => "char32",
		"short" or "short int" or "signed short" or "signed short int" => "i16",
		"unsigned short" or "unsigned short int" => "u16",
		"int" or "signed" or "signed int" => "i32",
		"unsigned" or "unsigned int" => "u32",
		"long" or "long int" or "signed long" or "signed long int" => CLongCyberType(project, signed: true),
		"unsigned long" or "unsigned long int" => CLongCyberType(project, signed: false),
		"long long" or "long long int" or "signed long long" or "signed long long int" => "i64",
		"unsigned long long" or "unsigned long long int" => "u64",
		"float" => "f32",
		"double" => "f64",
		"long double" => "__unsupported_long_double",
		// Keep the ABI byte-sized until native import attributes grow explicit
		// C _Bool zero-extension/signature metadata.
		"_Bool" or "bool" => "u8",
		"size_t" => "usize",
		"ssize_t" => "isize",
		"int8_t" => "i8",
		"uint8_t" => "u8",
		"int16_t" => "i16",
		"uint16_t" => "u16",
		"int32_t" => "i32",
		"uint32_t" => "u32",
		"int64_t" => "i64",
		"uint64_t" => "u64",
		"intptr_t" => "isize",
		"uintptr_t" => "usize",
		"ptrdiff_t" => "isize",
		"wchar_t" => CWideCharCyberType(project),
		_ => CyberIdentifier(type)
	};

	private static string CLongCyberType(CyberProject project, bool signed) {
		var target = CyberTargetDataModel.Resolve(project.Target);
		var bits = target.UsesWindowsAbi ? 32 : target.PointerBits;
		return bits == 32 ? (signed ? "i32" : "u32") : (signed ? "i64" : "u64");
	}

	private static string CWideCharCyberType(CyberProject project) {
		return CyberTargetDataModel.Resolve(project.Target).UsesWindowsAbi ? "char16" : "char32";
	}

	private static string ResolveTypeAliasName(string name, IReadOnlyDictionary<string, string> typedefs) {
		var current = name;
		var seen = new HashSet<string>(StringComparer.Ordinal);
		while (typedefs.TryGetValue(current, out var next) && seen.Add(current)) {
            var stripped = StripElaborated(Regex.Replace(next, @"\b(const|volatile|restrict)\b", " ").Trim());
			stripped = stripped.TrimEnd('*', '&', ' ');
			if (stripped.Contains(' ') && !typedefs.ContainsKey(stripped)) return next;
			current = stripped;
		}
		return current;
	}

	private static string StripElaborated(string value) {
		value = value.Trim();
		foreach (var prefix in new[] { "struct ", "union ", "enum ", "class " })
			if (value.StartsWith(prefix, StringComparison.Ordinal)) return value[prefix.Length..].Trim();
		return value;
	}

	private static bool IsBuiltinCTypeToken(string token) => token is
		"void" or "char" or "signed" or "unsigned" or "short" or "int" or "long" or "float" or "double" or
		"const" or "volatile" or "restrict" or "struct" or "union" or "enum" or "class" or "bool" or "_Bool" or
		"size_t" or "ssize_t" or "intptr_t" or "uintptr_t" or "ptrdiff_t" or "wchar_t" or
		"int8_t" or "uint8_t" or "int16_t" or "uint16_t" or "int32_t" or "uint32_t" or "int64_t" or "uint64_t";

	private static List<string> SplitCParameters(string text) {
		var result = new List<string>();
		var start = 0;
		var depth = 0;
		for (var i = 0; i < text.Length; i++) {
			if (text[i] == '(') depth++;
			else if (text[i] == ')') depth--;
			else if (text[i] == ',' && depth == 0) {
				result.Add(text[start..i].Trim());
				start = i + 1;
			}
		}
		var tail = text[start..].Trim();
		if (tail.Length != 0) result.Add(tail);
		return result;
	}

	private static string? FindOwnedTagDeclId(JsonElement node) {
		if (node.ValueKind != JsonValueKind.Object) return null;
		if (node.TryGetProperty("ownedTagDecl", out var owned) && owned.ValueKind == JsonValueKind.Object) {
			var id = StringProperty(owned, "id");
			if (!string.IsNullOrWhiteSpace(id)) return id;
		}
		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array)
			foreach (var child in inner.EnumerateArray()) {
				var id = FindOwnedTagDeclId(child);
				if (!string.IsNullOrWhiteSpace(id)) return id;
			}
		return null;
	}

	private static void EmitSourceLocationAttribute(StringBuilder sb, JsonElement node, string indent = "",
		string? fallbackFile = null) {
		var file = NodeFile(node) ?? fallbackFile;
		if (string.IsNullOrWhiteSpace(file)) return;
		var (line, column) = NodeLineColumn(node);
		sb.Append(indent).Append("[SourceLocation(\"").Append(EscapeString(Path.GetFullPath(file!))).Append("\", ")
			.Append(line).Append(", ").Append(column).AppendLine(")]");
	}

	private static (int Line, int Column) NodeLineColumn(JsonElement node) {
		if (!node.TryGetProperty("loc", out var loc) || loc.ValueKind != JsonValueKind.Object) return (1, 1);
		return LocationLineColumn(loc);
	}

	private static (int Line, int Column) LocationLineColumn(JsonElement location) {
		if (location.TryGetProperty("line", out var lineElement) && lineElement.TryGetInt32(out var line)) {
			var column = location.TryGetProperty("col", out var colElement) &&
				colElement.TryGetInt32(out var col) ? col : 1;
			return (Math.Max(1, line), Math.Max(1, column));
		}
		foreach (var childName in new[] { "spellingLoc", "expansionLoc" })
			if (location.TryGetProperty(childName, out var child) && child.ValueKind == JsonValueKind.Object) {
				var nested = LocationLineColumn(child);
				if (nested.Line > 0) return nested;
			}
		return (1, 1);
	}

	private static string? NodeFile(JsonElement node) {
		if (!node.TryGetProperty("loc", out var loc) || loc.ValueKind != JsonValueKind.Object) return null;
		return LocationFile(loc);
	}

	private static string? LocationFile(JsonElement location) {
		if (location.TryGetProperty("file", out var file) &&
			file.ValueKind == JsonValueKind.String) return file.GetString();
		foreach (var childName in new[] { "spellingLoc", "expansionLoc" })
			if (location.TryGetProperty(childName, out var child) && child.ValueKind == JsonValueKind.Object) {
				var nested = LocationFile(child);
				if (!string.IsNullOrWhiteSpace(nested)) return nested;
			}
		return null;
	}

	private static string? TypeString(JsonElement node) {
		if (!node.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Object) return null;
		if (type.TryGetProperty("qualType", out var qual) &&
			qual.ValueKind == JsonValueKind.String) return qual.GetString();
		return null;
	}

	private static bool IsComplete(JsonElement node) => BoolProperty(node, "completeDefinition")
		|| (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array &&
			inner.GetArrayLength() != 0);

	private static string? FindIntegerValue(JsonElement node) {
		if (node.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
			return value.GetString();
		if (node.TryGetProperty("inner", out var inner) && inner.ValueKind == JsonValueKind.Array)
			foreach (var child in inner.EnumerateArray()) {
				var nested = FindIntegerValue(child);
				if (nested is not null) return nested;
			}
		return null;
	}

	private static string? StringProperty(JsonElement node, string name) =>
		node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
			value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	private static bool BoolProperty(JsonElement node, string name) =>
		node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
			value.ValueKind == JsonValueKind.True;

	private static string CyberIdentifier(string value) {
		if (string.IsNullOrWhiteSpace(value)) return "__unnamed";
		var sb = new StringBuilder(value.Length + 2);
		for (var i = 0; i < value.Length; i++) {
			var ch = value[i];
			if ((i == 0 && (char.IsLetter(ch) || ch == '_')) || (i > 0 && (char.IsLetterOrDigit(ch) || ch == '_')))
				sb.Append(ch);
			else
				sb.Append('_');
		}
		var result = sb.ToString();
		if (result.Length == 0 || char.IsDigit(result[0])) result = "_" + result;
		if (CyberKeywords.Contains(result)) result += "_";
		return result;
	}

	private static string EscapeString(string value) => value.Replace("\\", "\\\\",
		StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

	private static (int ExitCode, string StandardOutput, string StandardError) Run(string tool,
		IReadOnlyList<string> arguments, string cwd, CancellationToken cancellationToken = default) {
		try {
			var result = CyberProcessRunner.Run(tool, arguments, cwd, TimeSpan.FromMinutes(2),
				cancellationToken: cancellationToken);
			if (result.TimedOut)
				throw new InvalidDataException($"Clang tool '{tool}' timed out after 2 minutes.");
			return (result.ExitCode, result.StandardOutput, result.StandardError);
		} catch (System.ComponentModel.Win32Exception ex) {
			throw new InvalidDataException($"Clang tool '{tool}' was not found. Configure cInterop.clang/cInterop.clangCpp or add Clang to PATH. {ex.Message}", ex);
		}
	}

	private static string ComputeDependencyFingerprint(CyberProject project, string tool, string language,
		string translationUnit, CancellationToken cancellationToken) {
		var args = BuildClangArguments(project, language, astDump: false);
		args.Remove("-fsyntax-only");
		args.Remove("-Wno-everything");
		args.Add("-M");
		args.Add(translationUnit);
		var (exitCode, stdout, _) = Run(tool, args, project.ProjectDirectory, cancellationToken);
		if (exitCode != 0) return HashFile(translationUnit);

		var normalized = stdout.Replace("\\\r\n", " ", StringComparison.Ordinal).Replace("\\\n", " ",
			StringComparison.Ordinal);
		var colon = normalized.IndexOf(':');
		if (colon >= 0) normalized = normalized[(colon + 1)..];
		var files = SplitMakeDependencies(normalized)
			.Select(path => Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(project.ProjectDirectory, path)))
			.Where(File.Exists)
			.Distinct(CyberPath.Comparer)
			.OrderBy(path => path, CyberPath.Comparer)
			.ToArray();
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		foreach (var file in files) {
			var pathBytes = Encoding.UTF8.GetBytes(file);
			hash.AppendData(pathBytes);
			hash.AppendData([0]);
			using var stream = File.OpenRead(file);
			var buffer = new byte[64 * 1024];
			int read;
			while ((read = stream.Read(buffer, 0, buffer.Length)) != 0) hash.AppendData(buffer, 0, read);
			hash.AppendData([0]);
		}
		return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
	}

	private static IEnumerable<string> SplitMakeDependencies(string text) {
		var token = new StringBuilder();
		var escaped = false;
		foreach (var ch in text) {
			if (escaped) {
				token.Append(ch);
				escaped = false;
			} else if (ch == '\\') escaped = true;
			else if (char.IsWhiteSpace(ch)) {
				if (token.Length != 0) {
					yield return token.ToString();
					token.Clear();
				}
			} else token.Append(ch);
		}
		if (token.Length != 0) yield return token.ToString();
	}

	private static string HashFile(string path) {
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
	}

	private static void WriteCacheAtomically(string path, string content) {
		var temporary = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
		File.WriteAllText(temporary, content, new UTF8Encoding(false));
		File.Move(temporary, path, overwrite: true);
	}

}
