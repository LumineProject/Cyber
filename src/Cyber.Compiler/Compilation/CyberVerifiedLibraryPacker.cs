using System.Text;
using Cyber.Compiler.Infrastructure;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public static partial class CyberLibraryPacker {
	// Existing CLI and Git package entry points now share the verified builder.
	public static void PackSource(
		string module, string sourcePath, string outputPath,
		string version = CyberToolchainInfo.DefaultPackageVersion,
		string description = "",
		string minimumRuntimeVersion = CyberToolchainInfo.MinimumLumineRuntimeVersion,
		string? maximumRuntimeVersionExclusive = null) {
		var result = PackVerifiedSource(module, sourcePath, outputPath, version,
			description, minimumRuntimeVersion, maximumRuntimeVersionExclusive);
		if (!result.Success)
			throw new InvalidDataException($"CYLIB '{module}' failed semantic compilation; package was not emitted:" +
				Environment.NewLine + string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.ToString())));
	}

	/// <summary>
	/// CYLIB v1: compile a source module before shipping it. Concrete function bodies
	/// are replaced by declarations in CSRC and resolved from IRBC at import time;
	/// open generics retain their source bodies for target-side monomorphization.
	/// Unlike the former pack-source-library, this operation fails on lowering errors.
	/// </summary>
	public static CyberLowBuildResult PackVerifiedSource(
		string module, string sourcePath, string outputPath,
		string version = CyberToolchainInfo.DefaultPackageVersion,
		string description = "",
		string minimumRuntimeVersion = CyberToolchainInfo.MinimumLumineRuntimeVersion,
		string? maximumRuntimeVersionExclusive = null) {
		sourcePath = Path.GetFullPath(sourcePath);
		var source = File.ReadAllText(sourcePath);
		var parsed = CyberFrontend.Parse(source);
		if (parsed.Diagnostics.Count != 0)
			throw new InvalidDataException($"CYLIB '{module}' contains syntax errors: " +
				string.Join("; ", parsed.Diagnostics.Select(d => d.Message)));

		var directory = Path.GetDirectoryName(sourcePath)!;
		// The packaging project is compiler-owned, not a user project on disk.
		// It imports only the dependencies declared by the library's own source.
		var project = new CyberProject(
			Path.Combine(directory, ".cyber-cylib-pack.cyberproj"),
			Path.GetFileNameWithoutExtension(sourcePath),
			CyberOutputType.Library,
			sourcePath,
			"main",
			Path.Combine(directory, ".cyber-cylib-pack.dll"),
			CyberLanguageBindings.Standard,
			CyberStringDefinition.Default,
			new CyberDiagnosticOptions(),
			new CyberTargetOptions(),
			CyberOptimizationLevel.Release,
			new Dictionary<string, bool>(StringComparer.Ordinal),
			Array.Empty<CyberPackageReference>(),
			CyberSandboxOptions.Trusted,
			CyberCInteropOptions.Empty,
			CyberNativeLinkOptions.Empty,
			Array.Empty<CyberGeneratorReference>(),
			Array.Empty<CyberProjectReference>(),
			Array.Empty<string>())
		{ IsStandardLibraryBuild = true };

		var build = CyberLowCompilation.Build(project);
		if (!build.Success || build.Module is null) {
			// No package is created, even if a previous version exists at outputPath.
			if (File.Exists(outputPath)) File.Delete(outputPath);
			return build;
		}

		if (build.Module.Globals.Length != 0)
			throw new InvalidDataException($"CYLIB '{module}' contains runtime globals. IRBC v1 cannot relocate global storage; no unverified package was emitted.");

		var ir = build.Module;
		var ownedFunctions = ir.Functions
			.Where(fn => fn.DebugInfo is not null &&
				string.Equals(Path.GetFullPath(fn.DebugInfo.SourcePath), sourcePath,
					OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
			.ToArray();

		// Conditional compilation is evaluated by the compiler, not guessed from
		// source text: this view has only declarations active for the Lumine target.
		var activeSource = build.SourceGraph.Files.Single(file =>
			string.Equals(Path.GetFullPath(file.Path), sourcePath,
				OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
		var activeMembers = activeSource.SyntaxTree.Root.Members;
		var namedTypes = DeclaredTypeNames(activeMembers);
		var visibleIntegers = CyberSystemIntegerTypes.VisibleShortNames(parsed.Root.Members.OfType<ImportSyntax>());
		string Canonical(string name) => CanonicalLibraryTypeName(name, visibleIntegers, namedTypes);

		bool IsPrecompiled(string name, int parameters, bool instance) => ownedFunctions.Any(fn =>
			string.Equals(fn.DebugInfo?.DisplayName, name, StringComparison.Ordinal) &&
			fn.ParameterTypes.Length == parameters + (instance ? 1 : 0));

		var types = new List<CyberLibraryType>();
		var functions = new List<CyberLibraryFunction>();
		foreach (var member in activeMembers) {
			switch (member) {
				case TypeDeclarationSyntax type:
				{
					var metadata = ConvertType(type, allowPortableBodies: false,
						portableIr: null, mapTypeName: Canonical, allowSourceBodies: true);
					var methods = type.Members.OfType<FunctionDeclarationSyntax>().ToArray();
					var packedMethods = new List<CyberLibraryFunction>();
					for (var i = 0; i < methods.Length; i++) {
						var method = methods[i];
						var item = metadata.Functions[i];
						if (HasBody(method) && type.TypeParameters.Count == 0 &&
							method.TypeParameters.Count == 0) {
							if (!IsPrecompiled(type.Name + "." + method.Name,
								method.Parameters.Count,
								!Has(method.Modifiers, SyntaxKind.StaticKeyword)))
								throw new InvalidDataException($"CYLIB '{module}': concrete method '{type.Name}.{method.Name}' has no verified IR implementation.");
							item = item with { ImplementationKind = "portable-ir" };
						}
						packedMethods.Add(item);
					}
					// Constructors have a distinct AST node, but their verified
					// implementation is an ordinary instance IR function named
					// Type.$ctor. Persist its ABI so the consumer can link the
					// constructor without evaluating the original body again.
					foreach (var ctor in type.Members.OfType<ConstructorDeclarationSyntax>()) {
						var ctorFunction = new FunctionDeclarationSyntax(
							Array.Empty<AttributeSyntax>(), ctor.Modifiers, "$ctor",
							Array.Empty<string>(), ctor.Parameters,
							Array.Empty<GenericConstraintSyntax>(),
							new NamedTypeSyntax("void", Array.Empty<TypeSyntax>(), ctor.Span),
							ctor.ThrowsType, ctor.IsThrowable, ctor.Body, null, ctor.Span);
						var ctorMetadata = ConvertFunction(ctorFunction, allowPortableBody: false,
							portableSymbolName: type.Name + ".$ctor", portableIr: null,
							mapTypeName: Canonical, allowSourceBody: true);
						if (type.TypeParameters.Count == 0) {
							if (!IsPrecompiled(type.Name + ".$ctor", ctor.Parameters.Count, true))
								throw new InvalidDataException($"CYLIB '{module}': constructor '{type.Name}.new' has no verified IR implementation.");
							ctorMetadata = ctorMetadata with { ImplementationKind = "portable-ir" };
						}
						packedMethods.Add(ctorMetadata);
					}
					types.Add(metadata with { Functions = packedMethods });
					break;
				}
				case TypeAliasDeclarationSyntax alias:
					types.Add(ConvertTypeAlias(alias, Canonical));
					break;
				case FunctionDeclarationSyntax fn:
				{
					var metadata = ConvertFunction(fn, allowPortableBody: false,
						portableSymbolName: fn.Name, portableIr: null,
						mapTypeName: Canonical, allowSourceBody: true);
					if (HasBody(fn) && fn.TypeParameters.Count == 0) {
						if (!IsPrecompiled(fn.Name, fn.Parameters.Count, false))
							throw new InvalidDataException($"CYLIB '{module}': concrete function '{fn.Name}' has no verified IR implementation.");
						metadata = metadata with { ImplementationKind = "portable-ir" };
					}
					functions.Add(metadata);
					break;
				}
				case ImportSyntax:
				case DelegateDeclarationSyntax:
				case ImplDeclarationSyntax:
					// The importer retains declarations from the stripped template
					// surface; their bodies are not source-only executable exports.
					break;
				default:
					// Other active declarations remain in the template surface.
					break;
			}
		}

		// Do not serialize local Windows/Linux build paths into distributable IR.
		var portableFunctions = ir.Functions.Select(function => {
			var debug = function.DebugInfo;
			if (debug is not null && !debug.SourcePath.StartsWith("cylib://", StringComparison.Ordinal)
				&& string.Equals(Path.GetFullPath(debug.SourcePath), sourcePath,
					OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
				debug = debug with { SourcePath = "cylib://" + NormalizeModule(module) };
			return new CyberLowFunction(function.Name, function.ReturnType,
				function.ParameterTypes, function.ValueTypes, function.Code,
				function.IsExported, debug, function.InlineAssembly,
				function.ExecutionHint, function.NativePlacement);
		}).ToArray();
		var portableModule = new CyberLowModule(NormalizeModule(module),
			ir.Constants, ir.Strings, ir.HostImports, portableFunctions,
			ir.EntryFunction, ir.TypeMetadata, ir.Globals);

		var dependencies = parsed.Root.Members.OfType<ImportSyntax>()
			.Where(import => !string.IsNullOrWhiteSpace(import.Path)
				&& !CyberSystemIntegerTypes.IsNamespaceImport(import.Path)
				&& !CyberSystemLibraryTypes.IsNamespaceImport(import.Path))
			.Select(import => ConvertDependency(import.Path!))
			.DistinctBy(dependency => dependency.Module, StringComparer.Ordinal)
			.ToArray();

		var stripped = StripConcreteBodies(parsed.Root.Members, source, IsPrecompiled);
		var verification = CyberFrontend.Parse(stripped);
		if (verification.Diagnostics.Count != 0)
			throw new InvalidDataException($"CYLIB '{module}' template projection is invalid: " +
				string.Join("; ", verification.Diagnostics.Select(d => d.Message)));

		var manifest = new CyberLibraryManifest("cyber-library",
			CyberLibraryBinaryFormat.FormatVersion, NormalizeModule(module), version,
			description, "portable-ir-templates", "Lumine.Runtime",
			minimumRuntimeVersion, maximumRuntimeVersionExclusive);
		CyberLibraryBinaryFormat.Write(outputPath, manifest,
			new CyberLibrarySymbols(types, functions), dependencies,
			portableIr: portableModule, embeddedSource: stripped);

		// Verify actual bytes (not the in-memory module) before reporting success.
		var packaged = CyberCompiledLibrary.Load(outputPath);
		_ = packaged.LoadPortableIr();
		return build;
	}

	private static bool HasBody(FunctionDeclarationSyntax declaration) =>
		declaration.Body is not null || declaration.ExpressionBody is not null;

	private static string StripConcreteBodies(
		IReadOnlyList<MemberSyntax> declarations, string text,
		Func<string, int, bool, bool> hasIr) {
		var edits = new List<(TextSpan Span, string Replacement)>();
		void StripFunction(FunctionDeclarationSyntax fn, string qualifiedName, bool instance) {
			if (fn.TypeParameters.Count != 0 || !HasBody(fn) ||
				!hasIr(qualifiedName, fn.Parameters.Count, instance)) return;
			if (fn.Body is not null) {
				edits.Add((fn.Body.Span, ";"));
			} else if (fn.ExpressionBody is not null) {
				// The body expression span excludes the => token and trailing ';'.
				var arrow = text.LastIndexOf("=>", fn.ExpressionBody.Span.Start, StringComparison.Ordinal);
				if (arrow < fn.Span.Start)
					throw new InvalidDataException($"Cannot find expression body for '{qualifiedName}'.");
				edits.Add((TextSpan.FromBounds(arrow, fn.Span.End), ";"));
			}
		}
		void Visit(MemberSyntax member) {
			switch (member) {
				case FunctionDeclarationSyntax fn:
					StripFunction(fn, fn.Name, instance: false);
					break;
				case TypeDeclarationSyntax type when type.TypeParameters.Count == 0:
					foreach (var method in type.Members.OfType<FunctionDeclarationSyntax>())
						StripFunction(method, type.Name + "." + method.Name,
							!Has(method.Modifiers, SyntaxKind.StaticKeyword));
					foreach (var ctor in type.Members.OfType<ConstructorDeclarationSyntax>())
						if (hasIr(type.Name + ".$ctor", ctor.Parameters.Count, true))
							// Constructor syntax requires braces. The body is
							// replaced by an empty stub, never a source
							// implementation; the importer binds verified IR.
							edits.Add((ctor.Body.Span, "{}"));
					break;
				case ConditionalMemberSyntax conditional:
					foreach (var child in conditional.WhenTrue) Visit(child);
					foreach (var child in conditional.WhenFalse) Visit(child);
					break;
			}
		}
		foreach (var declaration in declarations) Visit(declaration);
		var result = new StringBuilder(text);
		foreach (var (span, replacement) in edits.OrderByDescending(edit => edit.Span.Start))
			result.Remove(span.Start, span.Length).Insert(span.Start, replacement);
		return result.ToString();
	}
}
