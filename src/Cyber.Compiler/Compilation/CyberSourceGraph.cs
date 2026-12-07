using Cyber.Compiler.Packages;
using Cyber.Compiler.Syntax;
using Cyber.Compiler.Project;
using Cyber.Compiler.Interop;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

public sealed record CyberSourceFile(string Path, string Text, SyntaxTree SyntaxTree);

public sealed record CyberImportAlias(string ImporterPath, string Alias, string TargetPath, TextSpan Span);

public sealed record CyberSourceGraph(
	string RootPath,
	IReadOnlyList<CyberSourceFile> Files,
	IReadOnlyList<CyberCompiledLibrary> Libraries,
	IReadOnlyList<CyberCompilationDiagnostic> Diagnostics) {
	public IReadOnlyList<CyberImportAlias> ImportAliases { get; init; } = Array.Empty<CyberImportAlias>();

	public static CyberSourceGraph Load(
		string rootSource,
		string projectDirectory,
		string? standardLibraryRoot = null,
		IReadOnlyList<string>? implicitImports = null,
		IReadOnlyDictionary<string, string>? sourceOverrides = null,
		CyberProject? project = null) {
		var files = new List<CyberSourceFile>();
		var diagnostics = new List<CyberCompilationDiagnostic>();
		var libraries = new List<CyberCompiledLibrary>();
		var importAliases = new List<CyberImportAlias>();
		var aliasesByImporter = new Dictionary<string, HashSet<string>>(CyberPath.Comparer);
		var loadedModules = new Dictionary<string, CyberCompiledLibrary>(StringComparer.Ordinal);
		var visited = new HashSet<string>(CyberPath.Comparer);
		var active = new HashSet<string>(CyberPath.Comparer);
		var projectRoot = Path.GetFullPath(projectDirectory + Path.DirectorySeparatorChar);
		standardLibraryRoot = standardLibraryRoot is null ? null : Path.GetFullPath(standardLibraryRoot);
		var libraryRoots = BuildLibraryRoots(projectDirectory);
		CyberPackageLock? packageLock = null;
		var resolvedPackages = new Dictionary<string, CyberLockedPackage>(StringComparer.Ordinal);
		try {
			if (project is not null && project.Packages is null) {
				packageLock = CyberPackageLock.Load(projectDirectory);
				if (project.DependencyLockMode == CyberDependencyLockMode.Frozen && !packageLock.Exists)
					diagnostics.Add(new CyberCompilationDiagnostic(rootSource, default,
						"--locked requires an existing cyber.lock. Run 'cyberc restore <project>' first."));
			}
		} catch (InvalidDataException ex) {
			diagnostics.Add(new CyberCompilationDiagnostic(rootSource, default, ex.Message));
		}
		var rejectedPackageCandidates = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		var compileTime = project is null ? null : new CyberCompileTimeEnvironment(project);

		IReadOnlyList<CyberProject> referencedProjects = Array.Empty<CyberProject>();
		if (project is not null) {
			try {
				referencedProjects = CyberProjectGraph.ReferenceClosure(project);
			} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
				diagnostics.Add(new CyberCompilationDiagnostic(project.RootSource, default, ex.Message));
			}
		}

		var sourceProjects = project is null
			? Array.Empty<CyberProject>()
			: new[] { project }.Concat(referencedProjects).ToArray();
		var allowedSourceRoots = sourceProjects.Length == 0
			? new[] { projectRoot }
			: sourceProjects.Select(p => Path.GetFullPath(p.ProjectDirectory).TrimEnd(Path.DirectorySeparatorChar,
				Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar).ToArray();

		var cpmMode = sourceProjects.Any(p => p.Packages is not null);
		Dictionary<string, string> cpmModules = new(StringComparer.Ordinal);
		if (cpmMode && project is not null) {
			try {
				if (project.Packages is null) throw new InvalidDataException("Root project must declare packages when a referenced project uses CPM.");
				cpmModules = new CpmResolver(new(), project, offline: true, cacheOnly: true,
					update: false).Resolve(locked: true).Modules;
			} catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or UnauthorizedAccessException)
			{ diagnostics.Add(new CyberCompilationDiagnostic(rootSource, default, ex.Message)); }
		}

		var directDependencies = new Dictionary<string, CyberPackageReference>(StringComparer.Ordinal);
		foreach (var sourceProject in sourceProjects) {
			if (cpmMode) continue;
			foreach (var dependency in sourceProject.Dependencies) {
				if (directDependencies.TryGetValue(dependency.Module, out var existing) && existing != dependency) {
					diagnostics.Add(new CyberCompilationDiagnostic(sourceProject.RootSource, default,
						$"Project dependency conflict for module '{dependency.Module}' between workspace projects."));
					continue;
				}
				directDependencies[dependency.Module] = dependency;
			}
		}

		if (project is not null) {
			foreach (var referenced in referencedProjects)
				ValidateProjectReferenceCompatibility(project, referenced);
		}
		var overrides = sourceOverrides is null
			? null
			: sourceOverrides.ToDictionary(
				pair => Path.GetFullPath(pair.Key),
				pair => pair.Value,
				CyberPath.Comparer);

		VisitSource(Path.GetFullPath(rootSource));
		foreach (var referenced in referencedProjects)
			VisitSource(Path.GetFullPath(referenced.RootSource));

		if (implicitImports is not null)
			foreach (var import in implicitImports)
				VisitImport(Path.GetFullPath(rootSource), import);
		foreach (var referenced in referencedProjects)
			foreach (var import in CyberStandardLibrary.GetImplicitSources(referenced))
				VisitImport(Path.GetFullPath(referenced.RootSource), import);

		// Declared dependencies must resolve even if the source does not import them yet.
		// This makes the complete direct/transitive graph part of cyber.lock.
		foreach (var dependency in directDependencies.Values.OrderBy(d => d.Module, StringComparer.Ordinal))
			VisitLibraryModule(dependency.Module, new CyberLibraryDependency(
				dependency.Module, dependency.MinimumVersion,
				dependency.MaximumVersionExclusive, dependency.Optional), rootSource);

		if (packageLock is not null && project is not null) {
			if (project.DependencyLockMode == CyberDependencyLockMode.Frozen) {
				var unused = packageLock.Packages.Keys.Except(resolvedPackages.Keys, StringComparer.Ordinal).ToArray();
				if (unused.Length != 0)
					diagnostics.Add(new CyberCompilationDiagnostic(rootSource, default,
						"--locked: cyber.lock contains unused modules: " + string.Join(", ", unused)));
			} else if (project.RestoreDependencies &&
				!diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error)) {
				try {
					packageLock.Write(resolvedPackages);
				} catch (IOException ex) { diagnostics.Add(new CyberCompilationDiagnostic(rootSource, default,
					$"Could not update package lock: {ex.Message}")); }
			} else if (!project.RestoreDependencies && !packageLock.Exists && resolvedPackages.Count != 0) {
				diagnostics.Add(new CyberCompilationDiagnostic(rootSource, default,
					"Dependencies are not locked. Run 'cyberc restore <project>' before building."));
			}
		}
		return new CyberSourceGraph(Path.GetFullPath(rootSource), files, libraries,
			diagnostics) { ImportAliases = importAliases };

		void ValidateProjectReferenceCompatibility(CyberProject consumer, CyberProject referenced) {
			if (consumer.Target.Runtime != referenced.Target.Runtime ||
				consumer.Target.Backend != referenced.Target.Backend || !string.Equals(consumer.Target.BackendId,
				referenced.Target.BackendId, StringComparison.Ordinal))
				diagnostics.Add(new CyberCompilationDiagnostic(consumer.RootSource, default,
					$"Project reference '{referenced.Name}' targets {referenced.Target.Runtime}/{referenced.Target.Backend}, but '{consumer.Name}' targets {consumer.Target.Runtime}/{consumer.Target.Backend}. Source project references must use the same runtime/backend."));
			if (consumer.Target.Runtime == CyberRuntimeTarget.Native
				&& !string.IsNullOrWhiteSpace(consumer.Target.Triple)
				&& !string.IsNullOrWhiteSpace(referenced.Target.Triple)
				&& !string.Equals(consumer.Target.Triple, referenced.Target.Triple, StringComparison.OrdinalIgnoreCase))
				diagnostics.Add(new CyberCompilationDiagnostic(consumer.RootSource, default,
					$"Project reference '{referenced.Name}' target triple '{referenced.Target.Triple}' does not match '{consumer.Target.Triple}'."));
			if (consumer.Language.Arrays != referenced.Language.Arrays ||
				consumer.Language.Strings != referenced.Language.Strings
				|| !string.Equals(consumer.StringDefinition.AbiName, referenced.StringDefinition.AbiName, StringComparison.Ordinal))
				diagnostics.Add(new CyberCompilationDiagnostic(consumer.RootSource, default,
					$"Project reference '{referenced.Name}' uses incompatible array/string language bindings. Workspace projects compiled into one source graph must share the same surface ABI."));
		}

		void VisitImport(string importerPath, string importPath, IReadOnlyList<string>? selectors = null,
			string? alias = null, TextSpan aliasSpan = default) {
			var normalized = importPath.Replace('\\', '/').Trim();
			if (CyberSystemIntegerTypes.IsNamespaceImport(normalized)) {
				if (alias is not null)
					diagnostics.Add(new CyberCompilationDiagnostic(importerPath, aliasSpan,
						"System.Integers aliases require a compiler namespace binding and are not supported; import its selected integer names instead."));
				return;
			}
			if (CyberSystemLibraryTypes.TryNormalizeNamespaceImport(normalized, out var systemNamespace)) {
				// Namespace resolution is only sugar. Implementations always come from actual
				// CYLIB modules. System loads its core surface plus Console/Math, mirroring a
				// referenced standard library assembly without baking those APIs into compiler code.
				var modules = systemNamespace switch {
					"System" => new[] { "std/system", "std/console", "std/math", "std/random", "std/uri" },
					"System.Collections.Generic" => new[] { "std/collections" },
					"System.IO" => new[] { "std/io", "std/path" },
					"System.IO.Compression" => new[] { "std/compression" },
					"System.Buffers" => new[] { "std/serialization" },
					"System.Text" => new[] { "std/text", "std/encoding" },
					"System.Text.Json" => new[] { "std/json" },
					"System.Security.Cryptography" => new[] { "std/crypto" },
					"System.Diagnostics" => new[] { "std/time" },
					"System.Net.Sockets" => new[] { "std/network" },
					"System.Numerics" => new[] { "std/numerics" },
					_ => Array.Empty<string>()
				};
				foreach (var stdModule in modules) {
					if (alias is not null) RegisterAliasTarget(importerPath, alias, "cylib://" + stdModule, aliasSpan);
					VisitLibraryModule(stdModule, null, importerPath);
				}
				return;
			}
			if (ClangHeaderImporter.IsHeaderPath(normalized)) {
				VisitHeaderImport(importerPath, importPath, selectors ?? Array.Empty<string>(), alias, aliasSpan);
				return;
			}
			if (normalized.StartsWith("std/", StringComparison.Ordinal)) {
				if (alias is not null) RegisterAliasTarget(importerPath, alias, "cylib://" + normalized, aliasSpan);
				VisitLibraryModule(normalized, null, importerPath);
				return;
			}

			if (normalized.EndsWith(".cylib", StringComparison.OrdinalIgnoreCase)) {
				if (cpmMode) {
					diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default,
						"CPM projects must import CYLIB by locked module name, not file path."));
					return;
				}
				if (importerPath.StartsWith("cylib://", StringComparison.Ordinal))
				{
					diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default,
						"Compiled libraries must express dependencies by module name in DEPS, not by a relative .cylib file path."));
					return;
				}
				VisitLibraryFile(ResolveProjectLibraryFile(importerPath, importPath), null, expectedModule: null,
					importerPath, alias, aliasSpan);
				return;
			}

			if (cpmMode && TryNormalizePackageModule(normalized, out var lockedModule) &&
				cpmModules.ContainsKey(lockedModule)) {
				if (alias is not null) RegisterAliasTarget(importerPath, alias, "cylib://" + lockedModule, aliasSpan);
				VisitLibraryModule(lockedModule, null, importerPath);
				return;
			}
			var sourceCandidate = ResolveSourceImport(importerPath, importPath);
			if (HasSource(sourceCandidate)) {
				if (alias is not null) RegisterAliasTarget(importerPath, alias, sourceCandidate, aliasSpan);
				VisitSource(sourceCandidate);
				return;
			}

			if (TryNormalizePackageModule(normalized, out var module)) {
				if (alias is not null) RegisterAliasTarget(importerPath, alias, "cylib://" + module, aliasSpan);
				VisitLibraryModule(module, null, importerPath);
				return;
			}

			if (alias is not null) RegisterAliasTarget(importerPath, alias, sourceCandidate, aliasSpan);
			VisitSource(sourceCandidate);
		}

		void RegisterAliasTarget(string importerPath, string alias, string targetPath, TextSpan span) {
			importAliases.Add(new CyberImportAlias(importerPath, alias, targetPath, span));
		}

		void VisitHeaderImport(string importerPath, string importPath, IReadOnlyList<string> selectors, string? alias,
			TextSpan aliasSpan) {
			if (project is null) {
				diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default,
					"C/C++ header imports require project context (.cyberproj)."));
				return;
			}
			try {
				var imported = ClangHeaderImporter.Import(project, importerPath, importPath, selectors);
				var generatedPath = Path.GetFullPath(imported.GeneratedPath);
				if (alias is not null) RegisterAliasTarget(importerPath, alias, generatedPath, aliasSpan);
				if (!visited.Add(generatedPath)) return;
				var tree = CyberFrontend.Parse(imported.SourceText);
				files.Add(new CyberSourceFile(generatedPath, imported.SourceText, tree));
				foreach (var diagnostic in tree.Diagnostics)
					diagnostics.Add(new CyberCompilationDiagnostic(generatedPath, diagnostic.Span,
						$"Generated C/C++ binding parse error: {diagnostic.Message}"));
				foreach (var warning in imported.Warnings)
					diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default, warning,
						CyberDiagnosticSeverity.Warning));
			} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
				diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default, ex.Message));
			}
		}

		void VisitLibraryModule(string module, CyberLibraryDependency? requirement, string diagnosticPath) {
			var normalized = NormalizeModule(module);

			if (loadedModules.TryGetValue(normalized, out var alreadyLoaded)) {
				if (requirement is not null) {
					try {
						CyberStandardLibrary.ValidateDependency(alreadyLoaded, requirement);
					} catch (InvalidDataException ex) {
						diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default, ex.Message));
					}
				}
				if (directDependencies.TryGetValue(normalized, out var declared)
					&& resolvedPackages.TryGetValue(normalized, out var resolved)) {
					var intendedSource = declared.Git is not null ? "git"
						: declared.Path is not null ? "path" : "registry";
					if (resolved.Source != intendedSource)
						diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
							$"Module '{normalized}' was already imported from {resolved.Source}, but project declares {intendedSource}."));
				}
				return;
			}

			if (directDependencies.TryGetValue(normalized, out var direct)) {
				requirement ??= new CyberLibraryDependency(
					direct.Module,
					direct.MinimumVersion,
					direct.MaximumVersionExclusive,
					direct.Optional);
				if (direct.Git is not null) {
					try {
						CyberLockedPackage? pinned = null;
						if (project?.RefreshDependencies != true && packageLock?.TryGet(normalized,
							out var item) == true)
							pinned = item;
						else if (project?.DependencyLockMode == CyberDependencyLockMode.Frozen)
							throw new InvalidDataException($"--locked: Git dependency '{normalized}' is missing from cyber.lock.");
						var (gitPath, commit) = CyberGitPackageResolver.Resolve(direct, pinned,
							project?.OfflineDependencies == true, project?.RefreshDependencies == true);
						VisitLibraryFile(gitPath, requirement, normalized, diagnosticPath,
							source: "git", gitDependency: direct, commit: commit);
					} catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) {
						diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
							$"Git dependency '{normalized}' could not be restored: {ex.GetType().Name}: {ex.Message}"));
					}
					return;
				}
				if (!string.IsNullOrWhiteSpace(direct.Path)) {
					VisitLibraryFile(direct.Path!, requirement, normalized, diagnosticPath,
						source: "path", sourceFile: direct.Path);
					return;
				}
			}


			if (normalized.StartsWith("std/", StringComparison.Ordinal)) {
				if (standardLibraryRoot is null) {
					diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
						"A std/... import requires a configured compiled Cyber standard library."));
					return;
				}

				try {
					var library = CyberStandardLibrary.LoadModule(standardLibraryRoot, normalized);
					AddLibrary(library, requirement, normalized, diagnosticPath);
				} catch (FileNotFoundException) when (requirement?.Optional == true) {
				} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
					diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default, ex.Message));
				}
				return;
			}

			if (cpmMode) {
				if (cpmModules.TryGetValue(normalized, out var cpmPath)) VisitLibraryFile(cpmPath, requirement,
					normalized, diagnosticPath, source: "cpm");
				else if (requirement?.Optional != true) diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath,
					default, $"Module '{normalized}' is not exported by the locked CPM graph. Add its package and restore."));
				return;
			}

			if (!TryResolvePackageModule(normalized, requirement, out var path)) {
				if (requirement?.Optional == true) return;
				var rejected = rejectedPackageCandidates.TryGetValue(normalized, out var reasons) && reasons.Count != 0
					? " Rejected candidates: " + string.Join(" | ", reasons.Take(4))
					: string.Empty;
				diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
					$"Compiled dependency '{normalized}' was not found. Searched project 'lib', toolchain 'libraries', and CYBER_LIBRARY_PATH.{rejected}"));
				return;
			}
			VisitLibraryFile(path, requirement, normalized, diagnosticPath, source: "registry");
		}

		void VisitLibraryFile(string path, CyberLibraryDependency? requirement, string? expectedModule,
			string diagnosticPath, string? alias = null, TextSpan aliasSpan = default,
			string source = "path", string? sourceFile = null,
			CyberPackageReference? gitDependency = null, string? commit = null) {
			try {
				var library = CyberCompiledLibrary.Load(path);
				if (alias is not null) RegisterAliasTarget(diagnosticPath, alias, library.VirtualPath, aliasSpan);
				AddLibrary(library, requirement, expectedModule, diagnosticPath,
					source, sourceFile ?? path, gitDependency, commit);
			} catch (FileNotFoundException) when (requirement?.Optional == true) {
			} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
				diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default, ex.Message));
			}
		}

		void AddLibrary(CyberCompiledLibrary library, CyberLibraryDependency? requirement,
			string? expectedModule, string diagnosticPath, string source = "stdlib",
			string? sourceFile = null, CyberPackageReference? gitDependency = null, string? commit = null) {
			if (expectedModule is not null && !string.Equals(library.Manifest.Module, expectedModule,
				StringComparison.Ordinal)) {
				diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
					$"Cyber library module mismatch: import '{expectedModule}' resolved to '{library.Manifest.Module}'."));
				return;
			}
			if (requirement is not null) {
				try {
					CyberStandardLibrary.ValidateDependency(library, requirement);
				} catch (InvalidDataException ex) {
					diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default, ex.Message));
					return;
				}
			}

			if (project is not null) {
				try {
					if (library.HasNativePayloads && !library.HasEmbeddedSource && !library.HasPortableIr) {
						if (project.Target.Runtime != CyberRuntimeTarget.Native)
							throw new InvalidDataException($"Native-only CYLIB '{library.Manifest.Module}' cannot target Lumine VM.");
						// Reject foreign architecture/OS payloads before they reach the linker.
						if (!library.LoadNativePayloads().Any(payload =>
							string.Equals(payload.TargetTriple, project.Target.NativePackageTargetKey,
								StringComparison.OrdinalIgnoreCase)
							&& payload.Format is "object" or "static"))
							throw new InvalidDataException($"Native CYLIB '{library.Manifest.Module}' has no object/static payload for '{project.Target.NativePackageTargetKey}'.");
					}
					if (library.HasPortableIr)
						_ = library.LoadPortableIr(); // Validate IR opcodes and framing up front.
					if (library.Manifest.RuntimeFramework == "Cyber.Native"
						&& project.Target.Runtime != CyberRuntimeTarget.Native)
						throw new InvalidDataException($"CYLIB '{library.Manifest.Module}' requires a native target.");
				} catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) {
					diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default, ex.Message));
					return;
				}
			}
			if (packageLock is not null && source != "stdlib") {
				var module = library.Manifest.Module;
				var fileDescription = source == "git" ? gitDependency!.GitFile : source == "path"
					? Path.GetRelativePath(projectRoot, sourceFile ?? library.Path).Replace('\\', '/') : null;
				var resolved = new CyberLockedPackage(module, library.Manifest.Version,
					CyberPackageLock.HashPackage(library.Path), source,
					gitDependency?.Git, gitDependency?.GitRef, commit, fileDescription);
				if (project?.RefreshDependencies != true && packageLock.TryGet(module, out var locked)) {
					if (resolved != locked) {
						diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
							$"Dependency '{module}' differs from cyber.lock (source/version/hash/commit). " +
							"Run 'cyberc restore <project> --update' to explicitly refresh it."));
						return;
					}
				} else if (project?.DependencyLockMode == CyberDependencyLockMode.Frozen
					|| project?.RestoreDependencies != true) {
					diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
						$"Dependency '{module}' has no matching cyber.lock entry. " +
						"Run 'cyberc restore <project>' first."));
					return;
				}
				resolvedPackages[module] = resolved;
			}

			if (loadedModules.TryGetValue(library.Manifest.Module, out var existing)) {
				if (!CyberPath.Equals(existing.Path, library.Path))
					diagnostics.Add(new CyberCompilationDiagnostic(diagnosticPath, default,
						$"Module '{library.Manifest.Module}' resolved to multiple CYLIB files: '{existing.Path}' and '{library.Path}'."));
				return;
			}

			loadedModules.Add(library.Manifest.Module, library);
			if (!visited.Add(library.VirtualPath)) return;
			libraries.Add(library);

			foreach (var dependency in library.Dependencies)
				VisitLibraryModule(dependency.Module, dependency, library.VirtualPath);

			// Template/source CYLIBs retain their Cyber bodies. This is essential for
			// generic stdlib code: Span<T>, Memory<T>, collections and source generators
			// are instantiated from Cyber source instead of hidden compiler implementations.
			var text = library.LoadEmbeddedSource() ?? library.RenderInterface();
			var tree = CyberFrontend.Parse(text);
			foreach (var diagnostic in tree.Diagnostics)
				diagnostics.Add(new CyberCompilationDiagnostic(library.VirtualPath, diagnostic.Span,
					diagnostic.Message));

			// Source-owned CYLIBs are semantically ordinary Cyber source files. In particular,
			// Compile-time `when (...) { ... }` declarations/statements must be evaluated for
			// the consuming project's target before semantic binding/lowering. This applies to
			// top-level declarations, type/impl members and executable statement bodies, including
			// source-owned CYLIB code retained in embedded CSRC.
			if (compileTime is not null) {
				var flattened = FlattenMembers(tree.Root.Members, library.VirtualPath);
				tree = tree.WithRoot(tree.Root with { Members = flattened });
			} else if (tree.Root.Members.OfType<ConditionalMemberSyntax>().Any()) {
				diagnostics.Add(new CyberCompilationDiagnostic(
					library.VirtualPath,
					tree.Root.Members.OfType<ConditionalMemberSyntax>().First().Span,
					"Source-owned CYLIB contains target-conditional declarations but no project target is available to evaluate them. Compile it from a .cyberproj or provide project context."));
			}

			var sourceFileEntry = new CyberSourceFile(library.VirtualPath, text, tree);
			files.Add(sourceFileEntry);
			// Source-owned CYLIBs keep their original qualified import syntax in CSRC.
			// Their dependency metadata has already loaded child modules, but qualified
			// names still need bindings scoped to this *virtual source file*.
			foreach (var import in tree.Root.Members.OfType<ImportSyntax>()) {
				if (import.Alias is null || string.IsNullOrWhiteSpace(import.Path)) continue;
				if (import.Condition is not null && compileTime is not null
					&& !compileTime.EvaluateCondition(import.Condition, library.VirtualPath, diagnostics)) continue;
				VisitImport(library.VirtualPath, import.Path!, import.Names, import.Alias, import.Span);
			}
		}

		bool HasSource(string path) {
			path = Path.GetFullPath(path);
			return overrides?.ContainsKey(path) == true || File.Exists(path);
		}


		void VisitSource(string path) {
			path = Path.GetFullPath(path);
			if (visited.Contains(path)) return;
			if (!allowedSourceRoots.Any(root => CyberPath.IsInside(root.TrimEnd(Path.DirectorySeparatorChar,
				Path.AltDirectorySeparatorChar), path))) {
				diagnostics.Add(new CyberCompilationDiagnostic(path, default,
					"Imported source cannot escape the current project or one of its workspace projectReferences. Add the owning project by name to projectReferences instead of importing through filesystem paths."));
				return;
			}
			if (!HasSource(path)) {
				diagnostics.Add(new CyberCompilationDiagnostic(path, default,
					$"Source file or compiled module not found: {path}"));
				return;
			}
			if (!string.Equals(Path.GetExtension(path), ".cyber", StringComparison.OrdinalIgnoreCase)) {
				diagnostics.Add(new CyberCompilationDiagnostic(path, default,
					"Cyber source files must use the .cyber extension."));
				return;
			}
			if (!active.Add(path)) return;

			var document = overrides is not null && overrides.TryGetValue(path, out var overrideText)
				? CyberSourceDocumentCache.ParseOverride(overrideText)
				: CyberSourceDocumentCache.Read(path);
			var text = document.Text;
			var tree = document.Tree;
			foreach (var diagnostic in tree.Diagnostics)
				diagnostics.Add(new CyberCompilationDiagnostic(path, diagnostic.Span, diagnostic.Message));

			if (compileTime is not null) {
				var flattened = FlattenMembers(tree.Root.Members, path);
				tree = tree.WithRoot(tree.Root with { Members = flattened });
			}

			files.Add(new CyberSourceFile(path, text, tree));
			visited.Add(path);

			foreach (var import in tree.Root.Members.OfType<ImportSyntax>()) {
				if (import.Condition is not null && compileTime is not null
					&& !compileTime.EvaluateCondition(import.Condition, path, diagnostics))
					continue;
				if (import.Alias is { } importAlias) {
					if (!aliasesByImporter.TryGetValue(path, out var names))
						aliasesByImporter[path] = names = new HashSet<string>(StringComparer.Ordinal);
					if (!names.Add(importAlias))
						diagnostics.Add(new CyberCompilationDiagnostic(path, import.Span,
							$"Duplicate module alias '{importAlias}' in this file."));
					if (tree.Root.Members.Any(member => member switch {
						TypeDeclarationSyntax type => type.Name == importAlias,
						TypeAliasDeclarationSyntax type => type.Name == importAlias,
						FunctionDeclarationSyntax function => function.Name == importAlias,
						_ => false
					}))
						diagnostics.Add(new CyberCompilationDiagnostic(path, import.Span,
							$"Module alias '{importAlias}' conflicts with a declaration in this file."));
				}
				if (string.IsNullOrWhiteSpace(import.Path)) {
					diagnostics.Add(new CyberCompilationDiagnostic(path, import.Span,
						"Import requires a source/library path."));
					continue;
				}
				VisitImport(path, import.Path!, import.Names, import.Alias, import.Span);
			}
			active.Remove(path);
		}

		IReadOnlyList<MemberSyntax> FlattenMembers(IReadOnlyList<MemberSyntax> members, string filePath) {
			if (compileTime is null) return members;

			var flattened = new List<MemberSyntax>();
			foreach (var member in members) {
				if (member is ConditionalMemberSyntax conditional) {
					var branch = compileTime.EvaluateCondition(conditional.Condition, filePath, diagnostics)
						? conditional.WhenTrue
						: conditional.WhenFalse;
					flattened.AddRange(FlattenMembers(branch, filePath));
					continue;
				}

				// `when` is compile-time AST selection, not a runtime `if`. Rebuild every
				// declaration that can own members/statements so inactive platform branches
				// disappear before CyberLowCompilation performs symbol binding or lowering.
				flattened.Add(TransformMember(member, filePath));
			}
			return flattened;
		}

		MemberSyntax TransformMember(MemberSyntax member, string filePath) => member switch {
			TypeDeclarationSyntax type => type with {
				Members = FlattenMembers(type.Members, filePath)
			},
			ImplDeclarationSyntax impl => impl with {
				Members = FlattenMembers(impl.Members, filePath)
			},
			FunctionDeclarationSyntax function => function with {
				Body = function.Body is null ? null : TransformBlock(function.Body, filePath),
				ExpressionBody = function.ExpressionBody is null ? null : TransformExpression(function.ExpressionBody, filePath)
			},
			FieldDeclarationSyntax field => field with {
				Initializer = field.Initializer is null ? null : TransformExpression(field.Initializer, filePath)
			},
			EnumVariantDeclarationSyntax variant => variant with {
				ExplicitValue = variant.ExplicitValue is null ? null : TransformExpression(variant.ExplicitValue, filePath)
			},
			ConstructorDeclarationSyntax constructor => constructor with {
				Initializer = constructor.Initializer is null ? null : constructor.Initializer with {
					Arguments = constructor.Initializer.Arguments.Select(argument => TransformExpression(argument,
						filePath)).ToArray()
				},
				Body = TransformBlock(constructor.Body, filePath)
			},
			PropertyDeclarationSyntax property => property with {
				Getter = property.Getter is null ? null : TransformBlock(property.Getter, filePath),
				Setter = property.Setter is null ? null : TransformBlock(property.Setter, filePath),
				ExpressionBody = property.ExpressionBody is null ? null : TransformExpression(property.ExpressionBody, filePath)
			},
			OperatorDeclarationSyntax op => op with {
				Body = op.Body is null ? null : TransformBlock(op.Body, filePath),
				ExpressionBody = op.ExpressionBody is null ? null : TransformExpression(op.ExpressionBody, filePath)
			},
			FinallyDeclarationSyntax finalizer => finalizer with {
				Body = TransformBlock(finalizer.Body, filePath)
			},
			GlobalStatementSyntax global => global with {
				Statement = TransformStatement(global.Statement, filePath)
			},
			_ => member
		};

		BlockStatementSyntax TransformBlock(BlockStatementSyntax block, string filePath) =>
			block with {
				Statements = block.Statements.Select(statement => TransformStatement(statement, filePath)).ToArray()
			};

		StatementSyntax TransformStatement(StatementSyntax statement, string filePath) {
			if (statement is ConditionalStatementSyntax conditional) {
				var selected = compileTime!.EvaluateCondition(conditional.Condition, filePath, diagnostics)
					? conditional.WhenTrue
					: conditional.WhenFalse;

				// `when (false) { ... }` without an else becomes an empty lexical block.
				// No node containing the inactive body survives into semantic compilation.
				return selected is null
					? new BlockStatementSyntax(Array.Empty<StatementSyntax>(), conditional.Span)
					: TransformStatement(selected, filePath);
			}

			return statement switch {
				BlockStatementSyntax block => TransformBlock(block, filePath),
				VariableDeclarationStatementSyntax variable => variable with {
					Initializer = variable.Initializer is null ? null : TransformExpression(variable.Initializer, filePath)
				},
				UsingVariableDeclarationStatementSyntax @using => @using with {
					Declaration = @using.Declaration with {
						Initializer = @using.Declaration.Initializer is null
							? null
							: TransformExpression(@using.Declaration.Initializer, filePath)
					}
				},
				DestructuringVariableDeclarationStatementSyntax destructuring => destructuring with {
					Initializer = TransformExpression(destructuring.Initializer, filePath)
				},
				ExpressionStatementSyntax expression => expression with {
					Expression = TransformExpression(expression.Expression, filePath)
				},
				ReturnStatementSyntax @return => @return with {
					Expression = @return.Expression is null ? null : TransformExpression(@return.Expression, filePath)
				},
				ThrowStatementSyntax @throw => @throw with {
					Expression = TransformExpression(@throw.Expression, filePath)
				},
				IfStatementSyntax @if => @if with {
					Condition = TransformExpression(@if.Condition, filePath),
					Then = TransformStatement(@if.Then, filePath),
					Else = @if.Else is null ? null : TransformStatement(@if.Else, filePath)
				},
				WhileStatementSyntax @while => @while with {
					Condition = TransformExpression(@while.Condition, filePath),
					Body = TransformStatement(@while.Body, filePath)
				},
				DoWhileStatementSyntax doWhile => doWhile with {
					Body = TransformStatement(doWhile.Body, filePath),
					Condition = TransformExpression(doWhile.Condition, filePath)
				},
				ForStatementSyntax @for => @for with {
					Initializer = @for.Initializer is null ? null : TransformStatement(@for.Initializer, filePath),
					Condition = @for.Condition is null ? null : TransformExpression(@for.Condition, filePath),
					Iterator = @for.Iterator is null ? null : TransformExpression(@for.Iterator, filePath),
					Body = TransformStatement(@for.Body, filePath)
				},
				ForEachStatementSyntax forEach => forEach with {
					Iterable = TransformExpression(forEach.Iterable, filePath),
					Body = TransformStatement(forEach.Body, filePath)
				},
				LoopStatementSyntax loop => loop with {
					Body = TransformStatement(loop.Body, filePath)
				},
				TryStatementSyntax @try => @try with {
					Body = TransformBlock(@try.Body, filePath),
					Catches = @try.Catches.Select(clause => clause with {
						Body = TransformBlock(clause.Body, filePath)
					}).ToArray(),
					Finally = @try.Finally is null ? null : TransformBlock(@try.Finally, filePath)
				},
				MatchStatementSyntax match => match with {
					Expression = TransformExpression(match.Expression, filePath),
					Arms = match.Arms.Select(arm => arm with {
						Guard = arm.Guard is null ? null : TransformExpression(arm.Guard, filePath),
						Body = TransformStatement(arm.Body, filePath)
					}).ToArray()
				},
				DeferStatementSyntax defer => defer with {
					Body = TransformBlock(defer.Body, filePath)
				},
				OverflowModeStatementSyntax overflow => overflow with {
					Body = TransformBlock(overflow.Body, filePath)
				},
				UnsafeStatementSyntax unsafeStatement => unsafeStatement with {
					Body = TransformBlock(unsafeStatement.Body, filePath)
				},
				AsmStatementSyntax asm => asm with {
					Condition = asm.Condition is null ? null : TransformExpression(asm.Condition, filePath),
					Operands = asm.Operands.Select(operand => operand with {
						Expression = TransformExpression(operand.Expression, filePath)
					}).ToArray()
				},
				DeleteStatementSyntax delete => delete with {
					Expression = TransformExpression(delete.Expression, filePath)
				},
				YieldStatementSyntax yield => yield with {
					Expression = yield.Expression is null ? null : TransformExpression(yield.Expression, filePath)
				},
				_ => statement
			};
		}

		ExpressionSyntax TransformExpression(ExpressionSyntax expression, string filePath) => expression switch {
			UnaryExpressionSyntax unary => unary with {
				Operand = TransformExpression(unary.Operand, filePath)
			},
			BinaryExpressionSyntax binary => binary with {
				Left = TransformExpression(binary.Left, filePath),
				Right = TransformExpression(binary.Right, filePath)
			},
			CastExpressionSyntax cast => cast with {
				Expression = TransformExpression(cast.Expression, filePath)
			},
			AssignmentExpressionSyntax assignment => assignment with {
				Target = TransformExpression(assignment.Target, filePath),
				Value = TransformExpression(assignment.Value, filePath)
			},
			ConditionalExpressionSyntax conditional => conditional with {
				Condition = TransformExpression(conditional.Condition, filePath),
				WhenTrue = TransformExpression(conditional.WhenTrue, filePath),
				WhenFalse = TransformExpression(conditional.WhenFalse, filePath)
			},
			OverflowModeExpressionSyntax overflow => overflow with {
				Expression = TransformExpression(overflow.Expression, filePath)
			},
			ParenthesizedExpressionSyntax parenthesized => parenthesized with {
				Expression = TransformExpression(parenthesized.Expression, filePath)
			},
			PassingArgumentExpressionSyntax passing => passing with {
				Expression = TransformExpression(passing.Expression, filePath)
			},
			CallExpressionSyntax call => call with {
				Target = TransformExpression(call.Target, filePath),
				Arguments = call.Arguments.Select(argument => TransformExpression(argument, filePath)).ToArray()
			},
			MemberAccessExpressionSyntax member => member with {
				Target = TransformExpression(member.Target, filePath)
			},
			IndexExpressionSyntax index => index with {
				Target = TransformExpression(index.Target, filePath),
				Arguments = index.Arguments.Select(argument => TransformExpression(argument, filePath)).ToArray()
			},
			PostfixExpressionSyntax postfix => postfix with {
				Operand = TransformExpression(postfix.Operand, filePath)
			},
			NewExpressionSyntax @new => @new with {
				Arguments = @new.Arguments.Select(argument => TransformExpression(argument, filePath)).ToArray(),
				Initializers = @new.Initializers.Select(initializer => initializer with {
					Value = TransformExpression(initializer.Value, filePath)
				}).ToArray()
			},
			LambdaExpressionSyntax lambda => lambda with {
				ExpressionBody = lambda.ExpressionBody is null ? null : TransformExpression(lambda.ExpressionBody, filePath),
				BlockBody = lambda.BlockBody is null ? null : TransformBlock(lambda.BlockBody, filePath)
			},
			TupleExpressionSyntax tuple => tuple with {
				Elements = tuple.Elements.Select(element => TransformExpression(element, filePath)).ToArray()
			},
			ArrayLiteralExpressionSyntax array => array with {
				Elements = array.Elements.Select(element => TransformExpression(element, filePath)).ToArray()
			},
			MatchExpressionSyntax match => match with {
				Expression = TransformExpression(match.Expression, filePath),
				Arms = match.Arms.Select(arm => arm with {
					Guard = arm.Guard is null ? null : TransformExpression(arm.Guard, filePath),
					Value = TransformExpression(arm.Value, filePath)
				}).ToArray()
			},
			_ => expression
		};

		string ResolveProjectLibraryFile(string importerPath, string importPath) {
			if (Path.IsPathRooted(importPath)) {
				diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default,
					"Project .cylib imports must be relative; use CYBER_LIBRARY_PATH for external package roots."));
				return Path.Combine(projectDirectory, "__invalid__.cylib");
			}
			var directory = Path.GetDirectoryName(importerPath)!;
			var full = Path.GetFullPath(Path.Combine(directory, importPath));
			if (!CyberPath.IsInside(projectDirectory, full)) {
				diagnostics.Add(new CyberCompilationDiagnostic(importerPath, default,
					"A relative .cylib import cannot escape the project root; configure CYBER_LIBRARY_PATH instead."));
				return Path.Combine(projectDirectory, "__invalid__.cylib");
			}
			return full;
		}

		bool TryResolvePackageModule(string module, CyberLibraryDependency? requirement, out string path) {
			var candidates = new List<(string Path, Version Version)>();
			foreach (var root in libraryRoots) {
				var moduleRelative = module.Replace('/', Path.DirectorySeparatorChar);
				AddCandidate(Path.Combine(root, moduleRelative + ".cylib"), root);

				var versionDirectory = Path.GetFullPath(Path.Combine(root, moduleRelative));
				if (CyberPath.IsInside(root, versionDirectory) && Directory.Exists(versionDirectory)) {
					foreach (var candidate in Directory.EnumerateFiles(versionDirectory, "*.cylib",
						SearchOption.TopDirectoryOnly))
						AddCandidate(candidate, root);
					foreach (var versionSubdirectory in Directory.EnumerateDirectories(versionDirectory)) {
						var leaf = module.Split('/')[^1];
						AddCandidate(Path.Combine(versionSubdirectory, leaf + ".cylib"), root);
						AddCandidate(Path.Combine(versionSubdirectory, "package.cylib"), root);
					}
				}
			}

			IEnumerable<(string Path, Version Version)> eligible = candidates.Where(candidate => VersionAllowed(candidate.Version, requirement));
			if (project?.RefreshDependencies != true && packageLock?.TryGet(module, out var locked) == true) {
				if (locked.Source != "registry") {
					Reject($"cyber.lock source for '{module}' is '{locked.Source}', not registry");
					path = string.Empty;
					return false;
				}
				eligible = eligible.Where(candidate => candidate.Version.ToString() == locked.Version)
					.Where(candidate => string.Equals(CyberPackageLock.HashPackage(candidate.Path),
						locked.Sha256, StringComparison.OrdinalIgnoreCase));
			} else if (project?.DependencyLockMode == CyberDependencyLockMode.Frozen) {
				Reject($"--locked: module '{module}' has no lock entry");
				path = string.Empty;
				return false;
			}

			var selected = eligible.OrderByDescending(candidate => candidate.Version).ThenBy(candidate => candidate.Path, CyberPath.Comparer).FirstOrDefault();
			if (selected.Path is not null) {
				path = selected.Path;
				return true;
			}

			path = string.Empty;
			return false;

			void AddCandidate(string candidate, string root) {
				var full = Path.GetFullPath(candidate);
				if (!CyberPath.IsInside(root, full) || !File.Exists(full)) return;
				var metadata = CyberPackageIndex.Read(full);
				if (metadata.Error is not null) {
					Reject($"{full}: {metadata.Error}");
					return;
				}
				if (!string.Equals(metadata.Module, module, StringComparison.Ordinal)) return;
				if (metadata.Version is null) {
					Reject($"{full}: invalid version");
					return;
				}
				if (!candidates.Any(existing => CyberPath.Equals(existing.Path, full))) candidates.Add((full,
					metadata.Version));
			}

			void Reject(string reason) {
				if (!rejectedPackageCandidates.TryGetValue(module,
					out var reasons)) rejectedPackageCandidates[module] = reasons = [];
				if (!reasons.Contains(reason, StringComparer.Ordinal)) reasons.Add(reason);
			}

			static bool VersionAllowed(Version version, CyberLibraryDependency? requirement) {
				if (requirement is null) return true;
				if (!Version.TryParse(requirement.MinimumVersion, out var minimum) || version < minimum) return false;
				if (requirement.MaximumVersionExclusive is { Length: > 0 } maximumText
					&& Version.TryParse(maximumText, out var maximum) && version >= maximum)
					return false;
				return true;
			}
		}

	}

	private static List<string> BuildLibraryRoots(string projectDirectory) {
		var roots = new List<string>();
		Add(Path.Combine(projectDirectory, "lib"));
		Add(Path.Combine(AppContext.BaseDirectory, "libraries"));
		var configured = Environment.GetEnvironmentVariable("CYBER_LIBRARY_PATH");
		if (!string.IsNullOrWhiteSpace(configured))
			foreach (var item in configured.Split(Path.PathSeparator,
				StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
				Add(item);
		return roots;

		void Add(string root) {
			var full = Path.GetFullPath(root);
			if (!roots.Contains(full, CyberPath.Comparer)) roots.Add(full);
		}
	}

	private static bool TryNormalizePackageModule(string value, out string module) {
		module = string.Empty;
		if (string.IsNullOrWhiteSpace(value)
			|| value.StartsWith("./", StringComparison.Ordinal)
			|| value.StartsWith("../", StringComparison.Ordinal)
			|| Path.IsPathRooted(value)
			|| value.EndsWith(".cyber", StringComparison.OrdinalIgnoreCase)
			|| value.EndsWith(".cylib", StringComparison.OrdinalIgnoreCase))
			return false;
		try {
			module = NormalizeModule(value);
			return true;
		} catch (InvalidDataException) {
			return false;
		}
	}

	private static string NormalizeModule(string module) {
		var normalized = module.Replace('\\', '/').Trim().Trim('/');
		var segments = normalized.Split('/');
		if (normalized.Length == 0 || segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
			throw new InvalidDataException($"Invalid compiled library module name '{module}'.");
		return normalized;
	}

	private static string ResolveSourceImport(string importerPath, string importPath) {
		if (Path.IsPathRooted(importPath)) return Path.GetFullPath(importPath);
		var directory = Path.GetDirectoryName(importerPath)!;
		var candidate = Path.GetFullPath(Path.Combine(directory, importPath));
		if (string.IsNullOrEmpty(Path.GetExtension(candidate))) candidate += ".cyber";
		return candidate;
	}
}
