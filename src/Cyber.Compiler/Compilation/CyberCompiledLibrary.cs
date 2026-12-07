using System.Globalization;
using Cyber.Compiler.Infrastructure;
using System.Text;
using Lumine;

namespace Cyber.Compiler.Compilation;

public sealed record CyberLibraryManifest(
	string Format,
	int FormatVersion,
	string Module,
	string Version,
	string Description,
	string ImplementationKind,
	string RuntimeFramework = "Lumine.Runtime",
	string MinimumRuntimeVersion = CyberToolchainInfo.MinimumLumineRuntimeVersion,
	string? MaximumRuntimeVersionExclusive = null);

public sealed record CyberLibraryDependency(
	string Module,
	string MinimumVersion = "0.0.0",
	string? MaximumVersionExclusive = null,
	bool Optional = false);

public sealed record CyberLibraryParameter(string Name, string Type);
public sealed record CyberLibraryField(string Name, string Type, string Visibility = "pub", bool IsStatic = false,
	bool IsConst = false);
public sealed record CyberLibraryVariantField(string Name, string Type);
public sealed record CyberLibraryVariant(string Name, IReadOnlyList<CyberLibraryVariantField> Fields);
public sealed record CyberLibraryFunction(
	string Name,
	string ReturnType,
	IReadOnlyList<CyberLibraryParameter> Parameters,
	string Visibility = "pub",
	bool IsStatic = false,
	bool IsPure = false,
	string? RuntimeImport = null,
	string? Throws = null,
	bool Throwable = false,
	string ImplementationKind = "metadata");

public sealed record CyberLibraryType(
	string Kind,
	string Name,
	IReadOnlyList<string> TypeParameters,
	IReadOnlyList<CyberLibraryField> Fields,
	IReadOnlyList<CyberLibraryFunction> Functions,
	IReadOnlyList<CyberLibraryVariant> Variants,
	string Visibility = "pub");

public sealed record CyberLibrarySymbols(IReadOnlyList<CyberLibraryType> Types,
	IReadOnlyList<CyberLibraryFunction> Functions);

// CYLIB v1 stores aliases in a canonical symbol record: Kind="alias" and
// one private synthetic field carries the target type. RenderInterface hides that
// storage detail and reconstructs normal `type Name = Target;` Cyber syntax.
internal static class CyberLibrarySymbolConventions {
	internal const string TypeAliasKind = "alias";
	internal const string TypeAliasTargetFieldName = "__cyber_alias_target";

	internal static bool IsTypeAlias(CyberLibraryType type) =>
		string.Equals(type.Kind, TypeAliasKind, StringComparison.Ordinal);

	internal static string GetTypeAliasTarget(CyberLibraryType type) {
		if (!IsTypeAlias(type))
			throw new InvalidOperationException($"CYLIB symbol '{type.Name}' is not a type alias.");
		var target = type.Fields.SingleOrDefault(field =>
			string.Equals(field.Name, TypeAliasTargetFieldName, StringComparison.Ordinal));
		if (target is null || string.IsNullOrWhiteSpace(target.Type))
			throw new InvalidDataException($"CYLIB type alias '{type.Name}' has no target type metadata.");
		return target.Type;
	}
}

public sealed record CyberNativePayload(string TargetTriple, string Format, string? EntryPoint, byte[] Data);

public sealed record CyberLibraryLoadOptions(
	string RuntimeFramework,
	Version RuntimeVersion,
	bool AllowDeprecatedIrOpcodes = false) {
	public static CyberLibraryLoadOptions Current { get; } = new(
		LumineRuntimeInfo.FrameworkName,
		LumineRuntimeInfo.Version,
		AllowDeprecatedIrOpcodes: false);
}

public sealed class CyberCompiledLibrary {
	private readonly CyberLibraryBinaryDocument _document;
	private CyberLowModuleCache? _portableIr;
	private IReadOnlyList<CyberNativePayload>? _nativePayloads;
	private CyberLibraryDebugInfo? _debugInfo;
	private bool _debugInfoResolved;

