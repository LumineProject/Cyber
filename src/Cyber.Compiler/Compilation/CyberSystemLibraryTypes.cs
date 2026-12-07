namespace Cyber.Compiler.Compilation;

/// <summary>
/// Namespace/type catalog for the source-owned Cyber standard library. This file does
/// not provide layouts, method bodies, runtime handles, or intrinsic implementations.
/// It only gives the compiler/IDE C#-style namespace ergonomics and module discovery;
/// executable behavior is loaded from std/*.cyber or its compiled CYLIB form.
/// </summary>
internal static class CyberSystemLibraryTypes
{
	internal enum CatalogKind
	{
		Interface,
		SourceType,
	}

	internal sealed record Descriptor(
		string Namespace,
		string Name,
		int Arity,
		CatalogKind Kind,
		params string[] Aliases)
	{
		internal string QualifiedName => $"{Namespace}.{Name}";
	}

	private static readonly Descriptor[] Definitions =
	[
		// System contracts / core surfaces.
		new("System", "IComparable", 1, CatalogKind.Interface),
		new("System", "IEquatable", 1, CatalogKind.Interface),
		new("System", "IConvertible", 0, CatalogKind.Interface),
		new("System", "IFormattable", 0, CatalogKind.Interface),
		new("System", "ISpanFormattable", 0, CatalogKind.Interface),
		new("System", "IUtf8SpanFormattable", 0, CatalogKind.Interface),
		new("System", "IDisposable", 0, CatalogKind.Interface),
		new("System", "IParsable", 1, CatalogKind.Interface),
		new("System", "ISpanParsable", 1, CatalogKind.Interface),
		new("System", "IUtf8SpanParsable", 1, CatalogKind.Interface),
		new("System", "Console", 0, CatalogKind.SourceType),
		new("System", "Math", 0, CatalogKind.SourceType),
		new("System", "Random", 0, CatalogKind.SourceType),
		new("System", "Uri", 0, CatalogKind.SourceType),
		new("System", "UriEncoding", 0, CatalogKind.SourceType),
		new("System", "Span", 1, CatalogKind.SourceType),
		new("System", "ReadOnlySpan", 1, CatalogKind.SourceType),
		new("System", "Memory", 1, CatalogKind.SourceType),
		new("System", "ReadOnlyMemory", 1, CatalogKind.SourceType),

		// System.IO source-owned foundations.
		new("System.IO", "SeekOrigin", 0, CatalogKind.SourceType),
		new("System.IO", "IStream", 0, CatalogKind.Interface),
		new("System.IO", "MemoryStream", 0, CatalogKind.SourceType),
		new("System.IO", "Path", 0, CatalogKind.SourceType),

		// Pure compression and compact binary serialization helpers.
		new("System.IO.Compression", "Lz4Block", 0, CatalogKind.SourceType),
		new("System.Buffers", "VarInt", 0, CatalogKind.SourceType),
		new("System.Buffers", "ZigZag", 0, CatalogKind.SourceType),

		// Text, encodings and binary-to-text transforms.
		new("System.Text", "Ascii", 0, CatalogKind.SourceType),
		new("System.Text", "Rune", 0, CatalogKind.SourceType),
		new("System.Text", "Utf8", 0, CatalogKind.SourceType),
		new("System.Text", "StringBuilder8", 0, CatalogKind.SourceType),
		new("System.Text", "Hex", 0, CatalogKind.SourceType),
		new("System.Text", "Base64", 0, CatalogKind.SourceType),
		new("System.Text", "Base64Url", 0, CatalogKind.SourceType),
		new("System.Text", "Base32", 0, CatalogKind.SourceType),
		new("System.Text.Json", "JsonKind", 0, CatalogKind.SourceType),
		new("System.Text.Json", "JsonValue", 0, CatalogKind.SourceType),
		new("System.Text.Json", "Json", 0, CatalogKind.SourceType),

		// Cryptography. Implementations live in std/crypto; secure entropy is std/cryptorandom.
		new("System.Security.Cryptography", "CryptographicOperations", 0, CatalogKind.SourceType),
		new("System.Security.Cryptography", "Sha256", 0, CatalogKind.SourceType, "SHA256"),
		new("System.Security.Cryptography", "Sha512", 0, CatalogKind.SourceType, "SHA512"),
		new("System.Security.Cryptography", "HmacSha256", 0, CatalogKind.SourceType, "HMACSHA256"),
		new("System.Security.Cryptography", "HmacSha512", 0, CatalogKind.SourceType, "HMACSHA512"),
		new("System.Security.Cryptography", "Pbkdf2Sha256", 0, CatalogKind.SourceType, "PBKDF2SHA256"),
		new("System.Security.Cryptography", "Pbkdf2Sha512", 0, CatalogKind.SourceType, "PBKDF2SHA512"),
		new("System.Security.Cryptography", "HkdfSha256", 0, CatalogKind.SourceType, "HKDFSHA256"),
		new("System.Security.Cryptography", "HkdfSha512", 0, CatalogKind.SourceType, "HKDFSHA512"),
		new("System.Security.Cryptography", "ChaCha20", 0, CatalogKind.SourceType),
		new("System.Security.Cryptography", "Poly1305", 0, CatalogKind.SourceType),
		new("System.Security.Cryptography", "ChaCha20Poly1305", 0, CatalogKind.SourceType),

		// Diagnostics/time. DateTime/TimeSpan are available directly from std/time;
		// this namespace maps the conventional Stopwatch surface.
		new("System.Diagnostics", "Stopwatch", 0, CatalogKind.SourceType),

		// Generic collection contracts and concrete source-owned collections.
		new("System.Collections.Generic", "IEnumerator", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "IEnumerable", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "IReadOnlyCollection", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "IReadOnlyList", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "ICollection", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "IList", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "ISet", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "IReadOnlySet", 1, CatalogKind.Interface),
		new("System.Collections.Generic", "List", 1, CatalogKind.SourceType),
		new("System.Collections.Generic", "Queue", 1, CatalogKind.SourceType),
		new("System.Collections.Generic", "Stack", 1, CatalogKind.SourceType),
		new("System.Collections.Generic", "HashSet", 1, CatalogKind.SourceType),
		new("System.Collections.Generic", "KeyValuePair", 2, CatalogKind.SourceType),
		new("System.Collections.Generic", "IReadOnlyDictionary", 2, CatalogKind.Interface),
		new("System.Collections.Generic", "IDictionary", 2, CatalogKind.Interface),
		new("System.Collections.Generic", "Dictionary", 2, CatalogKind.SourceType),

		// Networking.
		new("System.Net.Sockets", "TcpClient", 0, CatalogKind.SourceType),
		new("System.Net.Sockets", "UdpClient", 0, CatalogKind.SourceType),

		// Generic math contracts used by primitive/numerics metadata.
		new("System.Numerics", "IAdditionOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IAdditiveIdentity", 2, CatalogKind.Interface),
		new("System.Numerics", "IBinaryInteger", 1, CatalogKind.Interface),
		new("System.Numerics", "IBinaryNumber", 1, CatalogKind.Interface),
		new("System.Numerics", "IBitwiseOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IComparisonOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IDecrementOperators", 1, CatalogKind.Interface),
		new("System.Numerics", "IDivisionOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IEqualityOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IIncrementOperators", 1, CatalogKind.Interface),
		new("System.Numerics", "IMinMaxValue", 1, CatalogKind.Interface),
		new("System.Numerics", "IModulusOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IMultiplicativeIdentity", 2, CatalogKind.Interface),
		new("System.Numerics", "IMultiplyOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "INumber", 1, CatalogKind.Interface),
		new("System.Numerics", "INumberBase", 1, CatalogKind.Interface),
		new("System.Numerics", "IShiftOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "ISignedNumber", 1, CatalogKind.Interface),
		new("System.Numerics", "ISubtractionOperators", 3, CatalogKind.Interface),
		new("System.Numerics", "IUnaryNegationOperators", 2, CatalogKind.Interface),
		new("System.Numerics", "IUnaryPlusOperators", 2, CatalogKind.Interface),

		// Source-owned numeric value types. The catalog provides names only; std/numerics owns layout and operators.
		new("System.Numerics", "Vector2", 0, CatalogKind.SourceType, "Vec2"),
		new("System.Numerics", "Vector3", 0, CatalogKind.SourceType, "Vec3"),
		new("System.Numerics", "Vector4", 0, CatalogKind.SourceType, "Vec4"),
		new("System.Numerics", "Quaternion", 0, CatalogKind.SourceType, "Quat"),
		new("System.Numerics", "Matrix4x4", 0, CatalogKind.SourceType, "Mat4"),
		new("System.Numerics", "Plane", 0, CatalogKind.SourceType),
	];

	private static readonly Dictionary<string, Descriptor> Qualified = Definitions
		.ToDictionary(item => item.QualifiedName, item => item, StringComparer.Ordinal);

	private static readonly Dictionary<string, Descriptor[]> ByNamespace = Definitions
		.GroupBy(item => item.Namespace, StringComparer.Ordinal)
		.ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

	private static readonly Dictionary<string, string> NamespaceAliases = new(StringComparer.OrdinalIgnoreCase)
	{
		["system"] = "System",
		["collections"] = "System.Collections.Generic",
		["system/collections"] = "System.Collections.Generic",
		["system.collections.generic"] = "System.Collections.Generic",
		["io"] = "System.IO",
		["system/io"] = "System.IO",
		["system.io"] = "System.IO",
		["compression"] = "System.IO.Compression",
		["system.io.compression"] = "System.IO.Compression",
		["buffers"] = "System.Buffers",
		["system.buffers"] = "System.Buffers",
		["text"] = "System.Text",
		["system/text"] = "System.Text",
		["system.text"] = "System.Text",
		["json"] = "System.Text.Json",
		["system.text.json"] = "System.Text.Json",
		["crypto"] = "System.Security.Cryptography",
		["cryptography"] = "System.Security.Cryptography",
		["system.security.cryptography"] = "System.Security.Cryptography",
		["diagnostics"] = "System.Diagnostics",
		["system.diagnostics"] = "System.Diagnostics",
		["network"] = "System.Net.Sockets",
		["sockets"] = "System.Net.Sockets",
		["system.net.sockets"] = "System.Net.Sockets",
		["numerics"] = "System.Numerics",
		["system/numerics"] = "System.Numerics",
		["system.numerics"] = "System.Numerics",
	};

	internal static IReadOnlyList<Descriptor> All => Definitions;

	internal static bool TryNormalizeNamespaceImport(string? path, out string @namespace)
	{
		@namespace = string.Empty;
		if (string.IsNullOrWhiteSpace(path)) return false;
		var trimmed = path.Trim();
		if (ByNamespace.ContainsKey(trimmed))
		{
			@namespace = ByNamespace.Keys.First(key => string.Equals(key, trimmed, StringComparison.OrdinalIgnoreCase));
			return true;
		}
		return NamespaceAliases.TryGetValue(trimmed, out @namespace!);
	}

	internal static bool IsNamespaceImport(string? path) => TryNormalizeNamespaceImport(path, out _);

	internal static IReadOnlyList<Descriptor> Exports(string namespaceName) =>
		ByNamespace.TryGetValue(namespaceName, out var values) ? values : Array.Empty<Descriptor>();

	internal static bool TryResolveQualified(string name, out Descriptor descriptor)
	{
		if (Qualified.TryGetValue(name, out descriptor!)) return true;
		descriptor = Definitions.FirstOrDefault(item => item.Aliases.Any(alias => string.Equals($"{item.Namespace}.{alias}", name, StringComparison.Ordinal)))!;
		return descriptor is not null;
	}

	internal static bool TryResolveShort(string name, IReadOnlySet<string>? visibleNames, out Descriptor descriptor)
	{
		descriptor = Definitions.FirstOrDefault(item =>
			visibleNames?.Contains(item.Name) == true && string.Equals(item.Name, name, StringComparison.Ordinal))!;
		if (descriptor is not null) return true;
		descriptor = Definitions.FirstOrDefault(item =>
			item.Aliases.Any(alias => visibleNames?.Contains(alias) == true && string.Equals(alias, name, StringComparison.Ordinal)))!;
		return descriptor is not null;
	}

	internal static bool TryResolve(string name, IReadOnlySet<string>? visibleNames, out Descriptor descriptor) =>
		TryResolveQualified(name, out descriptor) || TryResolveShort(name, visibleNames, out descriptor);

	internal static string CanonicalShortName(Descriptor descriptor) => descriptor.Name;

	internal static bool IsKnownShortName(string name) => Definitions.Any(item =>
		string.Equals(item.Name, name, StringComparison.Ordinal) || item.Aliases.Contains(name, StringComparer.Ordinal));

	internal static string MissingImportDiagnostic(string name)
	{
		var candidate = Definitions.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal)
			|| item.Aliases.Contains(name, StringComparer.Ordinal));
		return candidate is null
			? $"System type '{name}' is not in scope."
			: $"System type '{name}' is not in scope. Import it with 'import \"{candidate.Namespace}\";' " +
			  $"or use the qualified name '{candidate.QualifiedName}'.";
	}
}
