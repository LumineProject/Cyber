using Cyber.Compiler.Infrastructure;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public static partial class CyberLibraryPacker {
	public static void PackInterface(
		string module,
		string sourcePath,
		string outputPath,
		string version = CyberToolchainInfo.DefaultPackageVersion,
		string description = "",
		string minimumRuntimeVersion = CyberToolchainInfo.MinimumLumineRuntimeVersion,
		string? maximumRuntimeVersionExclusive = null) {
		var text = File.ReadAllText(sourcePath);
		var tree = CyberFrontend.Parse(text);
		if (tree.Diagnostics.Count != 0) {
			var first = tree.Diagnostics[0];
			var formatted = CyberDiagnosticFormatter.Format(
				new CyberCompilationDiagnostic(sourcePath, first.Span, first.Message),
				includeSourceExcerpt: true,
				_ => text);
			throw new InvalidDataException($"Cannot pack '{sourcePath}':{Environment.NewLine}{formatted}");
		}

		var visibleSystemIntegers = CyberSystemIntegerTypes.VisibleShortNames(tree.Root.Members.OfType<ImportSyntax>());
		var declaredTypeNames = DeclaredTypeNames(tree.Root.Members);
		string MapTypeName(string name) => CanonicalLibraryTypeName(name, visibleSystemIntegers, declaredTypeNames);

		var types = new List<CyberLibraryType>();
		var functions = new List<CyberLibraryFunction>();
		var dependencies = new List<CyberLibraryDependency>();
		foreach (var member in tree.Root.Members) {
			switch (member) {
				case ImportSyntax import:
					if (!string.IsNullOrWhiteSpace(import.Path)
						&& !CyberSystemIntegerTypes.IsNamespaceImport(import.Path)
						&& !CyberSystemLibraryTypes.IsNamespaceImport(import.Path))
						dependencies.Add(ConvertDependency(import.Path!));
					break;
				case TypeDeclarationSyntax type:
					types.Add(ConvertType(type, allowPortableBodies: false, portableIr: null,
						mapTypeName: MapTypeName));
					break;
				case TypeAliasDeclarationSyntax alias:
					types.Add(ConvertTypeAlias(alias, MapTypeName));
					break;
				case FunctionDeclarationSyntax fn:
					functions.Add(ConvertFunction(fn, allowPortableBody: false, portableSymbolName: fn.Name,
						portableIr: null, mapTypeName: MapTypeName));
					break;
				case ConditionalMemberSyntax:
					// Target-specific declarations are preserved in CSRC and flattened by the
					// consumer for its target. SYMB remains a target-neutral public index.
					break;
				default:
					throw new InvalidDataException($"Compiled library v2 interface cannot pack top-level {member.GetType().Name}.");
			}
		}

		var implementationKind = "portable-source";
		var manifest = new CyberLibraryManifest(
			"cyber-library",
			CyberLibraryBinaryFormat.FormatVersion,
			NormalizeModule(module),
			version,
			description,
			implementationKind,
			"Lumine.Runtime",
			minimumRuntimeVersion,
			maximumRuntimeVersionExclusive);
		var symbols = new CyberLibrarySymbols(types, functions);
		CyberLibraryBinaryFormat.Write(outputPath, manifest, symbols, dependencies, embeddedSource: text);
	}


	public static CyberLowBuildResult PackProject(
		CyberProject project,
		string module,
		string outputPath,
		string version = CyberToolchainInfo.DefaultPackageVersion,
		string description = "",
		string minimumRuntimeVersion = CyberToolchainInfo.MinimumLumineRuntimeVersion,
		string? maximumRuntimeVersionExclusive = null,
		CyberLibraryDebugMode debugMode = CyberLibraryDebugMode.None) {
		ArgumentNullException.ThrowIfNull(project);
		if (project.OutputType != CyberOutputType.Library)
			throw new InvalidDataException("pack-project-library requires outputType='library'.");
		if (project.Target.Runtime != CyberRuntimeTarget.Lumine)
			throw new InvalidDataException("Portable CYLIB IRBC project packing currently requires target.runtime='lumine'. Native target payloads belong in NATV.");
		if (!string.Equals(project.Diagnostics.ThrowsDeclarations, "required", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("Portable CYLIB ABI requires diagnostics.throwsDeclarations='required'; inferred throwable ABI is not stable enough for package boundaries.");

		var build = CyberLowCompilation.Build(project);
		if (!build.Success || build.Module is null)
			return build;
		// IRBC v1 has no global-storage section. Reject instead of emitting a
		// broken package with GlobalAddress instructions pointing at missing slots.
		if (build.Module.Globals.Length != 0)
			throw new InvalidDataException("Portable CYLIB IRBC v1 cannot package runtime global/static storage yet. Use source projects or a native package until the CYLIB global ABI is versioned.");


		var ownSources = build.SourceGraph.Files
			.Where(source => !source.Path.StartsWith("cylib://", StringComparison.Ordinal))
			.ToArray();
		var types = new List<CyberLibraryType>();
		var functions = new List<CyberLibraryFunction>();
		var declaredTypeNames = DeclaredTypeNames(ownSources.SelectMany(source => source.SyntaxTree.Root.Members));
		foreach (var source in ownSources) {
			var visibleSystemIntegers = CyberSystemIntegerTypes.VisibleShortNames(source.SyntaxTree.Root.Members.OfType<ImportSyntax>());
			string MapTypeName(string name) => CanonicalLibraryTypeName(name, visibleSystemIntegers, declaredTypeNames);

			foreach (var member in source.SyntaxTree.Root.Members) {
				switch (member) {
					case ImportSyntax:
						break;
					case TypeDeclarationSyntax type:
						types.Add(ConvertType(type, allowPortableBodies: true, portableIr: build.Module,
							mapTypeName: MapTypeName));
						break;
					case TypeAliasDeclarationSyntax alias:
						types.Add(ConvertTypeAlias(alias, MapTypeName));
						break;
					case FunctionDeclarationSyntax function:
						functions.Add(ConvertFunction(function, allowPortableBody: true,
							portableSymbolName: function.Name, build.Module, mapTypeName: MapTypeName));
						break;
					default:
						// BuildCore already reports executable/global constructs that cannot be lowered.
						break;
				}
			}
		}

		var dependencies = build.SourceGraph.Libraries
			.OrderBy(library => library.Manifest.Module, StringComparer.Ordinal)
			.Select(library => new CyberLibraryDependency(library.Manifest.Module, library.Manifest.Version))
			.ToArray();

		var manifest = new CyberLibraryManifest(
			"cyber-library",
			CyberLibraryBinaryFormat.FormatVersion,
			NormalizeModule(module),
			version,
			description,
			"portable-ir",
			"Lumine.Runtime",
			minimumRuntimeVersion,
			maximumRuntimeVersionExclusive);
		var symbols = new CyberLibrarySymbols(types, functions);
		var debugInfo = debugMode == CyberLibraryDebugMode.None
			? null
			: CyberLibraryDebugCodec.FromModule(build.Module, project.ProjectDirectory);
		var embedDebug = debugMode is CyberLibraryDebugMode.Embedded or CyberLibraryDebugMode.Both;
		CyberLibraryBinaryFormat.Write(
			outputPath,
			manifest,
			symbols,
			dependencies,
			portableIr: build.Module,
			debugInfo: embedDebug ? debugInfo : null);

		var sidecarPath = Path.ChangeExtension(Path.GetFullPath(outputPath), ".cydbg");
		if (debugMode is CyberLibraryDebugMode.Sidecar or CyberLibraryDebugMode.Both) {
			CyberLibraryDebugCodec.WriteSidecar(sidecarPath, debugInfo!, build.Module, outputPath);
		} else if (File.Exists(sidecarPath)) {
			// Never leave a stale PDB-like sidecar next to a newly produced CYLIB.
			File.Delete(sidecarPath);
		}
		return build;
	}

	public static CyberNativeBuildResult PackNativeProject(
		CyberProject project,
		string module,
		string outputPath,
		string version = CyberToolchainInfo.DefaultPackageVersion,
		string description = "",
		bool append = false) {
		ArgumentNullException.ThrowIfNull(project);
		if (project.OutputType != CyberOutputType.Library)
			throw new InvalidDataException("pack-native-library requires outputType='library'.");
		if (!project.Target.IsNativeLlvm)
			throw new InvalidDataException("pack-native-library requires target.runtime='native' and target.backend='llvm'.");

		var build = CyberNativeCompilation.Build(project);
		if (!build.Success)
			return build;

		var functions = new List<CyberLibraryFunction>();
		var ownSources = build.SourceGraph.Files.Where(source => !source.Path.StartsWith("cylib://", StringComparison.Ordinal)).ToArray();
		var declaredTypeNames = DeclaredTypeNames(ownSources.SelectMany(source => source.SyntaxTree.Root.Members));
		foreach (var source in ownSources) {
			var visibleSystemIntegers = CyberSystemIntegerTypes.VisibleShortNames(source.SyntaxTree.Root.Members.OfType<ImportSyntax>());
			string MapTypeName(string name) => CanonicalLibraryTypeName(name, visibleSystemIntegers, declaredTypeNames);

			foreach (var fn in source.SyntaxTree.Root.Members.OfType<FunctionDeclarationSyntax>()) {
				if (!Has(fn.Modifiers, SyntaxKind.ExportKeyword)) continue;
				if (fn.TypeParameters.Count != 0)
					throw new InvalidDataException($"Native package export '{fn.Name}' cannot be generic across a C ABI boundary.");
				if (Has(fn.Modifiers, SyntaxKind.AsyncKeyword) || fn.ThrowsType is not null || fn.IsThrowable)
					throw new InvalidDataException($"Native package export '{fn.Name}' cannot be async or expose throws/throwable across a C ABI boundary.");
				if (fn.Parameters.Any(parameter => parameter.PassingMode is not null))
					throw new InvalidDataException($"Native package export '{fn.Name}' must use value/raw-pointer parameters; in/ref/out/move are Cyber calling-convention features.");
				if (!IsNativeAbiType(fn.ReturnType, allowVoid: true, visibleSystemIntegers: visibleSystemIntegers,
					declaredTypeNames: declaredTypeNames) ||
					fn.Parameters.Any(parameter => !IsNativeAbiType(parameter.Type, allowVoid: false,
					visibleSystemIntegers: visibleSystemIntegers, declaredTypeNames: declaredTypeNames)))
					throw new InvalidDataException($"Native package export '{fn.Name}' currently supports fixed-width integers/floats, usize/isize and raw-pointer C ABI types only; bool/char require an explicit ABI wrapper.");

				functions.Add(new CyberLibraryFunction(
					fn.Name,
					CyberIdeSymbolCollector.RenderType(fn.ReturnType, MapTypeName),
					fn.Parameters.Select(parameter => new CyberLibraryParameter(parameter.Name, CyberIdeSymbolCollector.RenderType(parameter.Type, MapTypeName))).ToArray(),
					"pub",
					IsStatic: false,
					IsPure: Has(fn.Modifiers, SyntaxKind.PureKeyword),
					RuntimeImport: null,
					Throws: null,
					Throwable: false,
					ImplementationKind: "native"));
			}
		}

		if (functions.Count == 0)
			throw new InvalidDataException("Native package has no exported top-level functions. Mark C-ABI entry points with 'export'.");

		var dependencies = build.SourceGraph.Libraries
			.OrderBy(library => library.Manifest.Module, StringComparer.Ordinal)
			.Select(library => new CyberLibraryDependency(library.Manifest.Module, library.Manifest.Version))
			.ToArray();
		var payload = new CyberNativePayload(
			project.Target.NativePackageTargetKey,
			project.Target.NativeLibraryKind.ToString().ToLowerInvariant(),
			null,
			File.ReadAllBytes(project.OutputPath));
		var normalizedModule = NormalizeModule(module);
		var symbols = new CyberLibrarySymbols(Array.Empty<CyberLibraryType>(), functions);
		var manifest = new CyberLibraryManifest(
			"cyber-library",
			CyberLibraryBinaryFormat.FormatVersion,
			normalizedModule,
			version,
			description,
			"native-package",
			"Cyber.Native",
			CyberToolchainInfo.MinimumLumineRuntimeVersion,
			null);

		IReadOnlyList<CyberNativePayload> payloads = new[] { payload };
		if (append && File.Exists(outputPath)) {
			var existing = CyberCompiledLibrary.Load(outputPath);
			if (!string.Equals(existing.Manifest.RuntimeFramework, "Cyber.Native", StringComparison.Ordinal)
				|| !string.Equals(existing.Manifest.ImplementationKind, "native-package", StringComparison.Ordinal))
				throw new InvalidDataException("--append requires an existing native-package CYLIB.");
			if (!string.Equals(existing.Manifest.Module, normalizedModule, StringComparison.Ordinal))
				throw new InvalidDataException($"Cannot append module '{normalizedModule}' to CYLIB module '{existing.Manifest.Module}'.");
			if (!string.Equals(existing.Manifest.Version, version, StringComparison.Ordinal))
				throw new InvalidDataException($"Cannot append version '{version}' to existing CYLIB version '{existing.Manifest.Version}'.");
			if (!string.Equals(NativeApiFingerprint(existing.Symbols), NativeApiFingerprint(symbols),
				StringComparison.Ordinal))
				throw new InvalidDataException("Cannot append native payload because the exported Cyber ABI differs from the existing CYLIB interface.");
			if (!string.Equals(DependencyFingerprint(existing.Dependencies), DependencyFingerprint(dependencies),
				StringComparison.Ordinal))
				throw new InvalidDataException("Cannot append native payload because the dependency set differs from the existing CYLIB package.");

			var merged = existing.LoadNativePayloads()
				.Where(item => !(string.Equals(item.TargetTriple, payload.TargetTriple,
					StringComparison.OrdinalIgnoreCase)
					&& string.Equals(item.Format, payload.Format, StringComparison.OrdinalIgnoreCase)))
				.Concat(new[] { payload })
				.OrderBy(item => item.TargetTriple, StringComparer.OrdinalIgnoreCase)
				.ThenBy(item => item.Format, StringComparer.OrdinalIgnoreCase)
				.ToArray();
			payloads = merged;
			manifest = existing.Manifest with {
				Description = string.IsNullOrWhiteSpace(description) ? existing.Manifest.Description : description
			};
		}

		CyberLibraryBinaryFormat.Write(
			outputPath,
			manifest,
			symbols,
			dependencies,
			portableIr: null,
			nativePayloads: payloads);
		return build;
	}

	private static string NativeApiFingerprint(CyberLibrarySymbols symbols) {
		if (symbols.Types.Count != 0)
			return "types:" + string.Join(";", symbols.Types.Select(type => type.Kind + ":" + type.Name));
		return string.Join("\n", symbols.Functions
			.OrderBy(function => function.Name, StringComparer.Ordinal)
			.Select(function => string.Join("|",
				function.Name,
				function.ReturnType,
				string.Join(",", function.Parameters.Select(parameter => parameter.Type)),
				function.IsPure ? "pure" : "impure")));
	}

	private static string DependencyFingerprint(IReadOnlyList<CyberLibraryDependency> dependencies) =>
		string.Join("\n", dependencies
			.OrderBy(dependency => dependency.Module, StringComparer.Ordinal)
			.Select(dependency => string.Join("|",
				dependency.Module,
				dependency.MinimumVersion,
				dependency.MaximumVersionExclusive ?? string.Empty,
				dependency.Optional ? "optional" : "required")));

	private static bool IsNativeAbiType(
		TypeSyntax type,
		bool allowVoid,
		IReadOnlySet<string>? visibleSystemIntegers = null,
		IReadOnlySet<string>? declaredTypeNames = null) => type switch {
		NamedTypeSyntax named when named.TypeArguments.Count == 0 => CanonicalLibraryTypeName(named.Name,
			visibleSystemIntegers, declaredTypeNames) switch {
			"void" => allowVoid,
			"char8" or "char16" or "char32" or
			"i8" or "i16" or "i32" or "i64" or
			"u8" or "u16" or "u32" or "u64" or "f32" or "f64" or "isize" or "usize" => true,
			_ => false
		},
		PointerTypeSyntax => true,
		FunctionPointerTypeSyntax functionPointer =>
			functionPointer.Parameters.All(parameter => IsNativeAbiType(parameter, allowVoid: false,
				visibleSystemIntegers: visibleSystemIntegers, declaredTypeNames: declaredTypeNames))
			&& IsNativeAbiType(functionPointer.ReturnType, allowVoid: true,
				visibleSystemIntegers: visibleSystemIntegers, declaredTypeNames: declaredTypeNames),
		_ => false
	};


	private static HashSet<string> DeclaredTypeNames(IEnumerable<MemberSyntax> members) {
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var member in members) {
			switch (member) {
				case TypeDeclarationSyntax type:
					names.Add(type.Name);
					break;
				case TypeAliasDeclarationSyntax alias:
					names.Add(alias.Name);
					break;
				case DelegateDeclarationSyntax @delegate:
					names.Add(@delegate.Name);
					break;
			}
		}
		return names;
	}

	private static string CanonicalLibraryTypeName(
		string name,
		IReadOnlySet<string>? visibleSystemIntegers,
		IReadOnlySet<string>? declaredTypeNames) {
		if (!name.StartsWith("System.", StringComparison.Ordinal) && declaredTypeNames?.Contains(name) == true)
			return name;

		if (CyberSystemIntegerTypes.IsStructuralName(name)
			&& visibleSystemIntegers?.Contains(name) != true)
			throw new InvalidDataException(CyberSystemIntegerTypes.MissingImportDiagnostic(name));

		return CyberSystemIntegerTypes.CanonicalTypeName(name, visibleSystemIntegers);
	}

	public static void PackBinary(
		string outputPath,
		CyberLibraryManifest manifest,
		CyberLibrarySymbols symbols,
		IReadOnlyList<CyberLibraryDependency>? dependencies = null,
		CyberLowModule? portableIr = null,
		IReadOnlyList<CyberNativePayload>? nativePayloads = null) {
		CyberLibraryBinaryFormat.Write(outputPath, manifest, symbols, dependencies, portableIr, nativePayloads);
	}

	private static CyberLibraryDependency ConvertDependency(string importPath) {
		var normalized = importPath.Replace('\\', '/').Trim();
		if (normalized.Length == 0)
			throw new InvalidDataException("Compiled library import path cannot be empty.");
		if (Path.IsPathRooted(normalized) || normalized.StartsWith("./", StringComparison.Ordinal) ||
			normalized.StartsWith("../", StringComparison.Ordinal) || normalized.Contains("/../",
			StringComparison.Ordinal))
			throw new InvalidDataException($"Compiled library dependency '{importPath}' cannot be source-relative. Depend on a module name such as std/core instead.");
		return new CyberLibraryDependency(normalized.Trim('/'));
	}

	private static string NormalizeModule(string module) {
		var normalized = module.Replace('\\', '/').Trim().Trim('/');
		if (normalized.Length == 0 || normalized.Split('/').Any(segment => segment.Length == 0 ||
			segment is "." or ".."))
			throw new InvalidDataException($"Invalid Cyber library module name '{module}'.");
		return normalized;
	}

	private static CyberLibraryType ConvertTypeAlias(TypeAliasDeclarationSyntax alias, Func<string,
		string>? mapTypeName = null) {
		mapTypeName ??= static name => name;
		var target = CyberIdeSymbolCollector.RenderType(alias.TargetType, mapTypeName);
		if (string.IsNullOrWhiteSpace(target))
			throw new InvalidDataException($"Library type alias '{alias.Name}' requires a target type.");

		return new CyberLibraryType(
			CyberLibrarySymbolConventions.TypeAliasKind,
			alias.Name,
			Array.Empty<string>(),
			new[] {
				new CyberLibraryField(
					CyberLibrarySymbolConventions.TypeAliasTargetFieldName,
					target,
					"priv")
			},
			Array.Empty<CyberLibraryFunction>(),
			Array.Empty<CyberLibraryVariant>(),
			Visibility(alias.Modifiers));
	}

	private static CyberLibraryType ConvertType(TypeDeclarationSyntax type, bool allowPortableBodies,
		CyberLowModule? portableIr, Func<string, string>? mapTypeName = null, bool allowSourceBodies = false) {
		mapTypeName ??= static name => name;
		var fields = type.Members.OfType<FieldDeclarationSyntax>().Select(field => new CyberLibraryField(
			field.Name,
			field.Type is null ? throw new InvalidDataException($"Library field '{type.Name}.{field.Name}' requires an explicit type.") : CyberIdeSymbolCollector.RenderType(field.Type, mapTypeName),
			Visibility(field.Modifiers),
			Has(field.Modifiers, SyntaxKind.StaticKeyword),
			field.BindingKind == SyntaxKind.ConstKeyword)).ToArray();

		var functions = type.Members.OfType<FunctionDeclarationSyntax>()
			.Select(function => ConvertFunction(
				function,
				allowPortableBodies,
				$"{type.Name}.{function.Name}",
				portableIr,
				requireStaticForPortableBody: true,
				mapTypeName: mapTypeName,
				allowSourceBody: allowSourceBodies))
			.ToArray();
		var variants = type.Members.OfType<EnumVariantDeclarationSyntax>().Select(v => new CyberLibraryVariant(
			v.Name,
			v.Fields.Select(f => new CyberLibraryVariantField(f.Name, CyberIdeSymbolCollector.RenderType(f.Type, mapTypeName))).ToArray())).ToArray();

		return new CyberLibraryType(
			TypeKeyword(type.DeclarationKind),
			type.Name,
			type.TypeParameters.ToArray(),
			fields,
			functions,
			variants,
			Visibility(type.Modifiers));
	}

	private static CyberLibraryFunction ConvertFunction(
		FunctionDeclarationSyntax fn,
		bool allowPortableBody,
		string portableSymbolName,
		CyberLowModule? portableIr,
		bool requireStaticForPortableBody = false,
		Func<string, string>? mapTypeName = null,
		bool allowSourceBody = false) {
		mapTypeName ??= static name => name;
		var compilerIntrinsic = CompilerIntrinsic(fn);
		var runtimeImport = RuntimeImport(fn);
		var nativeImport = NativeImport(fn);
		var bindingCount = (compilerIntrinsic is null ? 0 : 1) + (runtimeImport is null ? 0 : 1) + (nativeImport is null ? 0 : 1);
		if (bindingCount > 1)
			throw new InvalidDataException($"Function '{portableSymbolName}' cannot combine [CompilerIntrinsic], [RuntimeImport], and [NativeImport].");
		var bindingImport = compilerIntrinsic ?? (nativeImport is null ? runtimeImport : "native.c:" + nativeImport);
		var hasBody = fn.Body is not null || fn.ExpressionBody is not null;
		if (hasBody && bindingImport is not null)
			throw new InvalidDataException($"External import '{portableSymbolName}' must not have a Cyber body.");
		if (hasBody && !allowPortableBody && !allowSourceBody)
			throw new InvalidDataException(
				$"Function '{portableSymbolName}' has a Cyber body. Interface-only packing accepts declarations/runtime bindings; use pack-source-library for source-owned code or pack-project-library/PackBinary for IRBC.");
		if (hasBody && allowPortableBody && requireStaticForPortableBody && !Has(fn.Modifiers,
			SyntaxKind.StaticKeyword))
			throw new InvalidDataException(
				$"Instance method '{portableSymbolName}' has a body, but this compiler stage only lowers static type methods into portable CYLIB IRBC.");
		if (hasBody && allowPortableBody) {
			if (portableIr is null || !portableIr.Functions.Any(function =>
					(string.Equals(function.DebugInfo?.DisplayName, portableSymbolName, StringComparison.Ordinal)
					 || string.Equals(function.Name, portableSymbolName, StringComparison.Ordinal))
					&& function.ParameterTypes.Length == fn.Parameters.Count))
				throw new InvalidDataException($"Portable function overload '{portableSymbolName}' has no matching Low IR body.");
		}

		var implementation = compilerIntrinsic is not null
			? "intrinsic"
			: bindingImport is not null
				? "runtime"
				: hasBody && allowSourceBody
					? "portable-source"
					: hasBody ? "portable-ir" : "metadata";
		return new CyberLibraryFunction(
			fn.Name,
			CyberIdeSymbolCollector.RenderType(fn.ReturnType, mapTypeName),
			fn.Parameters.Select(p => new CyberLibraryParameter(p.Name, CyberIdeSymbolCollector.RenderType(p.Type, mapTypeName))).ToArray(),
			Visibility(fn.Modifiers),
			Has(fn.Modifiers, SyntaxKind.StaticKeyword),
			Has(fn.Modifiers, SyntaxKind.PureKeyword),
			bindingImport,
			fn.ThrowsType is null ? null : CyberIdeSymbolCollector.RenderType(fn.ThrowsType, mapTypeName),
			fn.IsThrowable,
			implementation);
	}

	private static string? CompilerIntrinsic(FunctionDeclarationSyntax fn) {
		var attribute = fn.Attributes.FirstOrDefault(a => string.Equals(a.Name, "CompilerIntrinsic",
			StringComparison.Ordinal));
		if (attribute is null) return null;
		if (attribute.Arguments.Count != 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string value } ||
			string.IsNullOrWhiteSpace(value))
			throw new InvalidDataException($"[CompilerIntrinsic] on '{fn.Name}' requires one non-empty string literal.");
		return value.Trim();
	}

	private static string? RuntimeImport(FunctionDeclarationSyntax fn) {
		var attribute = fn.Attributes.FirstOrDefault(a => string.Equals(a.Name, "RuntimeImport",
			StringComparison.Ordinal));
		if (attribute is null) return null;
		if (attribute.Arguments.Count != 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string value } ||
			string.IsNullOrWhiteSpace(value))
			throw new InvalidDataException($"[RuntimeImport] on '{fn.Name}' requires one non-empty string literal.");
		return value;
	}

	private static string? NativeImport(FunctionDeclarationSyntax fn) {
		var attribute = fn.Attributes.FirstOrDefault(a => string.Equals(a.Name, "NativeImport",
			StringComparison.Ordinal));
		if (attribute is null) return null;
		if (attribute.Arguments.Count != 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string value } ||
			string.IsNullOrWhiteSpace(value))
			throw new InvalidDataException($"[NativeImport] on '{fn.Name}' requires one non-empty string literal.");
		return value;
	}

	private static bool Has(IReadOnlyList<ModifierSyntax> modifiers,
		SyntaxKind kind) => modifiers.Any(m => m.Kind == kind);
	private static string Visibility(IReadOnlyList<ModifierSyntax> modifiers) {
		if (Has(modifiers, SyntaxKind.PrivKeyword)) return "priv";
		if (Has(modifiers, SyntaxKind.ProtKeyword)) return "prot";
		if (Has(modifiers, SyntaxKind.InternKeyword)) return "intern";
		return "pub";
	}

	private static string TypeKeyword(TypeDeclarationKind kind) => kind switch {
		TypeDeclarationKind.Struct => "struct",
		TypeDeclarationKind.RefStruct => "ref struct",
		TypeDeclarationKind.Class => "class",
		TypeDeclarationKind.RefClass => "ref class",
		TypeDeclarationKind.Interface => "interface",
		TypeDeclarationKind.Enum => "enum",
		_ => throw new ArgumentOutOfRangeException(nameof(kind))
	};
}