	internal CyberCompiledLibrary(CyberLibraryBinaryDocument document) {
		_document = document;
		Path = document.Path;
		Manifest = document.Manifest;
		Symbols = document.Symbols;
		Dependencies = document.Dependencies;
	}

	public string Path { get; }
	public CyberLibraryManifest Manifest { get; }
	public CyberLibrarySymbols Symbols { get; }
	public IReadOnlyList<CyberLibraryDependency> Dependencies { get; }
	public string VirtualPath => $"cylib://{Manifest.Module}";
	public IReadOnlyCollection<string> Sections => _document.Sections;
	public bool HasPortableIr => _document.HasSection(CyberLibraryBinaryFormat.IrSection);
	public bool HasEmbeddedSource => _document.HasSection(CyberLibraryBinaryFormat.SourceSection);
	public bool HasNativePayloads => _document.HasSection(CyberLibraryBinaryFormat.NativeSection);
	public bool HasEmbeddedDebugInfo => _document.HasSection(CyberLibraryBinaryFormat.DebugSection);
	public string DebugSidecarPath => System.IO.Path.ChangeExtension(Path, ".cydbg");
	public bool HasDebugSidecar => File.Exists(DebugSidecarPath);

	public static CyberCompiledLibrary Load(string path, CyberLibraryLoadOptions? options = null) {
		var document = CyberLibraryBinaryFormat.Open(path);
		ValidateRuntimeCompatibility(document.Manifest, options ?? CyberLibraryLoadOptions.Current, path);
		return new CyberCompiledLibrary(document);
	}


	public string? LoadEmbeddedSource() {
		if (!HasEmbeddedSource) return null;
		// Source syntax in CYLIB is part of the library payload, not the current parser surface.
		// Rewrite legacy access tokens here so old binaries remain consumable without keeping
		// public/private/protected/internal as source-language aliases.
		return CyberLibraryBinaryFormat.ReadEmbeddedSource(_document);
	}

	public Cyber.Compiler.Lowering.CyberLowModule? LoadPortableIr(CyberLibraryLoadOptions? options = null) {
		if (!HasPortableIr) return null;
		var resolvedOptions = options ?? CyberLibraryLoadOptions.Current;
		_portableIr ??= new CyberLowModuleCache(
			CyberLibraryBinaryFormat.ReadPortableIr(_document, resolvedOptions.AllowDeprecatedIrOpcodes));
		return _portableIr.Module;
	}

	public CyberLibraryDebugInfo? LoadDebugInfo(CyberLibraryLoadOptions? options = null) {
		if (_debugInfoResolved) return _debugInfo;
		_debugInfoResolved = true;
		var portableIr = LoadPortableIr(options);
		if (portableIr is null) return null;
		if (HasEmbeddedDebugInfo)
			return _debugInfo = CyberLibraryBinaryFormat.ReadEmbeddedDebugInfo(_document, portableIr);
		if (HasDebugSidecar)
			return _debugInfo = CyberLibraryDebugCodec.ReadSidecar(DebugSidecarPath, portableIr, Path);
		return null;
	}

	public IReadOnlyList<CyberNativePayload> LoadNativePayloads() {
		if (!HasNativePayloads) return Array.Empty<CyberNativePayload>();
		return _nativePayloads ??= CyberLibraryBinaryFormat.ReadNativePayloads(_document);
	}

	public CyberNativePayload SelectNativePayload(string targetTriple, string? format = null) {
		if (string.IsNullOrWhiteSpace(targetTriple))
			throw new ArgumentException("Target triple cannot be empty.", nameof(targetTriple));
		var candidates = LoadNativePayloads()
			.Where(payload => string.Equals(payload.TargetTriple, targetTriple, StringComparison.OrdinalIgnoreCase)
				&& (format is null || string.Equals(payload.Format, format, StringComparison.OrdinalIgnoreCase)))
			.ToArray();
		if (candidates.Length == 0)
			throw new InvalidDataException(
				$"CYLIB '{Manifest.Module}' has no native payload for target '{targetTriple}'{(format is null ? string.Empty : $" with format '{format}'")}.");
		if (candidates.Length > 1)
			throw new InvalidDataException(
				$"CYLIB '{Manifest.Module}' has multiple native payloads for target '{targetTriple}'. Specify the payload format explicitly.");
		return candidates[0];
	}

