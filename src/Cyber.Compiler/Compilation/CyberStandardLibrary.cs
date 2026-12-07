using Cyber.Compiler.Project;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

/// <summary>
/// Locates compiler-shipped compiled Cyber standard-library modules (.cylib).
/// Installed toolchains ship verified binary CYLIB v1 modules with compiled IR and generic templates.
/// </summary>
public static class CyberStandardLibrary {
	private static readonly Version MinimumToolchainStdlibVersion = new(0, 1, 0);

	/// <summary>Minimum acceptable version for verified compiler-shipped std/ CYLIB packages.</summary>
	public static string MinimumCompatibleModuleVersion => MinimumToolchainStdlibVersion.ToString();
	public static string Root {
		get {
			var configured = Environment.GetEnvironmentVariable("CYBER_STDLIB");
			if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
				return Path.GetFullPath(configured);

			var packaged = Path.Combine(AppContext.BaseDirectory, "stdlib");
			if (Directory.Exists(packaged))
				return Path.GetFullPath(packaged);

			var sourceTree = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
				"stdlib", "compiled"));
			if (Directory.Exists(sourceTree))
				return sourceTree;

			throw new DirectoryNotFoundException("Compiled Cyber standard library was not found. Expected a 'stdlib' directory containing binary CYLIB v1 modules next to cyberc.");
		}
	}


	public static string RootForProject(CyberProject project) {
		if (project.IsStandardLibraryBuild) return Root;
		if (GetImplicitSources(project).Count != 0)
			return Root;

		// A true no-stdlib/freestanding project must not require a compiler installation
		// to carry stdlib CYLIB files at all. CyberSourceGraph only consults this path when
		// resolving std/... imports, so the project directory is a safe inert root.
		return project.ProjectDirectory;
	}

	public static IReadOnlyList<string> GetImplicitSources(CyberProject project) {
		if (project.IsStandardLibraryBuild) return Array.Empty<string>();
		// Surface syntax is bound through the project language profile. Freestanding projects
		// deliberately import nothing: T[]/string sugar can lower to raw pointers or custom
		// source-owned bindings without pulling an OS/userland standard library into a kernel.
		if (project.Language.Profile == CyberLanguageProfile.Freestanding
			|| (project.Language.UsesPointerArrays && project.Language.UsesZeroTerminatedStrings
				&& project.Language.Modules.Count == 0))
			return project.Language.Modules;

		var configuredModules = project.Language.Modules.Count == 0
			? CyberLanguageBindings.Standard.Modules
			: project.Language.Modules;

		// `string = null` is an explicit request to remove the language-level string ABI.
		// The historical standard implicit set cannot be used in that configuration:
		//   std/system  declares IConvertible/IFormattable/IParsable with `string`, and
		//   std/console depends on std/string and compiles string-formatting bodies.
		// Pulling those CYLIBs into a stringless project made the *library's embedded
		// source* fail semantic binding before user code was reached.
		//
		// Keep the source-owned std/core array binding, but replace the default standard
		// convenience surface with the string-independent std/core module.  Explicit
		// non-default implicit module lists are preserved so a custom toolchain can
		// provide its own stringless-compatible modules.
		if (project.StringDefinition.Mode == CyberStringMode.None
			&& configuredModules.SequenceEqual(CyberLanguageBindings.Standard.Modules, StringComparer.Ordinal)) {
			return new[] { "std/core" };
		}

		var modules = new List<string>(configuredModules);
		if (project.StringDefinition.Mode is CyberStringMode.None or CyberStringMode.Custom)
			modules.RemoveAll(module => string.Equals(module, "std/string", StringComparison.Ordinal));
		return modules;
	}

	public static CyberCompiledLibrary LoadModule(string root, string importPath) {
		var normalized = NormalizeStdModule(importPath);
		var rootFull = Path.GetFullPath(root);
		var relative = normalized[4..].Replace('/', Path.DirectorySeparatorChar) + ".cylib";
		var path = Path.GetFullPath(Path.Combine(rootFull, relative));
		if (!CyberPath.IsInside(rootFull, path))
			throw new InvalidDataException($"Compiled standard-library module '{normalized}' escapes the stdlib root.");
		if (!File.Exists(path))
			throw new FileNotFoundException($"Compiled Cyber standard-library module '{normalized}' was not found: {path}", path);
		var library = CyberCompiledLibrary.Load(path);
		if (!string.Equals(library.Manifest.Module, normalized, StringComparison.Ordinal))
			throw new InvalidDataException($"Cyber library module mismatch: import '{normalized}' resolved to '{library.Manifest.Module}'.");
		if (!Version.TryParse(library.Manifest.Version, out var moduleVersion) ||
			moduleVersion < MinimumToolchainStdlibVersion)
			throw new InvalidDataException(
				$"Cyber standard-library module '{normalized}' is version '{library.Manifest.Version}', but this compiler requires >= {MinimumToolchainStdlibVersion}. " +
				"Rebuild the standard library with 'python scripts/build-stdlib.py' so verified IRBC bodies and generic templates match the compiler ABI.");
		return library;
	}

	public static void ValidateDependency(CyberCompiledLibrary loaded, CyberLibraryDependency requirement) {
		if (!string.Equals(loaded.Manifest.Module, requirement.Module, StringComparison.Ordinal))
			throw new InvalidDataException($"Dependency '{requirement.Module}' resolved to module '{loaded.Manifest.Module}'.");
		if (!Version.TryParse(loaded.Manifest.Version, out var actual))
			throw new InvalidDataException($"Cyber library '{loaded.Manifest.Module}' has invalid version '{loaded.Manifest.Version}'.");
		if (!Version.TryParse(requirement.MinimumVersion, out var minimum))
			throw new InvalidDataException($"Dependency '{requirement.Module}' has invalid minimum version '{requirement.MinimumVersion}'.");
		if (actual < minimum)
			throw new InvalidDataException($"Dependency '{requirement.Module}' requires version >= {minimum}, but resolved {actual}.");
		if (requirement.MaximumVersionExclusive is { Length: > 0 } maximumText) {
			if (!Version.TryParse(maximumText, out var maximum))
				throw new InvalidDataException($"Dependency '{requirement.Module}' has invalid maximum version '{maximumText}'.");
			if (actual >= maximum)
				throw new InvalidDataException($"Dependency '{requirement.Module}' requires version < {maximum}, but resolved {actual}.");
		}
	}

	private static string NormalizeStdModule(string importPath) {
		var normalized = importPath.Replace('\\', '/').Trim().Trim('/');
		if (!normalized.StartsWith("std/", StringComparison.Ordinal))
			throw new ArgumentException("Compiled standard-library modules use std/... import names.",
				nameof(importPath));
		var segments = normalized.Split('/');
		if (segments.Length < 2 || segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
			throw new InvalidDataException($"Invalid standard-library module name '{importPath}'.");
		return normalized;
	}
}
