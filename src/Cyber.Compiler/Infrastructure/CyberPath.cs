namespace Cyber.Compiler.Infrastructure;

/// <summary>Centralized filesystem path identity/containment policy.</summary>
public static class CyberPath {
	public static StringComparison Comparison => OperatingSystem.IsWindows()
		? StringComparison.OrdinalIgnoreCase
		: StringComparison.Ordinal;

	public static StringComparer Comparer => OperatingSystem.IsWindows()
		? StringComparer.OrdinalIgnoreCase
		: StringComparer.Ordinal;

	public static string Normalize(string path) => Path.GetFullPath(path);

	public static bool Equals(string left, string right) =>
		string.Equals(Normalize(left), Normalize(right), Comparison);

	public static bool IsInside(string root, string path, bool allowRoot = true) {
		var rootFull = Normalize(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		var pathFull = Normalize(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (allowRoot && string.Equals(rootFull, pathFull, Comparison)) return true;
		var prefix = rootFull + Path.DirectorySeparatorChar;
		return pathFull.StartsWith(prefix, Comparison);
	}

	public static string ResolveInside(string root, string relativePath, string noun) {
		if (Path.IsPathRooted(relativePath))
			throw new InvalidDataException($"{noun} must be relative to its owning directory.");
		var full = Normalize(Path.Combine(root, relativePath));
		if (!IsInside(root, full))
			throw new InvalidDataException($"{noun} cannot escape its owning directory.");
		return full;
	}
}