	public string RenderInterface(bool includeImplementationNotes = false) {
		var sb = new StringBuilder();
		sb.AppendLine(CultureInfo.InvariantCulture, $"// Decompiled interface: {Manifest.Module} {Manifest.Version}");
		sb.AppendLine(CultureInfo.InvariantCulture, $"// CYLIB v{Manifest.FormatVersion}; implementation: {Manifest.ImplementationKind}");
		sb.AppendLine();

		foreach (var type in Symbols.Types) {
			if (CyberLibrarySymbolConventions.IsTypeAlias(type)) {
				var aliasVisibility = NormalizeVisibility(type.Visibility);
				if (!string.Equals(aliasVisibility, "pub", StringComparison.Ordinal))
					sb.Append(aliasVisibility).Append(' ');
				sb.Append("type ").Append(type.Name).Append(" = ")
					.Append(CyberLibrarySymbolConventions.GetTypeAliasTarget(type))
					.AppendLine(";");
				sb.AppendLine();
				continue;
			}

			var typeParams = type.TypeParameters.Count == 0 ? "" : $"<{string.Join(", ", type.TypeParameters)}>";
			var typeVisibility = NormalizeVisibility(type.Visibility);
			if (!string.Equals(typeVisibility, "pub", StringComparison.Ordinal))
				sb.Append(typeVisibility).Append(' ');
			sb.Append(type.Kind).Append(' ').Append(type.Name).Append(typeParams).AppendLine(" {");
			foreach (var variant in type.Variants) {
				sb.Append("    ").Append(variant.Name);
				if (variant.Fields.Count != 0)
					sb.Append('(').Append(string.Join(", ", variant.Fields.Select(f => $"{f.Name}: {f.Type}"))).Append(')');
				sb.AppendLine(",");
			}
			foreach (var field in type.Fields) {
				sb.Append("    ").Append(NormalizeVisibility(field.Visibility)).Append(' ');
				if (field.IsStatic) sb.Append("static ");
				sb.Append(field.IsConst ? "const " : "var ").Append(field.Name).Append(": ").Append(field.Type).AppendLine(";");
			}
			foreach (var fn in type.Functions)
				RenderFunction(sb, fn, 1, includeImplementationNotes);
			sb.AppendLine("}");
			sb.AppendLine();
		}
		foreach (var fn in Symbols.Functions)
			RenderFunction(sb, fn, 0, includeImplementationNotes);
		return sb.ToString();
	}

	private static void RenderFunction(StringBuilder sb, CyberLibraryFunction fn, int indent, bool includeImplementationNotes) {
		var pad = new string(' ', indent * 4);
		var nativeImport = string.Equals(fn.ImplementationKind, "native", StringComparison.Ordinal)
			? fn.Name
			: fn.RuntimeImport?.StartsWith("native.c:", StringComparison.Ordinal) == true
				? fn.RuntimeImport["native.c:".Length..]
				: null;
		if (nativeImport is not null)
			sb.Append(pad).Append("[NativeImport(\"").Append(nativeImport.Replace("\"", "\\\"", StringComparison.Ordinal)).AppendLine("\")]");
		else if (fn.RuntimeImport is not null && string.Equals(fn.ImplementationKind, "intrinsic", StringComparison.Ordinal))
			sb.Append(pad).Append("[CompilerIntrinsic(\"").Append(fn.RuntimeImport.Replace("\"", "\\\"", StringComparison.Ordinal)).AppendLine("\")]");
		else if (fn.RuntimeImport is not null)
			sb.Append(pad).Append("[RuntimeImport(\"").Append(fn.RuntimeImport.Replace("\"", "\\\"", StringComparison.Ordinal)).AppendLine("\")]");
		sb.Append(pad).Append(NormalizeVisibility(fn.Visibility)).Append(' ');
		if (nativeImport is not null) sb.Append("extern ");
		if (fn.IsStatic) sb.Append("static ");
		if (fn.IsPure) sb.Append("pure ");
		sb.Append("fn ").Append(fn.Name).Append('(')
			.Append(string.Join(", ", fn.Parameters.Select(p => $"{p.Name}: {p.Type}")))
			.Append(") -> ").Append(fn.ReturnType);
		if (fn.Throws is not null) sb.Append(" throws ").Append(fn.Throws);
		else if (fn.Throwable) sb.Append(" throwable");
		sb.AppendLine(";");
		if (includeImplementationNotes) {
			var note = fn.ImplementationKind switch {
				"native" => "native implementation; body cannot be reconstructed",
				"runtime" when nativeImport is not null => $"native C binding: {nativeImport}",
				"runtime" => $"runtime binding: {fn.RuntimeImport ?? fn.Name}",
				"intrinsic" => $"compiler intrinsic: {fn.RuntimeImport ?? fn.Name}",
				"portable-source" => "portable Cyber source body stored in CYLIB CSRC",
				"portable-ir" => "portable CYLIB IR bytecode; source body is not shipped",
				_ => "metadata-only declaration"
			};
			sb.Append(pad).Append("// ").AppendLine(note);
		}
	}

