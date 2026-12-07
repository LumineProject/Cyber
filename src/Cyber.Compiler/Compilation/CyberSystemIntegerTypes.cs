namespace Cyber.Compiler.Compilation;

/// <summary>
/// Compiler-owned aliases that expose the intrinsic integer value types through a
/// System-like namespace without changing the underlying Cyber ABI/type identity.
///
/// The keyword spellings (i8/i16/i32/...) are always available. Qualified names such
/// as System.Int32 are also always legal. Short structural names such as Int32 become
/// visible only when the source file imports System.Integers (or its compact alias).
/// </summary>
internal static class CyberSystemIntegerTypes {
	internal const string Namespace = "System.Integers";

	private static readonly HashSet<string> NamespaceImports = new(StringComparer.OrdinalIgnoreCase) {
		Namespace,
		"system/integers",
		"integers"
	};

	private static readonly Dictionary<string, string> ShortToPrimitive = new(StringComparer.Ordinal) {
		["Int8"] = "i8",
		["Int16"] = "i16",
		["Int32"] = "i32",
		["Int64"] = "i64",
		["UInt8"] = "u8",
		["UInt16"] = "u16",
		["UInt32"] = "u32",
		["UInt64"] = "u64",
		["IntPtr"] = "isize",
		["UIntPtr"] = "usize"
	};

	private static readonly Dictionary<string, string> PrimitiveToShort = ShortToPrimitive
		.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

	internal static IReadOnlyDictionary<string, string> StructuralAliases => ShortToPrimitive;

	internal static bool IsNamespaceImport(string? path) =>
		!string.IsNullOrWhiteSpace(path) && NamespaceImports.Contains(path.Trim());

	internal static bool TryResolve(string name, bool allowShortName, out string primitive) {
		if (allowShortName && ShortToPrimitive.TryGetValue(name, out primitive!))
			return true;

		const string qualifiedPrefix = "System.";
		if (name.StartsWith(qualifiedPrefix, StringComparison.Ordinal)
			&& ShortToPrimitive.TryGetValue(name[qualifiedPrefix.Length..], out primitive!))
			return true;

		primitive = string.Empty;
		return false;
	}

	internal static HashSet<string> VisibleShortNames(IEnumerable<Cyber.Compiler.Syntax.ImportSyntax> imports) {
		var visible = new HashSet<string>(StringComparer.Ordinal);
		foreach (var import in imports) {
			if (!IsNamespaceImport(import.Path)) continue;
			if (import.Names.Count == 0) {
				visible.UnionWith(ShortToPrimitive.Keys);
				continue;
			}
			foreach (var name in import.Names) {
				if (ShortToPrimitive.ContainsKey(name))
					visible.Add(name);
				else
					throw new InvalidDataException($"{Namespace} does not export a type named '{name}'.");
			}
		}
		return visible;
	}

	internal static string CanonicalTypeName(string name, IReadOnlySet<string>? visibleShortNames = null) {
		var shortVisible = visibleShortNames?.Contains(name) == true;
		return TryResolve(name, shortVisible, out var primitive) ? primitive : name;
	}

	internal static bool TryGetStructuralName(string primitive, out string name) =>
		PrimitiveToShort.TryGetValue(primitive, out name!);

	internal static bool IsStructuralName(string name) => ShortToPrimitive.ContainsKey(name);

	internal static bool TryGetKeywordAlias(string structuralName, out string keywordAlias) =>
		ShortToPrimitive.TryGetValue(structuralName, out keywordAlias!);

	internal static string MissingImportDiagnostic(string structuralName) {
		var keywordAlias = ShortToPrimitive.TryGetValue(structuralName,
			out var alias) ? alias : "the built-in integer keyword";
		return $"System integer structure '{structuralName}' is not in scope. " +
			   $"Import it with 'import {{ {structuralName} }} from \"{Namespace}\";' " +
			   $"or 'import \"{Namespace}\";'. " +
			   $"You can also use the always-available keyword alias '{keywordAlias}' or qualified name '{QualifiedName(structuralName)}'.";
	}

	internal static string QualifiedName(string structuralName) => $"System.{structuralName}";
}