	private static string NormalizeVisibility(string visibility) => visibility switch {
		"public" => "pub",
		"private" => "priv",
		"protected" => "prot",
		"internal" => "intern",
		_ => visibility
	};


	private static void ValidateRuntimeCompatibility(CyberLibraryManifest manifest, CyberLibraryLoadOptions options, string path) {
		if (string.Equals(manifest.RuntimeFramework, "Cyber.Native", StringComparison.Ordinal)) {
			if (!Version.TryParse(manifest.MinimumRuntimeVersion, out var nativeMinimum))
				throw new InvalidDataException($"Cyber native library '{path}' has invalid ABI/toolchain version '{manifest.MinimumRuntimeVersion}'.");
			var toolchain = typeof(CyberCompiledLibrary).Assembly.GetName().Version
				?? throw new InvalidDataException("Cannot determine Cyber toolchain version.");
			if (toolchain < nativeMinimum)
				throw new InvalidDataException($"Native CYLIB '{path}' requires Cyber toolchain >= {nativeMinimum}, current version is {toolchain}.");
			if (manifest.MaximumRuntimeVersionExclusive is { Length: > 0 } nativeMaxText) {
				if (!Version.TryParse(nativeMaxText, out var maximum))
					throw new InvalidDataException($"Native CYLIB '{path}' has invalid maximum toolchain version '{nativeMaxText}'.");
				if (toolchain >= maximum)
					throw new InvalidDataException($"Native CYLIB '{path}' requires Cyber toolchain < {maximum}, current version is {toolchain}.");
			}
			return;
		}

		if (!string.Equals(manifest.RuntimeFramework, options.RuntimeFramework, StringComparison.Ordinal))
			throw new InvalidDataException(
				$"Cyber library '{path}' requires runtime '{manifest.RuntimeFramework}', but this toolchain provides '{options.RuntimeFramework}'.");

		if (!Version.TryParse(manifest.MinimumRuntimeVersion, out var minimum))
			throw new InvalidDataException($"Cyber library '{path}' has invalid minimum runtime version '{manifest.MinimumRuntimeVersion}'.");
		if (options.RuntimeVersion < minimum)
			throw new InvalidDataException(
				$"Cyber library '{path}' requires {manifest.RuntimeFramework} >= {minimum}, but installed runtime is {options.RuntimeVersion}.");

		if (manifest.MaximumRuntimeVersionExclusive is { Length: > 0 } maxText) {
			if (!Version.TryParse(maxText, out var maximumExclusive))
				throw new InvalidDataException($"Cyber library '{path}' has invalid maximum runtime version '{maxText}'.");
			if (options.RuntimeVersion >= maximumExclusive)
				throw new InvalidDataException(
					$"Cyber library '{path}' requires {manifest.RuntimeFramework} < {maximumExclusive}, but installed runtime is {options.RuntimeVersion}.");
		}
	}

	private sealed record CyberLowModuleCache(Cyber.Compiler.Lowering.CyberLowModule Module);
}
