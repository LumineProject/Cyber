using System.Text;
using System.Numerics;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

public sealed record CyberLowBuildResult(
	CyberProject Project,
	CyberSourceGraph SourceGraph,
	CyberLowModule? Module,
	IReadOnlyList<CyberCompilationDiagnostic> Diagnostics) {
	public bool Success => Module is not null && Diagnostics.All(d => d.Severity != CyberDiagnosticSeverity.Error);
}

/// <summary>
/// First executable Cyber compilation layer. It intentionally implements a small,
/// well-defined subset while establishing the real project/import/main pipeline.
/// </summary>
public sealed partial class CyberLowCompilation {
	private readonly CyberProject _project;
	private readonly CyberSourceGraph _graph;
	private readonly List<CyberCompilationDiagnostic> _diagnostics;
	private readonly List<CyberLowValue> _constants = [];
	private readonly Dictionary<CyberLowValue, int> _constantIndexes = [];
	private readonly List<string> _strings = [];
	private readonly Dictionary<string, int> _stringIndexes = new(StringComparer.Ordinal);
	private readonly List<FunctionSymbol> _functions = [];
	private readonly List<CyberLowHostImport> _hostImports = [];
	private readonly Dictionary<string, HostFunctionSymbol> _hostFunctionsByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string,
		List<HostFunctionSymbol>> _hostFunctionOverloadsByName = new(StringComparer.Ordinal);
	// Physical/internal symbol map. Source-level overload lookup is kept separately so
	// multiple functions may share the same Cyber name without colliding in Low IR.
	private readonly Dictionary<string, FunctionSymbol> _functionsByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, List<FunctionSymbol>> _functionOverloadsByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string,
		List<GenericFunctionTemplate>> _genericFunctionsByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, FunctionSymbol> _genericFunctionSpecializations = new(StringComparer.Ordinal);
	private readonly Dictionary<string, TypeTemplateSymbol> _typesByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, TypeAliasSymbol> _typeAliasesByName = new(StringComparer.Ordinal);
	private readonly HashSet<string> _typeAliasResolutionStack = new(StringComparer.Ordinal);
	private readonly Dictionary<string, ObjectTypeSymbol> _objectTypesByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, CAbiTypeSymbol> _cAbiTypesByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string,
		List<FunctionSymbol>> _instanceMethodsByQualifiedName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, List<FunctionSymbol>> _constructorsByType = new(StringComparer.Ordinal);
	private readonly Dictionary<string, FunctionSymbol> _finalizersByType = new(StringComparer.Ordinal);
	private readonly Dictionary<string, FunctionSymbol> _propertyGettersByQualifiedName = new(StringComparer.Ordinal);
	private readonly Dictionary<string, FunctionSymbol> _propertySettersByQualifiedName = new(StringComparer.Ordinal);
	private readonly Dictionary<FunctionSymbol, FunctionSymbol> _constructorDelegations = new();
	private readonly Dictionary<string, DelegateDeclarationSyntax> _delegatesByName = new(StringComparer.Ordinal);
	private readonly List<(string FilePath, ImplDeclarationSyntax Declaration)> _implDeclarations = [];
	private readonly Dictionary<string, CyberCompiledLibrary> _librariesByVirtualPath;
	private readonly Dictionary<CyberCompiledLibrary, PrecompiledRelocationContext> _precompiledRelocations = new();
	private readonly Dictionary<int, PrecompiledFunctionRef> _pendingPrecompiled = new();
	private readonly Dictionary<string, UnionSpecialization> _unionSpecializations = new(StringComparer.Ordinal);
	private readonly Dictionary<string, ulong> _errorTypeIds = new(StringComparer.Ordinal);
	private readonly Dictionary<ulong, string> _errorTypeNamesById = new();
	private readonly Dictionary<string, HashSet<string>> _systemIntegerImportsByFile = new(CyberPath.Comparer);
	private readonly Dictionary<string, HashSet<string>> _systemLibraryImportsByFile = new(CyberPath.Comparer);
	// Cyber `const` is compile-time data, not runtime/static storage.  Keep module and
	// type-scoped constants in the semantic layer and substitute them into Low IR at use sites.
	// This deliberately avoids allocating a global slot for values which the language spec
	// requires to be compile-time evaluable.
	private readonly Dictionary<string, CompileTimeConstantSymbol> _moduleConstantsByName = new(StringComparer.Ordinal);
	private readonly Dictionary<string,
		CompileTimeConstantSymbol> _staticConstantsByQualifiedName = new(StringComparer.Ordinal);

	private CyberLowCompilation(CyberProject project, CyberSourceGraph graph) {
		_project = project;
		_graph = graph;
		_diagnostics = [.. graph.Diagnostics];
		_librariesByVirtualPath = graph.Libraries.ToDictionary(library => library.VirtualPath, StringComparer.Ordinal);
		foreach (var binding in graph.ImportAliases) {
			if (!_moduleAliasesByFile.TryGetValue(binding.ImporterPath, out var aliases))
				_moduleAliasesByFile[binding.ImporterPath] = aliases = new Dictionary<string,
					HashSet<string>>(StringComparer.Ordinal);
			if (!aliases.TryGetValue(binding.Alias, out var targets))
				aliases[binding.Alias] = targets = new HashSet<string>(CyberPath.Comparer);
			targets.Add(binding.TargetPath);
		}
		CollectSystemIntegerImports();
		CollectSystemLibraryImports();
	}

	private void CollectSystemIntegerImports() {
		var compileTime = new CyberCompileTimeEnvironment(_project);
		foreach (var source in _graph.Files) {
			foreach (var import in source.SyntaxTree.Root.Members.OfType<ImportSyntax>()) {
				if (!CyberSystemIntegerTypes.IsNamespaceImport(import.Path))
					continue;

				if (import.Condition is not null) {
					var ignoredDiagnostics = new List<CyberCompilationDiagnostic>();
					if (!compileTime.EvaluateCondition(import.Condition, source.Path, ignoredDiagnostics))
						continue;
				}

				if (!_systemIntegerImportsByFile.TryGetValue(source.Path, out var visible)) {
					visible = new HashSet<string>(StringComparer.Ordinal);
					_systemIntegerImportsByFile[source.Path] = visible;
				}

				if (import.Names.Count == 0) {
					visible.UnionWith(CyberSystemIntegerTypes.StructuralAliases.Keys);
					continue;
				}

				foreach (var name in import.Names) {
					if (CyberSystemIntegerTypes.StructuralAliases.ContainsKey(name))
						visible.Add(name);
					else
						Add(source.Path, import.Span, $"System.Integers does not export a type named '{name}'.");
				}
			}
		}
	}

	private bool CanUseSystemIntegerShortName(string filePath, string name) =>
		_systemIntegerImportsByFile.TryGetValue(filePath, out var visible) && visible.Contains(name);

	private bool IsUserProjectSource(string filePath) {
		if (_project.IsStandardLibraryBuild) return false;
		if (filePath.StartsWith("cylib://", StringComparison.Ordinal)) return false;
		try {
			var full = Path.GetFullPath(filePath);
			var root = Path.GetFullPath(_project.ProjectDirectory).TrimEnd(Path.DirectorySeparatorChar,
				Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
			return CyberPath.IsInside(_project.ProjectDirectory, full);
		} catch {
			return true;
		}
	}

	private void CollectSystemLibraryImports() {
		var compileTime = new CyberCompileTimeEnvironment(_project);
		foreach (var source in _graph.Files) {
			foreach (var import in source.SyntaxTree.Root.Members.OfType<ImportSyntax>()) {
				if (!CyberSystemLibraryTypes.TryNormalizeNamespaceImport(import.Path, out var namespaceName))
					continue;

				if (import.Condition is not null) {
					var ignoredDiagnostics = new List<CyberCompilationDiagnostic>();
					if (!compileTime.EvaluateCondition(import.Condition, source.Path, ignoredDiagnostics))
						continue;
				}

				if (!_systemLibraryImportsByFile.TryGetValue(source.Path, out var visible)) {
					visible = new HashSet<string>(StringComparer.Ordinal);
					_systemLibraryImportsByFile[source.Path] = visible;
				}

				var exports = CyberSystemLibraryTypes.Exports(namespaceName);
				if (import.Names.Count == 0) {
					foreach (var descriptor in exports) {
						visible.Add(descriptor.Name);
						foreach (var alias in descriptor.Aliases) visible.Add(alias);
					}
					continue;
				}

				foreach (var name in import.Names) {
					var descriptor = exports.FirstOrDefault(item => string.Equals(item.Name, name,
						StringComparison.Ordinal)
						|| item.Aliases.Contains(name, StringComparer.Ordinal));
					if (descriptor is null) {
						Add(source.Path, import.Span, $"{namespaceName} does not export a type named '{name}'.");
						continue;
					}
					visible.Add(name);
				}
			}
		}
	}

	private HashSet<string>? VisibleSystemLibraryNames(string filePath) =>
		_systemLibraryImportsByFile.TryGetValue(filePath, out var visible) ? visible : null;

	private bool CanUseSystemLibraryShortName(string filePath, string name) =>
		_systemLibraryImportsByFile.TryGetValue(filePath, out var visible) && visible.Contains(name);

	public static CyberLowBuildResult Build(
		CyberProject project,
		IReadOnlyDictionary<string, string>? sourceOverrides = null) {
		if (project.Generators.Count != 0)
			return CyberSourceGeneratorDriver.Build(project, sourceOverrides);
		return BuildWithoutGenerators(project, sourceOverrides);
	}

	internal static CyberLowBuildResult BuildWithoutGenerators(
		CyberProject project,
		IReadOnlyDictionary<string, string>? sourceOverrides = null) {
		var graph = CyberSourceGraph.Load(
			project.RootSource,
			project.ProjectDirectory,
			CyberStandardLibrary.RootForProject(project),
			CyberStandardLibrary.GetImplicitSources(project),
			sourceOverrides,
			project);
		var compilation = new CyberLowCompilation(project, graph);
		return compilation.BuildCore();
	}

	/// <summary>
	/// Computes compiler-authoritative aggregate layouts without lowering function bodies.
	/// This is intentionally separate from Build so an IDE/debugger can inspect object memory
	/// while unrelated script functions are still being edited.
	/// </summary>
	public static CyberTypeLayoutAnalysisResult AnalyzeTypeLayouts(
		CyberProject project,
		IReadOnlyDictionary<string, string>? sourceOverrides = null) {
		var graph = CyberSourceGraph.Load(
			project.RootSource,
			project.ProjectDirectory,
			CyberStandardLibrary.RootForProject(project),
			CyberStandardLibrary.GetImplicitSources(project),
			sourceOverrides,
			project);
		var compilation = new CyberLowCompilation(project, graph);

		if (!compilation.HasErrors()) compilation.CollectTypes();
		if (!compilation.HasErrors()) compilation.RegisterCAbiTypes();
		if (!compilation.HasErrors()) compilation.ValidateTypeAliases();
		if (!compilation.HasErrors()) compilation.RegisterCompileTimeConstants();
		if (!compilation.HasErrors()) compilation.BuildCAbiTypes();
		if (!compilation.HasErrors()) compilation.BuildObjectTypes();
		if (!compilation.HasErrors()) compilation.EvaluateRegisteredCompileTimeConstants();

		return new CyberTypeLayoutAnalysisResult(
			project,
			graph,
			compilation.CreateTypeLayouts(),
			compilation._diagnostics.ToArray());
	}

	private CyberLowBuildResult BuildCore() {
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.BindDeclarations, CollectTypes);
		if (HasErrors()) return Result(null);

		// Register every source-defined [Layout(.C)] aggregate before aliases are
		// validated. Type aliases are allowed to contain pointers/function pointers
		// to C structs/unions/enums (Vulkan typedefs do this extensively), and alias
		// validation must therefore be able to resolve those names before physical
		// aggregate layouts are calculated.
		RunPhase(CyberCompilationPhase.RegisterAbiTypes, RegisterCAbiTypes);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.ResolveTypes, ValidateTypeAliases);
		if (HasErrors()) return Result(null);

		// Register names before layout: fixed C arrays may use constant expressions
		// for their lengths. Resolve their *values* lazily, after layouts exist,
		// so sizeof/offsetof can also appear in ordinary const declarations.
		RunPhase(CyberCompilationPhase.EvaluateConstants, RegisterCompileTimeConstants);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.LayoutTypes, BuildCAbiTypes);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.LayoutTypes, BuildObjectTypes);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.EvaluateConstants, EvaluateRegisteredCompileTimeConstants);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.BindDeclarations, CollectRuntimeGlobals);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.BindFunctions, CollectFunctions);
		if (HasErrors()) return Result(null);

		RunPhase(CyberCompilationPhase.ValidateDeclarations, ValidateObjectMethods);
		if (HasErrors()) return Result(null);

		if (string.Equals(_project.Diagnostics.ThrowsDeclarations, "inferred", StringComparison.OrdinalIgnoreCase))
			RunPhase(CyberCompilationPhase.AnalyzeEffects, InferThrowableEffects);

		RunPhase(CyberCompilationPhase.AnalyzeEffects, ValidateAsyncEffects);
		if (HasErrors()) return Result(null);

		// Generic specializations form an explicit bounded work queue: lowering a call may
		// append a specialization, which is then processed in stable function-index order.
		// The hard ceiling turns runaway recursive specialization into a compiler diagnostic
		// instead of unbounded memory growth.
		const int maxLoweredFunctions = 100_000;
		var emitted = new List<CyberLowFunction>();
		using (CyberCompilationTrace.Measure(_project.Name, CyberCompilationPhase.LowerFunctions)) {
			var nextFunction = 0;
			while (nextFunction < _functions.Count) {
				if (_functions.Count > maxLoweredFunctions) {
					Add(_project.ProjectFile, default,
						$"Generic specialization limit exceeded ({maxLoweredFunctions:N0} functions). Check for recursively expanding generic instantiations.");
					break;
				}

				var symbol = _functions[nextFunction++];
				try {
					var function = symbol.Precompiled is null
						? new FunctionEmitter(this, symbol).Emit()
						: EmitPrecompiledFunction(symbol);
					if (symbol.Index != emitted.Count)
						throw new InvalidDataException($"Internal function index discontinuity for '{symbol.Name}': expected {emitted.Count}, got {symbol.Index}.");
					emitted.Add(function);
				} catch (InvalidDataException ex) {
					Add(symbol.FilePath, symbol.Declaration.Span, ex.Message);
				}
			}
		}

		// Link IRBC bodies once all normal/generic function symbols are known.
		// A packaged concrete function may call monomorphized helpers which have
		// no source-level declaration in the consuming project: import their IR
		// bodies transitively instead of recompiling the original library source.
		if (!HasErrors()) {
			try {
				LinkPrecompiledModules(emitted);
			} catch (InvalidDataException ex) {
				Add(_project.RootSource, default, ex.Message);
				return Result(null);
			}
		}

		// Interval diagnostics are evaluated after type checking/lowering so the
		// complete function set (including reachable generic instantiations) exists.
		if (!HasErrors()) AnalyzeNumericRanges();

		RunPhase(CyberCompilationPhase.ValidateDeclarations, ValidateConstructorDelegationCycles);
		if (HasErrors()) return Result(null);

		var entryFunction = CyberLowModule.NoEntryPoint;
		if (_project.OutputType == CyberOutputType.Executable)
			entryFunction = RunPhase(CyberCompilationPhase.ResolveEntryPoint, ResolveEntryPoint);

		if (HasErrors()) return Result(null);

		var module = new CyberLowModule(
			_project.Name,
			_constants.ToArray(),
			_strings.ToArray(),
			_hostImports.ToArray(),
			emitted.ToArray(),
			entryFunction,
			RunPhase(CyberCompilationPhase.BuildReflectionMetadata, BuildReflectionMetadata),
			_runtimeGlobals.Select(g => new CyberLowGlobal(GetLowGlobalName(g), g.FilePath, g.InitialValue, g.Mutable,
				g.NativePlacement, g.StorageBytes, g.InitialBytes, g.StorageAlignment)).ToArray());

		try {
			RunPhase(CyberCompilationPhase.VerifyLowIr, () => CyberLowVerifier.Verify(module));
		} catch (InvalidOperationException ex) {
			Add(_project.RootSource, default, $"Internal Low IR verification failed: {ex.Message}");
			return Result(null);
		}

		return Result(module);
	}

	private void RunPhase(CyberCompilationPhase phase, Action action) {
		using var scope = CyberCompilationTrace.Measure(_project.Name, phase);
		action();
	}

	private T RunPhase<T>(CyberCompilationPhase phase, Func<T> action) {
		using var scope = CyberCompilationTrace.Measure(_project.Name, phase);
		return action();
	}

	private void CollectTypes() {
		foreach (var source in _graph.Files) {
			foreach (var member in source.SyntaxTree.Root.Members) {
				switch (member) {
					case TypeDeclarationSyntax declaration:
						if (_typesByName.ContainsKey(declaration.Name) ||
							_delegatesByName.ContainsKey(declaration.Name) ||
							_typeAliasesByName.ContainsKey(declaration.Name)) {
							Add(source.Path, declaration.Span,
								$"Duplicate project-level type '{declaration.Name}'. Imports share one project declaration context.");
							continue;
						}
						ValidateGenericConstraintDeclaration(source.Path, declaration.TypeParameters,
							declaration.Constraints, declaration.Span);
						_typesByName.Add(declaration.Name, new TypeTemplateSymbol(source.Path, declaration));
						break;

					case TypeAliasDeclarationSyntax alias:
						if (_typesByName.ContainsKey(alias.Name) || _delegatesByName.ContainsKey(alias.Name) ||
							_typeAliasesByName.ContainsKey(alias.Name)) {
							Add(source.Path, alias.Span, $"Duplicate project-level type alias '{alias.Name}'. Imports share one project declaration context.");
							continue;
						}
						_typeAliasesByName.Add(alias.Name, new TypeAliasSymbol(source.Path, alias));
						break;

					case DelegateDeclarationSyntax @delegate:
						if (_typesByName.ContainsKey(@delegate.Name) || _delegatesByName.ContainsKey(@delegate.Name) ||
							_typeAliasesByName.ContainsKey(@delegate.Name)) {
							Add(source.Path, @delegate.Span, $"Duplicate project-level type '{@delegate.Name}'.");
							continue;
						}
						ValidateGenericConstraintDeclaration(source.Path, @delegate.TypeParameters,
							@delegate.Constraints, @delegate.Span);
						_delegatesByName.Add(@delegate.Name, @delegate);
						break;

					case ImplDeclarationSyntax impl:
						_implDeclarations.Add((source.Path, impl));
						break;
				}
			}
		}

		ValidateImplDeclarations();
	}

	private void ValidateTypeAliases() {
		foreach (var alias in _typeAliasesByName.Values)
			_ = ResolveSemanticType(alias.FilePath, alias.Declaration.TargetType, allowVoid: true);
	}

	private void RegisterCAbiTypes() {
		foreach (var template in _typesByName.Values) {
			if (!HasCLayout(template.Declaration))
				continue;
			if (template.Arity != 0) {
				Add(template.FilePath, template.Declaration.Span,
					"Generic [Layout(.C)] types are not supported until per-specialization ABI layouts and symbol identities are implemented.");
				continue;
			}

			// Registration is deliberately separate from layout construction. Aliases
			// such as `type PFN = fn*(VkUnion*) -> void` are validated before C layouts
			// are materialized, but the pointed-to C type must already be semantically
			// known at that point.
			if (_cAbiTypesByName.ContainsKey(template.Declaration.Name))
				continue;

			var kind = template.Declaration.DeclarationKind switch {
				TypeDeclarationKind.Struct => CAbiTypeKind.Struct,
				TypeDeclarationKind.Union => CAbiTypeKind.Union,
				TypeDeclarationKind.Enum => CAbiTypeKind.Enum,
				_ => (CAbiTypeKind?)null
			};
			if (kind is null) {
				Add(template.FilePath, template.Declaration.Span,
					$"[Layout(.C)] is supported only on struct, union, and enum declarations; got '{template.Declaration.DeclarationKind}'.");
				continue;
			}

			_cAbiTypesByName.Add(template.Declaration.Name, new CAbiTypeSymbol(template.FilePath, template,
				kind.Value));
		}
	}

	private void BuildCAbiTypes() {
		// Keep this idempotent for IDE/type-layout entry points and future callers.
		RegisterCAbiTypes();
		foreach (var type in _cAbiTypesByName.Values)
			BuildCAbiTypeLayout(type);
	}

	private void BuildCAbiTypeLayout(CAbiTypeSymbol type) {
		if (type.LayoutBuilt) return;
		if (type.LayoutBuilding) {
			// Recursive C aggregates are legal only through pointers. A by-value recursion
			// will be diagnosed when its storage size is requested below.
			return;
		}

		type.LayoutBuilding = true;
		var declaration = type.Declaration;
		var (pack, explicitAlignment) = ReadCAbiLayoutAttributes(type.FilePath, declaration);
		if (type.Kind == CAbiTypeKind.Enum && (pack != 0 || explicitAlignment != 0))
			Add(type.FilePath, declaration.Span,
				"C ABI enum has a fixed underlying integer alignment; [Packed]/[Pack]/[Align] apply only to C struct/union.");

		if (type.Kind == CAbiTypeKind.Enum) {
			if (declaration.BaseTypes.Count > 1)
				Add(type.FilePath, declaration.Span,
					$"C ABI enum '{type.Key}' may declare at most one underlying type.");

			var underlyingSyntax = declaration.BaseTypes.Count == 0
				? new NamedTypeSyntax("i32", [], declaration.Span)
				: declaration.BaseTypes[0];
			var underlying = ResolveSemanticType(type.FilePath, underlyingSyntax, allowVoid: false);
			if (underlying is null) {
				Add(type.FilePath, underlyingSyntax.Span,
					$"C ABI enum '{type.Key}' requires an integer underlying type such as i32 or u32.");
				type.LayoutBuilding = false;
				return;
			}

			var underlyingLowType = underlying.LowType;
			if (!IsCAbiIntegerType(underlyingLowType)) {
				Add(type.FilePath, underlyingSyntax.Span,
					$"C ABI enum '{type.Key}' requires an integer underlying type such as i32 or u32.");
				type.LayoutBuilding = false;
				return;
			}

			type.EnumUnderlyingType = underlying;
			type.Size = CAbiScalarSize(underlyingLowType);
			type.Alignment = type.Size;
			type.LayoutBuilt = true;
			type.LayoutBuilding = false;
			return;
		}

		if (declaration.BaseTypes.Count != 0)
			Add(type.FilePath, declaration.Span,
				$"C ABI {type.Kind.ToString().ToLowerInvariant()} '{type.Key}' cannot inherit from another type.");

		var size = 0;
		var maxAlignment = 1;
		foreach (var member in declaration.Members) {
			if (member is not FieldDeclarationSyntax field) {
				Add(type.FilePath, member.Span,
					$"C ABI {type.Kind.ToString().ToLowerInvariant()} '{type.Key}' may contain fields only.");
				continue;
			}
			if (field.BindingKind == SyntaxKind.ConstKeyword) {
				RejectPlacementOnUnbackedStorage(type.FilePath, field.Attributes);
				continue;
			}
			if (HasModifier(field.Modifiers, SyntaxKind.StaticKeyword)) {
				// A static const is compile-time metadata and contributes no bytes to a C aggregate.
				if (field.BindingKind == SyntaxKind.ConstKeyword) continue;
				Add(type.FilePath, field.Span,
					$"C ABI field '{type.Key}.{field.Name}' cannot use runtime static storage yet; use 'static const' for compile-time values.");
				continue;
			}
			if (field.Type is null) {
				Add(type.FilePath, field.Span, $"C ABI field '{type.Key}.{field.Name}' requires an explicit type.");
				continue;
			}
			if (type.Fields.Any(existing => string.Equals(existing.Name, field.Name, StringComparison.Ordinal))) {
				Add(type.FilePath, field.Span, $"Duplicate C ABI field '{type.Key}.{field.Name}'.");
				continue;
			}

			if (field.Initializer is not null) {
				Add(type.FilePath, field.Initializer.Span,
					$"C ABI field '{type.Key}.{field.Name}' cannot declare a runtime initializer; initialize aggregate storage explicitly.");
				continue;
			}

			if (!TryResolveCAbiFieldStorage(type, field, out var semantic, out var fieldSize, out var fieldAlignment,
				out var inlineLength))
				continue;

			// Packing caps natural field alignment; an explicit field [Align]
			// may raise it again, as in C aligned-member declarations.
			if (pack != 0) fieldAlignment = Math.Min(fieldAlignment, pack);
			fieldAlignment = Math.Max(fieldAlignment, ReadCAbiFieldAlignment(type.FilePath, field));
			maxAlignment = Math.Max(maxAlignment, fieldAlignment);
			var offset = type.Kind == CAbiTypeKind.Union ? 0 : AlignUp(size, fieldAlignment);
			type.Fields.Add(new CAbiFieldSymbol(field.Name, semantic, offset, fieldSize, fieldAlignment, inlineLength));
			size = type.Kind == CAbiTypeKind.Union
				? Math.Max(size, fieldSize)
				: checked(offset + fieldSize);
		}

		if (type.Fields.Count == 0) {
			Add(type.FilePath, declaration.Span,
				$"C ABI {type.Kind.ToString().ToLowerInvariant()} '{type.Key}' must contain at least one field.");
			type.Size = 1;
			type.Alignment = 1;
		} else {
			type.Alignment = Math.Max(maxAlignment, explicitAlignment);
			type.Size = AlignUp(size, type.Alignment);
		}

		type.LayoutBuilt = true;
		type.LayoutBuilding = false;
	}

	private bool TryResolveCAbiFieldStorage(
		CAbiTypeSymbol owner,
		FieldDeclarationSyntax field,
		out ResolvedType semantic,
		out int size,
		out int alignment,
		out int inlineArrayLength) {
		inlineArrayLength = 0;
		var syntax = field.Type!;
		if (syntax is ArrayTypeSyntax array && array.Length is not null) {
			if (!TryEvaluatePositiveArrayLength(owner.FilePath, array.Length, out inlineArrayLength)) {
				Add(owner.FilePath, array.Length.Span,
					$"Inline C array '{owner.Key}.{field.Name}' requires a positive integer compile-time length.");
				semantic = new ResolvedType(CyberLowType.Ptr, "invalid");
				size = alignment = 1;
				return false;
			}

			var element = ResolveSemanticType(owner.FilePath, array.ElementType, allowVoid: false);
			if (element is null) {
				semantic = new ResolvedType(CyberLowType.Ptr, "invalid");
				size = alignment = 1;
				return false;
			}
			if (!TryGetCAbiStorage(element, owner, field.Span, out var elementSize, out alignment)) {
				semantic = element;
				size = 1;
				return false;
			}
			if ((long)elementSize * inlineArrayLength > 64L * 1024 * 1024) {
				Add(owner.FilePath, field.Span,
					$"Inline C array '{owner.Key}.{field.Name}' exceeds the 64 MiB aggregate storage limit.");
				semantic = element;
				size = 1;
				return false;
			}
			size = checked(elementSize * inlineArrayLength);
			semantic = new ResolvedType(CyberLowType.Ptr, $"{element.Key}[{inlineArrayLength}]", ElementType: element);
			return true;
		}

		semantic = ResolveSemanticType(owner.FilePath, syntax, allowVoid: false)
			?? new ResolvedType(CyberLowType.Ptr, "invalid");
		if (semantic.Key == "invalid") {
			size = alignment = 1;
			return false;
		}
		return TryGetCAbiStorage(semantic, owner, field.Span, out size, out alignment);
	}

	private bool TryGetCAbiStorage(ResolvedType semantic, CAbiTypeSymbol owner, TextSpan span, out int size,
		out int alignment) {
		if (semantic.CAbiType is { } aggregate && aggregate.Kind is CAbiTypeKind.Struct or CAbiTypeKind.Union) {
			if (aggregate.LayoutBuilding && !aggregate.LayoutBuilt) {
				Add(owner.FilePath, span,
					$"C ABI aggregate '{owner.Key}' contains '{aggregate.Key}' recursively by value. Recursive C aggregates must use a pointer field.");
				size = alignment = 1;
				return false;
			}
			BuildCAbiTypeLayout(aggregate);
			size = aggregate.Size;
			alignment = aggregate.Alignment;
			return true;
		}

		if (semantic.CAbiType is { Kind: CAbiTypeKind.Enum } cEnum) {
			BuildCAbiTypeLayout(cEnum);
			size = cEnum.Size;
			alignment = cEnum.Alignment;
			return true;
		}

		if (semantic.LowType == CyberLowType.Void) {
			Add(owner.FilePath, span, $"C ABI field in '{owner.Key}' cannot have type void.");
			size = alignment = 1;
			return false;
		}

		size = CAbiScalarSize(semantic.LowType);
		alignment = size;
		return true;
	}

	private static bool IsCAbiIntegerType(CyberLowType type) => type is
		CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or
		CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or
		CyberLowType.Isize or CyberLowType.Usize;

	private int CAbiScalarSize(CyberLowType type) => type switch {
		CyberLowType.Bool or CyberLowType.I8 or CyberLowType.U8 => 1,
		CyberLowType.I16 or CyberLowType.U16 => 2,
		CyberLowType.I32 or CyberLowType.U32 or CyberLowType.F32 => 4,
		CyberLowType.I64 or CyberLowType.U64 or CyberLowType.F64 => 8,
		CyberLowType.Isize or CyberLowType.Usize or CyberLowType.Ptr => TargetPointerSizeBytes(),
		_ => 1
	};

	internal int TargetPointerSizeBytes() => CyberTargetDataModel.PointerBytes(_project.Target);

	private bool TryEvaluatePositiveArrayLength(string filePath, ExpressionSyntax expression, out int value) {
		value = 0;
		var evaluated = EvaluateConstantExpression(filePath, expression, null);
		if (evaluated?.Scalar is not { } number || number.Type is not (
				CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
				or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64
				or CyberLowType.Isize or CyberLowType.Usize)
			|| number.Bits is < 1 or > int.MaxValue)
			return false;
		value = (int)number.Bits;
		return true;
	}

	private static bool HasAttribute(TypeDeclarationSyntax declaration, string name) =>
		declaration.Attributes.Any(attribute => string.Equals(attribute.Name, name, StringComparison.Ordinal));

	private static bool HasCLayout(TypeDeclarationSyntax declaration) {
		foreach (var attribute in declaration.Attributes) {
			if (!string.Equals(attribute.Name, "Layout", StringComparison.Ordinal) || attribute.Arguments.Count != 1)
				continue;
			var isC = attribute.Arguments[0] switch {
				ContextualNameExpressionSyntax contextual => string.Equals(contextual.Name, "C",
					StringComparison.OrdinalIgnoreCase),
				NameExpressionSyntax name => string.Equals(name.Name, "C", StringComparison.OrdinalIgnoreCase),
				LiteralExpressionSyntax { Value: string text } => string.Equals(text, "C",
					StringComparison.OrdinalIgnoreCase),
				_ => false
			};
			if (isC) return true;
		}
		return false;
	}

	private void BuildObjectTypes() {
		// Non-generic object/value layouts are registered eagerly. Generic layouts are
		// materialized lazily by GetOrCreateObjectTypeSpecialization when a closed type
		// when a closed source-defined generic type is referenced. This keeps the compiler
		// responsible for the generic ABI only; library type implementations stay in Cyber source.
		foreach (var template in _typesByName.Values) {
			if (template.Arity != 0) continue;
			// [Layout(.C)] aggregates belong exclusively to the C ABI layout model.
			// Registering them as ordinary Cyber structs as well creates duplicate
			// exported layouts with different offsets/sizes and misleading type ids.
			if (_cAbiTypesByName.ContainsKey(template.Declaration.Name)) continue;
			if (template.Declaration.DeclarationKind is not (TypeDeclarationKind.Class or TypeDeclarationKind.RefClass or TypeDeclarationKind.Struct or TypeDeclarationKind.RefStruct or TypeDeclarationKind.Interface))
				continue;
			_objectTypesByName.Add(template.Declaration.Name, new ObjectTypeSymbol(
				template.FilePath,
				template,
				managedByProfile: _project.Sandbox.ManagedClassesByDefault && template.Declaration.DeclarationKind == TypeDeclarationKind.Class));
		}

		foreach (var objectType in _objectTypesByName.Values.ToArray())
			BuildObjectLayout(objectType);

		var ids = new Dictionary<ulong, string>();
		foreach (var objectType in _objectTypesByName.Values.Where(type => !type.IsInterface)) {
			if (ids.TryGetValue(objectType.TypeId, out var other) && !string.Equals(other, objectType.Key,
				StringComparison.Ordinal))
				Add(objectType.FilePath, objectType.Template.Declaration.Span,
					$"Stable object type-id collision between '{other}' and '{objectType.Key}' (0x{objectType.TypeId:x16}).");
			else
				ids[objectType.TypeId] = objectType.Key;
		}
	}

	private ObjectTypeSymbol? GetOrCreateObjectTypeSpecialization(
		string filePath,
		TypeTemplateSymbol template,
		ResolvedType[] arguments,
		string key,
		TextSpan span) {
		if (_objectTypesByName.TryGetValue(key, out var existing))
			return existing;

		if (template.Declaration.DeclarationKind is not (TypeDeclarationKind.Class or TypeDeclarationKind.RefClass or TypeDeclarationKind.Struct or TypeDeclarationKind.RefStruct or TypeDeclarationKind.Interface)) {
			Add(filePath, span, $"Generic type '{key}' is not an object/value-layout type.");
			return null;
		}

		if (template.Arity != arguments.Length) {
			Add(filePath, span, $"Generic type '{template.Declaration.Name}' expects {template.Arity} type argument(s), got {arguments.Length}.");
			return null;
		}

		var substitutions = new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
		for (var i = 0; i < arguments.Length; i++)
			substitutions[template.Declaration.TypeParameters[i]] = arguments[i];

		var objectType = new ObjectTypeSymbol(
			template.FilePath,
			template,
			key,
			substitutions,
			managedByProfile: _project.Sandbox.ManagedClassesByDefault && template.Declaration.DeclarationKind == TypeDeclarationKind.Class);
		_objectTypesByName.Add(key, objectType);

		// Register first, then build: recursive layouts such as Node<T>* can resolve the
		// same closed specialization without recursing forever.
		BuildObjectLayout(objectType);
		CollectSpecializedTypeFunctions(objectType);
		return objectType;
	}

	private void BuildObjectLayout(ObjectTypeSymbol objectType) {
		if (objectType.LayoutBuilt) return;
		if (objectType.LayoutBuilding) {
			Add(objectType.FilePath, objectType.Template.Declaration.Span,
				$"Inheritance cycle detected at '{objectType.Key}'.");
			return;
		}

		objectType.LayoutBuilding = true;
		var declaration = objectType.Template.Declaration;
		ObjectTypeSymbol? concreteBase = null;

		if (!objectType.IsInterface && objectType.IsAbstract && objectType.IsSealed)
			Add(objectType.FilePath, declaration.Span,
				$"Object type '{objectType.Key}' cannot be both abstract and sealed.");
		if (objectType.IsValueStruct && declaration.BaseTypes.Any(baseType =>
			ResolveSemanticType(objectType.FilePath, baseType, allowVoid: false, objectType.TypeSubstitutions)?.ObjectType is { IsInterface: false }))
			Add(objectType.FilePath, declaration.Span,
				$"Value type '{objectType.Key}' cannot inherit a concrete class; only interfaces are permitted.");

		IEnumerable<TypeSyntax> baseTypes = declaration.BaseTypes;
		foreach (var baseSyntax in baseTypes) {
			var candidate = ResolveSemanticType(objectType.FilePath, baseSyntax, allowVoid: false,
				objectType.TypeSubstitutions)?.ObjectType;
			if (candidate is null) {
				Add(objectType.FilePath, baseSyntax.Span,
					$"Object-model base '{DescribeType(baseSyntax)}' must resolve to a class/ref class/interface declared in Cyber source.");
				continue;
			}

			if (objectType.IsInterface) {
				if (!candidate.IsInterface)
					Add(objectType.FilePath, baseSyntax.Span,
						$"Interface '{objectType.Key}' can inherit only interfaces, not '{candidate.Key}'.");
				else
					objectType.Interfaces.Add(candidate);
				continue;
			}

			if (candidate.IsInterface) {
				objectType.Interfaces.Add(candidate);
				continue;
			}

			if (objectType.IsValueStruct) {
				// Diagnostic was emitted above; do not put class storage into a value layout.
				continue;
			}

			if (concreteBase is not null) {
				Add(objectType.FilePath, baseSyntax.Span,
					$"Type '{objectType.Key}' may have only one concrete base class.");
				continue;
			}
			concreteBase = candidate;
		}

		if (concreteBase is not null) {
			if (concreteBase.IsSealed)
				Add(objectType.FilePath, declaration.Span,
					$"Object type '{objectType.Key}' cannot derive from sealed base '{concreteBase.Key}'.");
			if (!objectType.IsManaged && concreteBase.IsManaged)
				Add(objectType.FilePath, declaration.Span,
					$"manual class '{objectType.Key}' cannot derive from managed class '{concreteBase.Key}'. Use 'ref class' or a managed script profile.");

			BuildObjectLayout(concreteBase);
			objectType.BaseType = concreteBase;
			objectType.Fields.AddRange(concreteBase.Fields);
			objectType.Size = concreteBase.Size;
			objectType.Alignment = concreteBase.Alignment;
		} else if (!objectType.IsInterface) {
			// Classes carry a stable u64 dynamic type-id header on every target.
			// Value structs are headerless and derive alignment from their fields.
			objectType.Size = objectType.HasObjectHeader ? 8 : 0;
			objectType.Alignment = objectType.HasObjectHeader ? 8 : 1;
		} else {
			objectType.Size = 0;
			objectType.Alignment = 1;
		}

		foreach (var iface in objectType.Interfaces)
			BuildObjectLayout(iface);

		if (!objectType.IsInterface) {
			foreach (var field in declaration.Members.OfType<FieldDeclarationSyntax>()) {
				if (HasModifier(field.Modifiers, SyntaxKind.StaticKeyword)) {
					// `static const` is compile-time only and therefore is intentionally absent from
					// the instance object layout. Runtime `static var/let` remains a separate storage ABI.
					if (field.BindingKind == SyntaxKind.ConstKeyword) continue;
					// Static storage belongs to the module rather than the instance
					// layout; CollectRuntimeGlobals binds the declaration separately.
					continue;
				}
				if (field.BindingKind == SyntaxKind.ConstKeyword) {
					Add(objectType.FilePath, field.Span,
						$"Instance const field '{objectType.Key}.{field.Name}' is not valid; use a static const once static storage is enabled.");
					continue;
				}
				if (field.Type is null) {
					Add(objectType.FilePath, field.Span,
						$"Instance field '{objectType.Key}.{field.Name}' requires an explicit type so object layout is deterministic.");
					continue;
				}
				if (objectType.Fields.Any(existing => string.Equals(existing.Name, field.Name,
					StringComparison.Ordinal))) {
					Add(objectType.FilePath, field.Span,
						$"Field '{field.Name}' hides an inherited/duplicate field in '{objectType.Key}'. Field hiding is not allowed in the 0.10 layout ABI.");
					continue;
				}

				var type = ResolveSemanticType(objectType.FilePath, field.Type, allowVoid: false,
					objectType.TypeSubstitutions);
				if (type is null) continue;
				if (type.IsReference) {
					Add(objectType.FilePath, field.Span,
						$"Checked reference field '{objectType.Key}.{field.Name}' could outlive its borrow. Store an owning/reference-like value instead.");
					continue;
				}
				var size = SemanticStorageSize(type);
				var alignment = SemanticStorageAlignment(type);
				var offset = AlignUp(objectType.Size, alignment);
				objectType.Alignment = Math.Max(objectType.Alignment, alignment);
				objectType.Fields.Add(new ObjectFieldSymbol(
					field.Name,
					type,
					offset,
					field.BindingKind == SyntaxKind.VarKeyword && !objectType.IsReadOnlyValueStruct,
					true,
					false,
					objectType.Key,
					field.Initializer));
				objectType.Size = checked(offset + size);
			}

			foreach (var property in declaration.Members.OfType<PropertyDeclarationSyntax>()) {
				// Preserve the existing 0.10 behavior for static/computed/custom-accessor
				// properties. Only storage-backed auto-properties join the object ABI here.
				if (HasModifier(property.Modifiers, SyntaxKind.StaticKeyword)) continue;
				if (property.ExpressionBody is not null || property.Getter is not null ||
					property.Setter is not null) continue;
				if (!property.AutoGetter && !property.AutoSetter)
					continue;
				if (objectType.Fields.Any(existing => string.Equals(existing.Name, property.Name,
					StringComparison.Ordinal))) {
					Add(objectType.FilePath, property.Span,
						$"Property '{property.Name}' hides an inherited/duplicate data member in '{objectType.Key}'. Member hiding is not allowed in the 0.10 layout ABI.");
					continue;
				}

				var type = ResolveSemanticType(objectType.FilePath, property.Type, allowVoid: false,
					objectType.TypeSubstitutions);
				if (type is null) continue;
				if (type.IsReference) {
					Add(objectType.FilePath, property.Span,
						$"Checked reference auto-property '{objectType.Key}.{property.Name}' could outlive its borrow. Store an owning/reference-like value instead.");
					continue;
				}
				var size = SemanticStorageSize(type);
				var alignment = SemanticStorageAlignment(type);
				var offset = AlignUp(objectType.Size, alignment);
				objectType.Alignment = Math.Max(objectType.Alignment, alignment);
				objectType.Fields.Add(new ObjectFieldSymbol(
					property.Name,
					type,
					offset,
					property.AutoSetter && !objectType.IsReadOnlyValueStruct,
					property.AutoGetter,
					true,
					objectType.Key,
					null));
				objectType.Size = checked(offset + size);
			}
			if (objectType.IsValueStruct && objectType.Size == 0) objectType.Size = 1;
			objectType.Size = AlignUp(objectType.Size, Math.Max(1, objectType.Alignment));
		}

		objectType.LayoutBuilding = false;
		objectType.LayoutBuilt = true;
	}


	private void RegisterCompileTimeConstants() {
		// First register every declaration so constants may reference declarations that
		// appear later in the same project/source graph. Evaluation is deliberately lazy
		// and cycle-checked in the second pass.
		foreach (var source in _graph.Files) {
			foreach (var member in source.SyntaxTree.Root.Members) {
				if (member is FieldDeclarationSyntax field && field.BindingKind == SyntaxKind.ConstKeyword) {
					RegisterCompileTimeConstant(source.Path, null, field);
					continue;
				}

				if (member is not TypeDeclarationSyntax type) continue;
				foreach (var typeField in type.Members.OfType<FieldDeclarationSyntax>()) {
					if (typeField.BindingKind != SyntaxKind.ConstKeyword || !HasModifier(typeField.Modifiers,
						SyntaxKind.StaticKeyword))
						continue;
					RegisterCompileTimeConstant(source.Path, type.Name, typeField);
				}
			}
		}

	}

	private void EvaluateRegisteredCompileTimeConstants() {
		foreach (var symbol in _moduleConstantsByName.Values.Concat(_staticConstantsByQualifiedName.Values))
			_ = EvaluateCompileTimeConstant(symbol);
	}

	private void RegisterCompileTimeConstant(string filePath, string? ownerType, FieldDeclarationSyntax declaration) {
		if (declaration.Initializer is null) {
			Add(filePath, declaration.Span, $"Compile-time constant '{(ownerType is null ? declaration.Name : ownerType + "." + declaration.Name)}' requires an initializer.");
			return;
		}

		var symbol = new CompileTimeConstantSymbol(filePath, ownerType, declaration);
		if (ownerType is null) {
			if (_moduleConstantsByName.ContainsKey(declaration.Name)) {
				Add(filePath, declaration.Span,
					$"Duplicate project-level constant '{declaration.Name}'. Imports share one project declaration context.");
				return;
			}
			if (_typesByName.ContainsKey(declaration.Name) || _delegatesByName.ContainsKey(declaration.Name) ||
				_typeAliasesByName.ContainsKey(declaration.Name)) {
				Add(filePath, declaration.Span,
					$"Project-level constant '{declaration.Name}' conflicts with an existing type/delegate/type-alias name.");
				return;
			}
			_moduleConstantsByName.Add(declaration.Name, symbol);
			return;
		}

		var qualified = ownerType + "." + declaration.Name;
		if (_staticConstantsByQualifiedName.ContainsKey(qualified)) {
			Add(filePath, declaration.Span, $"Duplicate static constant '{qualified}'.");
			return;
		}
		_staticConstantsByQualifiedName.Add(qualified, symbol);
	}

	internal bool TryGetModuleConstant(string name, out CompileTimeConstantSymbol symbol) =>
		_moduleConstantsByName.TryGetValue(name, out symbol!);

	internal bool TryGetStaticConstant(string ownerType, string name, out CompileTimeConstantSymbol symbol) =>
		_staticConstantsByQualifiedName.TryGetValue(ownerType + "." + name, out symbol!);

	internal CompileTimeConstantValue? EvaluateCompileTimeConstant(CompileTimeConstantSymbol symbol) {
		if (symbol.Evaluated) return symbol.Value;
		if (symbol.Evaluating) {
			Add(symbol.FilePath, symbol.Declaration.Span,
				$"Cyclic compile-time constant dependency detected at '{symbol.QualifiedName}'.");
			return null;
		}

		symbol.Evaluating = true;
		try {
			ResolvedType? expected = null;
			if (symbol.Declaration.Type is not null) {
				expected = ResolveSemanticType(symbol.FilePath, symbol.Declaration.Type, allowVoid: false);
				if (expected is null) return null;
				if (!IsCompileTimeConstantType(expected)) {
					Add(symbol.FilePath, symbol.Declaration.Type.Span,
						$"Constant '{symbol.QualifiedName}' has unsupported compile-time type '{expected.Key}'. Const currently supports bool, integer, floating-point, char, string, and null pointer/reference values.");
					return null;
				}
			}

			var value = EvaluateConstantExpression(symbol.FilePath, symbol.Declaration.Initializer!, expected,
				symbol.OwnerType);
			if (value is null) return null;
			if (expected is not null && !ConstantTypesCompatible(expected, value.Value.Type)) {
				Add(symbol.FilePath, symbol.Declaration.Initializer!.Span,
					$"Constant '{symbol.QualifiedName}' type mismatch: expected '{expected.Key}', got '{value.Value.Type.Key}'.");
				return null;
			}

			var final = expected is null || string.Equals(expected.Key, value.Value.Type.Key, StringComparison.Ordinal)
				? value.Value
				: value.Value with { Type = expected };
			symbol.Value = final;
			symbol.Evaluated = true;
			return final;
		} finally {
			symbol.Evaluating = false;
		}
	}

	private CompileTimeConstantValue? EvaluateConstantExpression(string filePath, ExpressionSyntax expression,
		ResolvedType? expected, string? ownerType = null) {
		try {
			return expression switch {
				OverflowModeExpressionSyntax mode => EvaluateOverflowModeConstant(filePath, mode, expected, ownerType),
				ParenthesizedExpressionSyntax parenthesized => EvaluateConstantExpression(filePath,
					parenthesized.Expression, expected, ownerType),
				LiteralExpressionSyntax literal => EvaluateConstantLiteral(filePath, literal, expected),
				NameExpressionSyntax name => EvaluateConstantName(filePath, name, expected, ownerType),
				MemberAccessExpressionSyntax member => EvaluateConstantMember(filePath, member, expected, ownerType),
				UnaryExpressionSyntax unary => EvaluateConstantUnary(filePath, unary, expected, ownerType),
				BinaryExpressionSyntax binary => EvaluateConstantBinary(filePath, binary, expected, ownerType),
				CastExpressionSyntax cast => EvaluateConstantCast(filePath, cast, ownerType),
				CallExpressionSyntax call when IsLayoutQuery(call) => EvaluateLayoutQuery(filePath, call),
				CallExpressionSyntax call => EvaluateConstantCall(filePath, call, expected, ownerType),
				ConditionalExpressionSyntax conditional => EvaluateConstantConditional(filePath, conditional, expected,
					ownerType),
				_ => ConstantError(filePath, expression.Span,
					$"Expression '{expression.GetType().Name}' is not allowed in a compile-time const initializer. Use literals, other constants, arithmetic/bitwise/logical operators, comparisons, or explicit numeric casts.")
			};
		} catch (Exception ex) when (ex is OverflowException or DivideByZeroException or InvalidDataException or FormatException) {
			return ConstantError(filePath, expression.Span, $"Invalid compile-time constant expression: {ex.Message}");
		}
	}

	private CompileTimeConstantValue? EvaluateConstantLiteral(string filePath, LiteralExpressionSyntax literal,
		ResolvedType? expected) {
		if (literal.Value is null) {
			if (expected is null || expected.LowType != CyberLowType.Ptr || !expected.IsNullable)
				return ConstantError(filePath, literal.Span,
					"null const requires an explicit nullable pointer/reference type.");
			return new CompileTimeConstantValue(expected, CyberLowValue.Ptr(0), null);
		}

		if (literal.Value is bool boolean) {
			var type = expected ?? new ResolvedType(CyberLowType.Bool, "bool");
			if (type.LowType != CyberLowType.Bool)
				return ConstantError(filePath, literal.Span, $"Boolean literal cannot initialize const '{type.Key}'.");
			return new CompileTimeConstantValue(type, CyberLowValue.Bool(boolean), null);
		}

		if (literal.Value is string text) {
			var type = expected ?? ResolveSemanticType(filePath, new NamedTypeSyntax("string", [], literal.Span),
				allowVoid: false);
			if (type is null) return null;
			if (!string.Equals(type.Key, "string", StringComparison.Ordinal))
				return ConstantError(filePath, literal.Span, $"String literal cannot initialize const '{type.Key}'.");
			return new CompileTimeConstantValue(type, null, text);
		}

		if (literal.Value is uint character && literal.Text.StartsWith('\'')) {
			var type = expected ?? ResolveSemanticType(filePath, new NamedTypeSyntax("char", [], literal.Span),
				allowVoid: false)
				?? new ResolvedType(CyberLowType.U32, "char");
			if (type.LowType != CyberLowType.U32)
				return ConstantError(filePath, literal.Span,
					$"Character literal cannot initialize const '{type.Key}'.");
			return new CompileTimeConstantValue(type, CyberLowValue.U32(character), null);
		}

		var requested = expected is not null &&
			IsConstantNumericType(expected.LowType) ? expected.LowType : (CyberLowType?)null;
		var numeric = CreateCompileTimeNumericValue(literal, requested);
		var semantic = expected ?? new ResolvedType(numeric.Type, ConstantLowTypeKey(numeric.Type));
		return new CompileTimeConstantValue(semantic, numeric, null);
	}

	private CompileTimeConstantValue? EvaluateConstantName(string filePath, NameExpressionSyntax name,
		ResolvedType? expected, string? ownerType) {
		var local = FindConstEvalLocal(name.Name);
		if (local is not null) {
			if (expected is not null && !ConstantTypesCompatible(expected, local.Value.Type))
				return ConstantError(filePath, name.Span,
					$"Compile-time local '{name.Name}' has type '{local.Value.Type.Key}', expected '{expected.Key}'.");
			return local;
		}
		CompileTimeConstantSymbol? symbol = null;
		if (ownerType is not null)
			_staticConstantsByQualifiedName.TryGetValue(ownerType + "." + name.Name, out symbol);
		if (symbol is null)
			_moduleConstantsByName.TryGetValue(name.Name, out symbol);
		if (symbol is null)
			return ConstantError(filePath, name.Span, $"Unknown compile-time constant '{name.Name}'.");
		var value = EvaluateCompileTimeConstant(symbol);
		if (value is null) return null;
		if (expected is not null && !ConstantTypesCompatible(expected, value.Value.Type))
			return ConstantError(filePath, name.Span,
				$"Constant '{name.Name}' has type '{value.Value.Type.Key}', expected '{expected.Key}'.");
		return value;
	}

	private CompileTimeConstantValue? EvaluateConstantMember(string filePath, MemberAccessExpressionSyntax member,
		ResolvedType? expected, string? ownerType) {
		if (member.NullConditional || member.Target is not NameExpressionSyntax owner)
			return ConstantError(filePath, member.Span,
				"Compile-time const member access requires a static type constant such as Type.Name.");

		if (_staticConstantsByQualifiedName.TryGetValue(owner.Name + "." + member.Member, out var symbol)) {
			var value = EvaluateCompileTimeConstant(symbol);
			if (value is null) return null;
			if (expected is not null && !ConstantTypesCompatible(expected, value.Value.Type))
				return ConstantError(filePath, member.Span,
					$"Constant '{owner.Name}.{member.Member}' has type '{value.Value.Type.Key}', expected '{expected.Key}'.");
			return value;
		}

		if (_cAbiTypesByName.TryGetValue(owner.Name, out var cEnum) && cEnum.Kind == CAbiTypeKind.Enum) {
			BuildCAbiTypeLayout(cEnum);
			if (TryGetCAbiEnumConstant(cEnum, member.Member, out var enumValue))
				return new CompileTimeConstantValue(new ResolvedType(enumValue.Type, cEnum.Key, CAbiType: cEnum),
					enumValue, null);
		}

		return ConstantError(filePath, member.Span,
			$"Unknown static compile-time constant '{owner.Name}.{member.Member}'.");
	}

	private CompileTimeConstantValue? EvaluateConstantUnary(string filePath, UnaryExpressionSyntax unary,
		ResolvedType? expected, string? ownerType) {
		// Signed minimum literals are parsed as unary '-' + an unsigned magnitude token.
		// Accept the one-extra magnitude (e.g. 2147483648 for i32) before the positive
		// literal range check, exactly as a systems language is expected to do.
		if (unary.OperatorKind == SyntaxKind.MinusToken && unary.Operand is LiteralExpressionSyntax numericLiteral
			&& TryCreateNegativeIntegerLiteral(numericLiteral, expected?.LowType, out var negativeLiteral)) {
			var type = expected ?? new ResolvedType(negativeLiteral.Type, ConstantLowTypeKey(negativeLiteral.Type));
			return new CompileTimeConstantValue(type, negativeLiteral, null);
		}

		var operandExpected = unary.OperatorKind == SyntaxKind.BangToken ? new ResolvedType(CyberLowType.Bool,
			"bool") : expected;
		var operand = EvaluateConstantExpression(filePath, unary.Operand, operandExpected, ownerType);
		if (operand is null || operand.Value.Scalar is null)
			return ConstantError(filePath, unary.Span, "Unary compile-time operators require a scalar const value.");
		var value = operand.Value.Scalar.Value;

		return unary.OperatorKind switch {
			SyntaxKind.PlusToken when IsConstantNumericType(value.Type) => operand,
			SyntaxKind.MinusToken when value.Type is CyberLowType.F32 => new CompileTimeConstantValue(operand.Value.Type, CyberLowValue.F32(-BitConverter.UInt32BitsToSingle((uint)value.Bits)), null),
			SyntaxKind.MinusToken when value.Type is CyberLowType.F64 => new CompileTimeConstantValue(operand.Value.Type, CyberLowValue.F64(-BitConverter.Int64BitsToDouble(unchecked((long)value.Bits))), null),
			SyntaxKind.MinusToken when IsConstantSignedIntegerType(value.Type) => new CompileTimeConstantValue(operand.Value.Type, NormalizeIntegerConstant(value.Type, unchecked((ulong)-ConstantAsSigned(value))), null),
			SyntaxKind.BangToken when value.Type == CyberLowType.Bool => new CompileTimeConstantValue(new ResolvedType(CyberLowType.Bool, "bool"), CyberLowValue.Bool(value.Bits == 0), null),
			SyntaxKind.TildeToken when IsConstantIntegerType(value.Type) => new CompileTimeConstantValue(operand.Value.Type, NormalizeIntegerConstant(value.Type, ~value.Bits), null),
			_ => ConstantError(filePath, unary.Span,
				$"Unary operator '{unary.OperatorKind}' is not valid for compile-time const type '{operand.Value.Type.Key}'.")
		};
	}

	private CompileTimeConstantValue? EvaluateConstantBinary(string filePath, BinaryExpressionSyntax binary,
		ResolvedType? expected, string? ownerType) {
		WarnConstantOverflow(filePath, binary, expected);
		if (binary.OperatorKind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken) {
			var boolType = new ResolvedType(CyberLowType.Bool, "bool");
			var leftBool = EvaluateConstantExpression(filePath, binary.Left, boolType, ownerType);
			if (leftBool?.Scalar is null || leftBool.Value.Scalar.Value.Type != CyberLowType.Bool) return null;
			var leftValue = leftBool.Value.Scalar.Value.Bits != 0;
			if (binary.OperatorKind == SyntaxKind.AmpersandAmpersandToken && !leftValue)
				return new CompileTimeConstantValue(boolType, CyberLowValue.Bool(false), null);
			if (binary.OperatorKind == SyntaxKind.PipePipeToken && leftValue)
				return new CompileTimeConstantValue(boolType, CyberLowValue.Bool(true), null);
			var rightBool = EvaluateConstantExpression(filePath, binary.Right, boolType, ownerType);
			if (rightBool?.Scalar is null || rightBool.Value.Scalar.Value.Type != CyberLowType.Bool) return null;
			return new CompileTimeConstantValue(boolType,
				CyberLowValue.Bool(rightBool.Value.Scalar.Value.Bits != 0), null);
		}

		var comparison = binary.OperatorKind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken
			or SyntaxKind.LessToken or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken;
		var operandExpected = comparison ? null : expected;
		var left = EvaluateConstantExpression(filePath, binary.Left, operandExpected, ownerType);
		if (left is null) return null;
		var right = EvaluateConstantExpression(filePath, binary.Right, left.Value.Type, ownerType);
		if (right is null) return null;

		if (left.Value.StringValue is not null || right.Value.StringValue is not null) {
			if (binary.OperatorKind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken
				&& left.Value.StringValue is not null && right.Value.StringValue is not null) {
				var equals = string.Equals(left.Value.StringValue, right.Value.StringValue, StringComparison.Ordinal);
				return new CompileTimeConstantValue(new ResolvedType(CyberLowType.Bool, "bool"),
					CyberLowValue.Bool(binary.OperatorKind == SyntaxKind.EqualsEqualsToken ? equals : !equals), null);
			}
			return ConstantError(filePath, binary.Span,
				"Only == and != are supported for compile-time string constants.");
		}

		if (left.Value.Scalar is null || right.Value.Scalar is null)
			return ConstantError(filePath, binary.Span, "Compile-time binary operator requires scalar const operands.");
		var l = left.Value.Scalar.Value;
		var r = right.Value.Scalar.Value;
		if (l.Type != r.Type)
			return ConstantError(filePath, binary.Span,
				$"Compile-time binary operands must have the same type, got {left.Value.Type.Key} and {right.Value.Type.Key}.");

		if (comparison) {
			var result = CompareCompileTime(binary.OperatorKind, l, r);
			return new CompileTimeConstantValue(new ResolvedType(CyberLowType.Bool, "bool"),
				CyberLowValue.Bool(result), null);
		}

		if (!IsConstantNumericType(l.Type) && !IsConstantIntegerType(l.Type))
			return ConstantError(filePath, binary.Span,
				$"Operator '{binary.OperatorKind}' is not valid for compile-time const type '{left.Value.Type.Key}'.");

		if (RejectCheckedConstantBinary(filePath, binary, l, r)) return null;
		var resultValue = EvaluateCompileTimeBinaryScalar(binary.OperatorKind, l, r);
		return new CompileTimeConstantValue(left.Value.Type, resultValue, null);
	}

	private CompileTimeConstantValue? EvaluateConstantCast(string filePath, CastExpressionSyntax cast,
		string? ownerType) {
		var target = ResolveSemanticType(filePath, cast.TargetType, allowVoid: false);
		if (target is null) return null;
		if (!IsCompileTimeConstantType(target) || target.Key == "string")
			return ConstantError(filePath, cast.Span,
				$"Compile-time cast target '{target.Key}' is not a scalar const type.");
		var source = EvaluateConstantExpression(filePath, cast.Expression, null, ownerType);
		if (source?.Scalar is null) return ConstantError(filePath, cast.Span,
			"Compile-time cast requires a scalar const value.");
		try {
			return new CompileTimeConstantValue(target, ConvertCompileTimeConstant(source.Value.Scalar.Value,
				target.LowType, cast.Checked), null);
		} catch (OverflowException) {
			return ConstantError(filePath, cast.Span, $"Compile-time cast to '{target.Key}' overflowed.");
		}
	}

	private CompileTimeConstantValue? ConstantError(string filePath, TextSpan span, string message) {
		Add(filePath, span, message);
		return null;
	}

	private static bool IsCompileTimeConstantType(ResolvedType type) =>
		type.Key == "string" || type.LowType is CyberLowType.Bool or CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
			or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or CyberLowType.Isize or CyberLowType.Usize
			or CyberLowType.F32 or CyberLowType.F64
			|| type.LowType == CyberLowType.Ptr && type.IsNullable;

	private static bool ConstantTypesCompatible(ResolvedType expected, ResolvedType actual) {
		if (expected.Key == actual.Key) return true;
		if (expected.LowType != actual.LowType) return false;
		if (expected.LowType == CyberLowType.Ptr) return expected.IsNullable && actual.Key == "null";
		// char and u32 intentionally remain distinct source types despite sharing Low IR.
		return expected.Key == actual.Key || (expected.Key != "char" && actual.Key != "char");
	}


	private bool TryCreateNegativeIntegerLiteral(LiteralExpressionSyntax literal, CyberLowType? expectedType,
		out CyberLowValue value) {
		value = default;
		if (literal.Value is not ulong magnitude) return false;
		var type = ConstantNumericSuffixType(literal.Text) ?? expectedType ?? DefaultNegativeIntegerLiteralType(magnitude);
		if (!IsConstantSignedIntegerType(type)) return false;
		try {
			value = type switch {
				CyberLowType.I8 when magnitude <= 128UL => CyberLowValue.I8(magnitude == 128UL ? sbyte.MinValue : checked((sbyte)-(long)magnitude)),
				CyberLowType.I16 when magnitude <= 32768UL => CyberLowValue.I16(magnitude == 32768UL ? short.MinValue : checked((short)-(long)magnitude)),
				CyberLowType.I32 when magnitude <= 2147483648UL => CyberLowValue.I32(magnitude == 2147483648UL ? int.MinValue : checked((int)-(long)magnitude)),
				CyberLowType.I64 when magnitude <= 0x8000000000000000UL => CyberLowValue.I64(magnitude == 0x8000000000000000UL ? long.MinValue : -checked((long)magnitude)),
				CyberLowType.Isize when TargetPointerSizeBytes() == 4 &&
					magnitude <= 0x80000000UL => CyberLowValue.Isize(magnitude == 0x80000000UL ? int.MinValue : -checked((int)magnitude)),
				CyberLowType.Isize when TargetPointerSizeBytes() == 8 &&
					magnitude <= 0x8000000000000000UL => CyberLowValue.Isize(magnitude == 0x8000000000000000UL ? long.MinValue : -checked((long)magnitude)),
				_ => default
			};
			return value.Type == type;
		} catch (OverflowException) {
			return false;
		}
	}

	private CyberLowValue CreateCompileTimeNumericValue(LiteralExpressionSyntax literal, CyberLowType? expectedType) {
		if (literal.Value is double floating) {
			var type = ConstantNumericSuffixType(literal.Text) ?? (expectedType is CyberLowType.F32 or CyberLowType.F64 ? expectedType.Value : CyberLowType.F64);
			if (!double.IsFinite(floating) || (type == CyberLowType.F32 && !float.IsFinite((float)floating)))
				throw new OverflowException($"floating literal '{literal.Text}' exceeds the range of {type}");
			return type switch {
				CyberLowType.F32 => CyberLowValue.F32((float)floating),
				CyberLowType.F64 => CyberLowValue.F64(floating),
				_ => throw new FormatException($"floating literal cannot initialize {type}")
			};
		}

		if (literal.Value is not ulong integer)
			throw new FormatException("unsupported numeric token value");
		var explicitType = ConstantNumericSuffixType(literal.Text);
		// Only UNSUFFIXED integers inherit a numeric contextual type. For example,
		// `let x: f32 = 4` is a floating-point constant, but `4i32` stays i32.
		var target = explicitType ?? (IsConstantNumericType(expectedType) ? expectedType!.Value : DefaultIntegerLiteralType(integer));
		return target switch {
			CyberLowType.F32 => CyberLowValue.F32((float)integer),
			CyberLowType.F64 => CyberLowValue.F64((double)integer),
			CyberLowType.I8 => CyberLowValue.I8(checked((sbyte)integer)),
			CyberLowType.I16 => CyberLowValue.I16(checked((short)integer)),
			CyberLowType.I32 => CyberLowValue.I32(checked((int)integer)),
			CyberLowType.I64 => CyberLowValue.I64(checked((long)integer)),
			CyberLowType.U8 => CyberLowValue.U8(checked((byte)integer)),
			CyberLowType.U16 => CyberLowValue.U16(checked((ushort)integer)),
			CyberLowType.U32 => CyberLowValue.U32(checked((uint)integer)),
			CyberLowType.U64 => CyberLowValue.U64(integer),
			CyberLowType.Isize => TargetPointerSizeBytes() == 4
				? CyberLowValue.Isize(checked((int)integer))
				: CyberLowValue.Isize(checked((long)integer)),
			CyberLowType.Usize => integer <= MaximumUsizeValue
				? CyberLowValue.Usize(integer)
				: throw new OverflowException($"usize literal {integer} does not fit the {_project.Target.Triple ?? "current"} target."),
			_ => throw new FormatException($"integer literal cannot initialize {target}")
		};
	}

	private static CyberLowType? ConstantNumericSuffixType(string text) {
		var lower = text.ToLowerInvariant();
		// The trailing `f` in 0xff is a hexadecimal DIGIT, not an f32 suffix.
		// Non-decimal numeric tokens can only carry integer suffixes.
		var nonDecimal = lower.StartsWith("0x", StringComparison.Ordinal)
			|| lower.StartsWith("0b", StringComparison.Ordinal)
			|| lower.StartsWith("0o", StringComparison.Ordinal);
		foreach (var (suffix, type) in ConstantNumericSuffixes) {
			if (nonDecimal && (type is CyberLowType.F32 or CyberLowType.F64)) continue;
			if (lower.EndsWith(suffix, StringComparison.Ordinal)) return type;
		}
		return null;
	}

	private static readonly (string Suffix, CyberLowType Type)[] ConstantNumericSuffixes =
	[
		("isize", CyberLowType.Isize), ("usize", CyberLowType.Usize),
		("i16", CyberLowType.I16), ("i32", CyberLowType.I32), ("i64", CyberLowType.I64), ("i8", CyberLowType.I8),
		("u16", CyberLowType.U16), ("u32", CyberLowType.U32), ("u64", CyberLowType.U64), ("u8", CyberLowType.U8),
		("f32", CyberLowType.F32), ("f64", CyberLowType.F64), ("f", CyberLowType.F32)
	];

	private static CyberLowType DefaultIntegerLiteralType(ulong value) =>
		value <= int.MaxValue ? CyberLowType.I32
		: value <= long.MaxValue ? CyberLowType.I64
		: CyberLowType.U64;

	private static CyberLowType DefaultNegativeIntegerLiteralType(ulong magnitude) =>
		magnitude <= 0x80000000UL ? CyberLowType.I32
		: magnitude <= 0x8000000000000000UL ? CyberLowType.I64
		: CyberLowType.Void;


	private CyberLowValue EvaluateCompileTimeBinaryScalar(SyntaxKind op, CyberLowValue left, CyberLowValue right) {
		if (left.Type is CyberLowType.F32 or CyberLowType.F64) {
			var x = left.Type == CyberLowType.F32 ? BitConverter.UInt32BitsToSingle((uint)left.Bits) : BitConverter.Int64BitsToDouble(unchecked((long)left.Bits));
			var y = right.Type == CyberLowType.F32 ? BitConverter.UInt32BitsToSingle((uint)right.Bits) : BitConverter.Int64BitsToDouble(unchecked((long)right.Bits));
			var result = op switch {
				SyntaxKind.PlusToken => x + y,
				SyntaxKind.MinusToken => x - y,
				SyntaxKind.StarToken => x * y,
				SyntaxKind.SlashToken => x / y,
				SyntaxKind.PercentToken => x % y,
				_ => throw new InvalidDataException($"operator '{op}' is not valid for floating-point const values")
			};
			return left.Type == CyberLowType.F32 ? CyberLowValue.F32((float)result) : CyberLowValue.F64(result);
		}

		if (!IsConstantIntegerType(left.Type))
			throw new InvalidDataException($"operator '{op}' requires numeric const operands");
		var bits = ConstantIntegerWidth(left.Type);
		var shift = (int)(right.Bits & (ulong)(bits - 1));
		ulong raw = op switch {
			SyntaxKind.PlusToken => unchecked(left.Bits + right.Bits),
			SyntaxKind.MinusToken => unchecked(left.Bits - right.Bits),
			SyntaxKind.StarToken => unchecked(left.Bits * right.Bits),
			SyntaxKind.SlashToken when IsConstantSignedIntegerType(left.Type) => unchecked((ulong)(ConstantAsSigned(left) / ConstantAsSignedNonZero(right))),
			SyntaxKind.SlashToken => left.Bits / RequireConstantNonZero(right.Bits),
			SyntaxKind.PercentToken when IsConstantSignedIntegerType(left.Type) => unchecked((ulong)(ConstantAsSigned(left) % ConstantAsSignedNonZero(right))),
			SyntaxKind.PercentToken => left.Bits % RequireConstantNonZero(right.Bits),
			SyntaxKind.AmpersandToken => left.Bits & right.Bits,
			SyntaxKind.PipeToken => left.Bits | right.Bits,
			SyntaxKind.CaretToken => left.Bits ^ right.Bits,
			SyntaxKind.LessLessToken => left.Bits << shift,
			SyntaxKind.GreaterGreaterToken when IsConstantSignedIntegerType(left.Type) => unchecked((ulong)(ConstantAsSigned(left) >> shift)),
			SyntaxKind.GreaterGreaterToken => left.Bits >> shift,
			_ => throw new InvalidDataException($"operator '{op}' is not valid for integer const values")
		};
		return NormalizeIntegerConstant(left.Type, raw);
	}

	private bool CompareCompileTime(SyntaxKind op, CyberLowValue left, CyberLowValue right) {
		if (left.Type != right.Type) throw new InvalidDataException("comparison operands have different types");
		if (left.Type == CyberLowType.Bool) {
			var x = left.Bits != 0;
			var y = right.Bits != 0;
			return op switch {
				SyntaxKind.EqualsEqualsToken => x == y,
				SyntaxKind.BangEqualsToken => x != y,
				_ => throw new InvalidDataException("ordered comparison is not valid for bool")
			};
		}
		if (left.Type is CyberLowType.F32 or CyberLowType.F64) {
			var x = left.Type == CyberLowType.F32 ? BitConverter.UInt32BitsToSingle((uint)left.Bits) : BitConverter.Int64BitsToDouble(unchecked((long)left.Bits));
			var y = right.Type == CyberLowType.F32 ? BitConverter.UInt32BitsToSingle((uint)right.Bits) : BitConverter.Int64BitsToDouble(unchecked((long)right.Bits));
			return op switch {
				SyntaxKind.EqualsEqualsToken => x == y,
				SyntaxKind.BangEqualsToken => x != y,
				SyntaxKind.LessToken => x < y,
				SyntaxKind.LessEqualsToken => x <= y,
				SyntaxKind.GreaterToken => x > y,
				SyntaxKind.GreaterEqualsToken => x >= y,
				_ => false
			};
		}
		if (!IsConstantIntegerType(left.Type) && left.Type != CyberLowType.Ptr)
			throw new InvalidDataException($"comparison is not valid for {left.Type}");
		var cmp = IsConstantSignedIntegerType(left.Type)
			? ConstantAsSigned(left).CompareTo(ConstantAsSigned(right))
			: left.Bits.CompareTo(right.Bits);
		return op switch {
			SyntaxKind.EqualsEqualsToken => cmp == 0,
			SyntaxKind.BangEqualsToken => cmp != 0,
			SyntaxKind.LessToken => cmp < 0,
			SyntaxKind.LessEqualsToken => cmp <= 0,
			SyntaxKind.GreaterToken => cmp > 0,
			SyntaxKind.GreaterEqualsToken => cmp >= 0,
			_ => false
		};
	}

	private CyberLowValue ConvertCompileTimeConstant(CyberLowValue value, CyberLowType target, bool @checked) {
		if (value.Type == target) return value;
		if (target == CyberLowType.Bool || value.Type == CyberLowType.Bool)
			throw new InvalidDataException("bool does not participate in numeric const casts");
		if (target == CyberLowType.Ptr) {
			if (!CanHoldPointerUnsignedInteger(value.Type))
				throw new InvalidDataException($"only an unsigned integer at least as wide as the target pointer may cast to ptr ({TargetPointerSizeBytes() * 8}-bit target)");
			return CyberLowValue.Ptr(value.Bits & MaximumUsizeValue);
		}
		if (value.Type == CyberLowType.Ptr) {
			if (!CanHoldPointerUnsignedInteger(target))
				throw new InvalidDataException($"ptr may cast only to an unsigned integer at least as wide as the target pointer ({TargetPointerSizeBytes() * 8}-bit target)");
			return target switch {
				CyberLowType.U32 => CyberLowValue.U32((uint)(value.Bits & uint.MaxValue)),
				CyberLowType.Usize => CyberLowValue.Usize(value.Bits & MaximumUsizeValue),
				CyberLowType.U64 => CyberLowValue.U64(value.Bits),
				_ => throw new InvalidDataException($"invalid pointer integer target {target}")
			};
		}


		if (@checked && IsConstantIntegerType(value.Type) && IsConstantIntegerType(target)) {
			var integer = ConstantAsBigInteger(value);
			var (min, max) = CompileTimeIntegerRange(target);
			if (integer < min || integer > max) throw new OverflowException();
			return CompileTimeIntegerConstant(target, integer);
		}

		if (@checked && IsConstantIntegerType(value.Type) && (target is CyberLowType.F32 or CyberLowType.F64)) {
			var integer = ConstantAsBigInteger(value);
			if (target == CyberLowType.F32) {
				var converted = (float)integer;
				if (float.IsNaN(converted) || float.IsInfinity(converted) || new BigInteger(converted) != integer)
					throw new OverflowException();
				return CyberLowValue.F32(converted);
			} else {
				var converted = (double)integer;
				if (double.IsNaN(converted) || double.IsInfinity(converted) || new BigInteger(converted) != integer)
					throw new OverflowException();
				return CyberLowValue.F64(converted);
			}
		}

		if (@checked && (value.Type is CyberLowType.F32 or CyberLowType.F64) && IsConstantIntegerType(target)) {
			var numericChecked = value.Type == CyberLowType.F32
				? BitConverter.UInt32BitsToSingle((uint)value.Bits)
				: BitConverter.Int64BitsToDouble(unchecked((long)value.Bits));
			if (double.IsNaN(numericChecked) || double.IsInfinity(numericChecked) ||
				Math.Truncate(numericChecked) != numericChecked)
				throw new OverflowException();
			var integer = new BigInteger(numericChecked);
			var (min, max) = CompileTimeIntegerRange(target);
			if (integer < min || integer > max) throw new OverflowException();
			return CompileTimeIntegerConstant(target, integer);
		}

		if (@checked && value.Type == CyberLowType.F64 && target == CyberLowType.F32) {
			var numericChecked = BitConverter.Int64BitsToDouble(unchecked((long)value.Bits));
			var converted = (float)numericChecked;
			if (double.IsNaN(numericChecked) || (double)converted != numericChecked)
				throw new OverflowException();
			return CyberLowValue.F32(converted);
		}

		double numeric = value.Type switch {
			CyberLowType.F32 => BitConverter.UInt32BitsToSingle((uint)value.Bits),
			CyberLowType.F64 => BitConverter.Int64BitsToDouble(unchecked((long)value.Bits)),
			_ when IsConstantSignedIntegerType(value.Type) => ConstantAsSigned(value),
			_ when IsConstantIntegerType(value.Type) => value.Bits,
			_ => throw new InvalidDataException($"cannot cast compile-time {value.Type}")
		};

		// Explicit casts follow the same intent as runtime numeric Convert. Checked casts
		// diagnose overflow; unchecked integer casts retain/truncate the low bits.
		if (!@checked && IsConstantIntegerType(target) && IsConstantIntegerType(value.Type))
			return NormalizeIntegerConstant(target, value.Bits);
		return target switch {
			CyberLowType.I8 => CyberLowValue.I8(checked((sbyte)numeric)),
			CyberLowType.I16 => CyberLowValue.I16(checked((short)numeric)),
			CyberLowType.I32 => CyberLowValue.I32(checked((int)numeric)),
			CyberLowType.I64 => CyberLowValue.I64(checked((long)numeric)),
			CyberLowType.U8 => CyberLowValue.U8(checked((byte)numeric)),
			CyberLowType.U16 => CyberLowValue.U16(checked((ushort)numeric)),
			CyberLowType.U32 => CyberLowValue.U32(checked((uint)numeric)),
			CyberLowType.U64 => CyberLowValue.U64(checked((ulong)numeric)),
			CyberLowType.Isize => CyberLowValue.Isize(checked((long)numeric)),
			CyberLowType.Usize => CyberLowValue.Usize(checked((ulong)numeric)),
			CyberLowType.F32 => CyberLowValue.F32((float)numeric),
			CyberLowType.F64 => CyberLowValue.F64(numeric),
			_ => throw new InvalidDataException($"unsupported compile-time cast target {target}")
		};
	}


	private BigInteger ConstantAsBigInteger(CyberLowValue value) =>
		IsConstantSignedIntegerType(value.Type)
			? new BigInteger(ConstantAsSigned(value))
			: new BigInteger(value.Bits);

	private (BigInteger Min, BigInteger Max) CompileTimeIntegerRange(CyberLowType type) {
		var width = ConstantIntegerWidth(type);
		if (IsConstantSignedIntegerType(type)) {
			var half = BigInteger.One << (width - 1);
			return (-half, half - BigInteger.One);
		}
		return (BigInteger.Zero, (BigInteger.One << width) - BigInteger.One);
	}

	private static CyberLowValue CompileTimeIntegerConstant(CyberLowType type, BigInteger value) => type switch {
		CyberLowType.I8 => CyberLowValue.I8((sbyte)value),
		CyberLowType.I16 => CyberLowValue.I16((short)value),
		CyberLowType.I32 => CyberLowValue.I32((int)value),
		CyberLowType.I64 => CyberLowValue.I64((long)value),
		CyberLowType.Isize => CyberLowValue.Isize((long)value),
		CyberLowType.U8 => CyberLowValue.U8((byte)value),
		CyberLowType.U16 => CyberLowValue.U16((ushort)value),
		CyberLowType.U32 => CyberLowValue.U32((uint)value),
		CyberLowType.U64 => CyberLowValue.U64((ulong)value),
		CyberLowType.Usize => CyberLowValue.Usize((ulong)value),
		_ => throw new InvalidDataException($"{type} is not an integer compile-time type")
	};

	private CyberLowValue NormalizeIntegerConstant(CyberLowType type, ulong raw) {
		var width = ConstantIntegerWidth(type);
		if (width < 64) raw &= (1UL << width) - 1UL;
		return type switch {
			CyberLowType.I8 => CyberLowValue.I8(unchecked((sbyte)raw)),
			CyberLowType.I16 => CyberLowValue.I16(unchecked((short)raw)),
			CyberLowType.I32 => CyberLowValue.I32(unchecked((int)raw)),
			CyberLowType.I64 => CyberLowValue.I64(unchecked((long)raw)),
			CyberLowType.Isize => CyberLowValue.Isize(unchecked((long)raw)),
			CyberLowType.U8 => CyberLowValue.U8(unchecked((byte)raw)),
			CyberLowType.U16 => CyberLowValue.U16(unchecked((ushort)raw)),
			CyberLowType.U32 => CyberLowValue.U32(unchecked((uint)raw)),
			CyberLowType.U64 => CyberLowValue.U64(raw),
			CyberLowType.Usize => CyberLowValue.Usize(raw),
			_ => throw new InvalidDataException($"{type} is not an integer const type")
		};
	}

	private int ConstantIntegerWidth(CyberLowType type) => type switch {
		CyberLowType.I8 or CyberLowType.U8 => 8,
		CyberLowType.I16 or CyberLowType.U16 => 16,
		CyberLowType.I32 or CyberLowType.U32 => 32,
		CyberLowType.I64 or CyberLowType.U64 => 64,
		CyberLowType.Isize or CyberLowType.Usize => TargetPointerSizeBytes() * 8,
		_ => throw new InvalidDataException($"{type} is not an integer const type")
	};

	private long ConstantAsSigned(CyberLowValue value) => value.Type switch {
		CyberLowType.I8 => unchecked((sbyte)value.Bits),
		CyberLowType.I16 => unchecked((short)value.Bits),
		CyberLowType.I32 => unchecked((int)value.Bits),
		CyberLowType.I64 => unchecked((long)value.Bits),
		CyberLowType.Isize => TargetPointerSizeBytes() == 4
			? unchecked((int)(uint)value.Bits)
			: unchecked((long)value.Bits),
		_ => throw new InvalidDataException($"{value.Type} is not a signed integer const type")
	};

	private long ConstantAsSignedNonZero(CyberLowValue value) {
		var result = ConstantAsSigned(value);
		return result == 0 ? throw new DivideByZeroException() : result;
	}

	private static ulong RequireConstantNonZero(ulong value) => value == 0 ? throw new DivideByZeroException() : value;

	private static bool IsConstantIntegerType(CyberLowType? type) => type is
		CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize
		or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or CyberLowType.Usize;

	private static bool IsConstantSignedIntegerType(CyberLowType type) => type is
		CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;

	private static bool IsConstantNumericType(CyberLowType? type) => IsConstantIntegerType(type) ||
		type is CyberLowType.F32 or CyberLowType.F64;

	private static string ConstantLowTypeKey(CyberLowType type) => type switch {
		CyberLowType.Bool => "bool",
		CyberLowType.I8 => "i8", CyberLowType.I16 => "i16", CyberLowType.I32 => "i32", CyberLowType.I64 => "i64",
		CyberLowType.U8 => "u8", CyberLowType.U16 => "u16", CyberLowType.U32 => "u32", CyberLowType.U64 => "u64",
		CyberLowType.Isize => "isize", CyberLowType.Usize => "usize", CyberLowType.F32 => "f32",
			CyberLowType.F64 => "f64",
		CyberLowType.Ptr => "ptr",
		_ => type.ToString()
	};

	private void CollectFunctions() {
		foreach (var source in _graph.Files) {
			foreach (var member in source.SyntaxTree.Root.Members) {
				switch (member) {
					case ImportSyntax:
					case TypeAliasDeclarationSyntax:
						break;

					case FunctionDeclarationSyntax function:
						CollectFunction(source.Path, function, function.Name);
						break;

					case TypeDeclarationSyntax type:
						CollectTypeFunctions(source.Path, type);
						break;

					case ImplDeclarationSyntax impl:
						CollectImplFunctions(source.Path, impl);
						break;

					case DelegateDeclarationSyntax:
						// Type-only declaration; invocation lowering is handled through fn/delegate values.
						break;

					case FieldDeclarationSyntax:
						// Both const and var/let declarations are bound before functions.
						break;

					case GlobalStatementSyntax global:
						Add(source.Path, global.Span, "Executable base projects require an explicit main function; top-level script statements are not lowered yet.");
						break;

					case ErrorMemberSyntax error:
						Add(source.Path, error.Span, error.Message);
						break;

					default:
						Add(source.Path, member.Span, $"Unsupported top-level declaration {member.GetType().Name}.");
						break;
				}
			}
		}
	}

	private static string? OperatorFunctionName(string operatorText, int parameterCount) => operatorText switch {
		"[]" => "$op_index",
		"+" when parameterCount == 0 => "$op_positive",
		"-" when parameterCount == 0 => "$op_negate",
		"!" when parameterCount == 0 => "$op_not",
		"~" when parameterCount == 0 => "$op_bitnot",
		"+" => "$op_add",
		"-" => "$op_subtract",
		"*" => "$op_multiply",
		"/" => "$op_divide",
		"%" => "$op_modulus",
		"&" => "$op_bitand",
		"|" => "$op_bitor",
		"^" => "$op_bitxor",
		"==" => "$op_equal",
		"!=" => "$op_not_equal",
		"<" => "$op_less",
		"<=" => "$op_less_equal",
		">" => "$op_greater",
		">=" => "$op_greater_equal",
		"<<" => "$op_shift_left",
		">>" => "$op_shift_right",
		_ => null
	};

	private void CollectTypeFunctions(string filePath, TypeDeclarationSyntax type,
		ObjectTypeSymbol? specializedObjectType = null) {
		ObjectTypeSymbol? objectType = specializedObjectType;
		if (objectType is null)
			_objectTypesByName.TryGetValue(type.Name, out objectType);

		// Open generic declarations are templates, not executable symbols. Their closed
		// methods/properties/constructors are collected when a concrete specialization
		// is requested by ResolveSemanticType.
		if (type.TypeParameters.Count != 0 && specializedObjectType is null)
			return;

		var ownerKey = objectType?.Key ?? type.Name;
		var typeSubstitutions = objectType?.TypeSubstitutions;

		foreach (var member in type.Members.OfType<FunctionDeclarationSyntax>()) {
			var isStatic = HasModifier(member.Modifiers, SyntaxKind.StaticKeyword);
			if (isStatic) {
				if (HasModifier(member.Modifiers, SyntaxKind.VirtualKeyword)
					|| HasModifier(member.Modifiers, SyntaxKind.OverrideKeyword)
					|| HasModifier(member.Modifiers, SyntaxKind.AbstractKeyword)) {
					Add(filePath, member.Span, $"Static method '{type.Name}.{member.Name}' cannot be virtual, override, or abstract.");
					continue;
				}
				CollectFunction(filePath, member, $"{ownerKey}.{member.Name}", typeSubstitutions: typeSubstitutions);
				continue;
			}

			if (type.DeclarationKind == TypeDeclarationKind.Interface) {
				if (objectType is null) continue;
				if (member.Body is not null || member.ExpressionBody is not null)
					Add(filePath, member.Span, $"Default interface method body '{type.Name}.{member.Name}' is parsed but not part of the 0.10 interface ABI yet; only the contract is used.");
				var modifiers = member.Modifiers.Any(modifier => modifier.Kind == SyntaxKind.AbstractKeyword)
					? member.Modifiers
					: member.Modifiers.Concat(new[] { new ModifierSyntax(SyntaxKind.AbstractKeyword, "abstract",
						member.Span) }).ToArray();
				var contract = member with { Modifiers = modifiers, Body = null, ExpressionBody = null };
				CollectFunction(filePath, contract, $"{ownerKey}.{member.Name}", receiverType: objectType,
					typeSubstitutions: typeSubstitutions);
				continue;
			}

			if (objectType is null)
				continue;
			CollectFunction(filePath, member, $"{ownerKey}.{member.Name}", receiverType: objectType,
				typeSubstitutions: typeSubstitutions);
		}

		if (objectType is null)
			return;

		// Operators are language-level dispatch, not standard-library intrinsics. Every
		// source-defined operator is lowered to an ordinary instance function. The
		// compiler knows only how to dispatch an operator; every semantic implementation
		// remains ordinary Cyber source code.
		foreach (var op in type.Members.OfType<OperatorDeclarationSyntax>()) {
			if (HasModifier(op.Modifiers, SyntaxKind.StaticKeyword)) {
				Add(filePath, op.Span, $"Operator '{op.OperatorText}' uses instance-operator ABI in Cyber 1 and cannot be static.");
				continue;
			}

			var functionName = OperatorFunctionName(op.OperatorText, op.Parameters.Count);
			if (functionName is null) {
				Add(filePath, op.Span, $"Operator '{op.OperatorText}' is not overloadable.");
				continue;
			}

			if (op.OperatorText == "[]" && op.Parameters.Count != 1) {
				Add(filePath, op.Span, "oper [] requires exactly one index parameter.");
				continue;
			}
			if (op.OperatorText != "[]" && op.Parameters.Count > 1) {
				Add(filePath, op.Span, $"Operator '{op.OperatorText}' accepts zero parameters for unary form or one parameter for binary form.");
				continue;
			}

			var function = new FunctionDeclarationSyntax(
				op.Attributes, op.Modifiers, functionName, Array.Empty<string>(), op.Parameters,
				Array.Empty<GenericConstraintSyntax>(), op.ReturnType, null, false, op.Body, op.ExpressionBody, op.Span);
			CollectFunction(filePath, function, $"{ownerKey}.$op.{op.OperatorText}", receiverType: objectType,
				typeSubstitutions: typeSubstitutions);
		}

		foreach (var property in type.Members.OfType<PropertyDeclarationSyntax>()) {
			if (HasModifier(property.Modifiers, SyntaxKind.StaticKeyword)) {
				if (property.Getter is not null || property.Setter is not null || property.ExpressionBody is not null)
					Add(filePath, property.Span, $"Static computed property '{type.Name}.{property.Name}' requires static-property lowering and is not enabled yet.");
				continue;
			}

			var hasCustomGetter = property.Getter is not null || property.ExpressionBody is not null;
			var hasCustomSetter = property.Setter is not null;
			if ((property.AutoGetter || property.AutoSetter) && (hasCustomGetter || hasCustomSetter)) {
				Add(filePath, property.Span, $"Property '{type.Name}.{property.Name}' cannot mix auto accessors with custom accessors until explicit backing-field syntax is introduced.");
				continue;
			}

			var hasGetter = property.AutoGetter || hasCustomGetter;
			var hasSetter = property.AutoSetter || hasCustomSetter;
			if (!objectType.IsInterface && (property.AutoGetter || property.AutoSetter)
				&& (HasModifier(property.Modifiers, SyntaxKind.VirtualKeyword)
					|| HasModifier(property.Modifiers, SyntaxKind.OverrideKeyword)
					|| HasModifier(property.Modifiers, SyntaxKind.AbstractKeyword))) {
				Add(filePath, property.Span, $"Auto-property '{type.Name}.{property.Name}' cannot be virtual/override/abstract until a distinct backing-field ABI is introduced; use explicit computed accessors instead.");
				continue;
			}
			var accessorModifiers = property.Modifiers;
			if (objectType.IsInterface && !accessorModifiers.Any(modifier => modifier.Kind == SyntaxKind.AbstractKeyword))
				accessorModifiers = accessorModifiers.Concat(new[] { new ModifierSyntax(SyntaxKind.AbstractKeyword,
					"abstract", property.Span) }).ToArray();

			if (objectType.IsInterface && (hasCustomGetter || hasCustomSetter))
				Add(filePath, property.Span, $"Default interface property body '{type.Name}.{property.Name}' is not part of the 0.10 interface ABI yet; only the accessor contract is used.");

			if (hasGetter) {
				var getterName = $"{ownerKey}.$get.{property.Name}";
				BlockStatementSyntax? getterBody = objectType.IsInterface ? null : property.Getter;
				ExpressionSyntax? getterExpression = objectType.IsInterface ? null : property.ExpressionBody;
				if (!objectType.IsInterface && property.AutoGetter) {
					var receiver = new NameExpressionSyntax("this", property.Span);
					var member = new MemberAccessExpressionSyntax(receiver, property.Name, false, property.Span);
					getterBody = new BlockStatementSyntax(new StatementSyntax[] { new ReturnStatementSyntax(member,
						property.Span) }, property.Span);
					getterExpression = null;
				}

				var getter = new FunctionDeclarationSyntax(
					property.Attributes,
					accessorModifiers,
					$"$get_{property.Name}",
					Array.Empty<string>(),
					Array.Empty<ParameterSyntax>(),
					Array.Empty<GenericConstraintSyntax>(),
					property.Type,
					null,
					false,
					getterBody,
					getterExpression,
					property.Span);
				CollectFunction(filePath, getter, getterName, receiverType: objectType,
					typeSubstitutions: typeSubstitutions);
				if (_functionOverloadsByName.TryGetValue(getterName, out var getterOverloads) &&
					getterOverloads.Count != 0)
					_propertyGettersByQualifiedName[$"{ownerKey}.{property.Name}"] = getterOverloads[^1];
			}

			if (hasSetter) {
				var setterName = $"{ownerKey}.$set.{property.Name}";
				var valueParameter = new ParameterSyntax("value", property.Type, null, property.Span);
				BlockStatementSyntax? setterBody = objectType.IsInterface ? null : property.Setter;
				if (!objectType.IsInterface && property.AutoSetter) {
					var receiver = new NameExpressionSyntax("this", property.Span);
					var member = new MemberAccessExpressionSyntax(receiver, property.Name, false, property.Span);
					var value = new NameExpressionSyntax("value", property.Span);
					var assignment = new AssignmentExpressionSyntax(member, SyntaxKind.EqualsToken, value,
						property.Span);
					setterBody = new BlockStatementSyntax(new StatementSyntax[] { new ExpressionStatementSyntax(assignment, property.Span) }, property.Span);
				}

				var setter = new FunctionDeclarationSyntax(
					property.Attributes,
					accessorModifiers,
					$"$set_{property.Name}",
					Array.Empty<string>(),
					new[] { valueParameter },
					Array.Empty<GenericConstraintSyntax>(),
					new NamedTypeSyntax("void", Array.Empty<TypeSyntax>(), property.Span),
					null,
					false,
					setterBody,
					null,
					property.Span);
				CollectFunction(filePath, setter, setterName, receiverType: objectType,
					typeSubstitutions: typeSubstitutions);
				if (_functionOverloadsByName.TryGetValue(setterName, out var setterOverloads) &&
					setterOverloads.Count != 0)
					_propertySettersByQualifiedName[$"{ownerKey}.{property.Name}"] = setterOverloads[^1];
			}
		}

		if (objectType.IsInterface)
			return;

		var constructors = type.Members.OfType<ConstructorDeclarationSyntax>().ToArray();
		if (constructors.Length == 0) {
			var emptyBody = new BlockStatementSyntax(Array.Empty<StatementSyntax>(), type.Span);
			constructors = [new ConstructorDeclarationSyntax(Array.Empty<ModifierSyntax>(),
				Array.Empty<ParameterSyntax>(), null, null, false, emptyBody, type.Span)];
		}

		foreach (var constructorSyntax in constructors) {
			var constructorFunction = new FunctionDeclarationSyntax(
				Array.Empty<AttributeSyntax>(),
				constructorSyntax.Modifiers,
				"$ctor",
				Array.Empty<string>(),
				constructorSyntax.Parameters,
				Array.Empty<GenericConstraintSyntax>(),
				new NamedTypeSyntax("void", Array.Empty<TypeSyntax>(), constructorSyntax.Span),
				constructorSyntax.ThrowsType,
				constructorSyntax.IsThrowable,
				constructorSyntax.Body,
				null,
				constructorSyntax.Span);
			CollectFunction(
				filePath,
				constructorFunction,
				$"{ownerKey}.$ctor",
				receiverType: objectType,
				typeSubstitutions: typeSubstitutions,
				isConstructor: true,
				constructorInitializer: constructorSyntax.Initializer);
		}

		var finalizers = type.Members.OfType<FinallyDeclarationSyntax>().ToArray();
		if (finalizers.Length > 1) {
			foreach (var finalizer in finalizers.Skip(1))
				Add(filePath, finalizer.Span, $"Type '{type.Name}' may declare only one lifecycle finally block.");
		}
		if (finalizers.Length != 0) {
			var finalizer = finalizers[0];
			if (objectType.IsManaged) {
				Add(filePath, finalizer.Span,
					$"managed class '{type.Name}' cannot declare lifecycle finally yet: Cyber 1 collects object memory, but GC finalizer scheduling is deliberately not part of the gameplay ABI. Use an explicit close/dispose method or an engine lifetime callback instead.");
				return;
			}
			var finalizerFunction = new FunctionDeclarationSyntax(
				Array.Empty<AttributeSyntax>(),
				Array.Empty<ModifierSyntax>(),
				"$finally",
				Array.Empty<string>(),
				Array.Empty<ParameterSyntax>(),
				Array.Empty<GenericConstraintSyntax>(),
				new NamedTypeSyntax("void", Array.Empty<TypeSyntax>(), finalizer.Span),
				null,
				false,
				finalizer.Body,
				null,
				finalizer.Span);
			CollectFunction(filePath, finalizerFunction, $"{ownerKey}.$finally", receiverType: objectType,
				typeSubstitutions: typeSubstitutions, isFinalizer: true);
		}
	}

	private void CollectSpecializedTypeFunctions(ObjectTypeSymbol objectType) {
		if (objectType.Template.Arity == 0) return;
		// A specialization is registered only once in _objectTypesByName, so its
		// executable surface is likewise materialized once.
		CollectTypeFunctions(objectType.FilePath, objectType.Template.Declaration, objectType);
	}

	private void ValidateObjectMethods() {
		foreach (var method in _functions.Where(function => function.ReceiverType is not null &&
			!function.IsConstructor && !function.IsFinalizer)) {
			var owner = method.ReceiverType!;
			var baseMethod = FindInstanceMethod(owner.BaseType, method.Declaration.Name, method);
			if (method.IsOverride) {
				if (baseMethod is null) {
					Add(method.FilePath, method.Declaration.Span,
						$"Method '{method.Name}' is marked override but no inherited method with that name exists.");
					continue;
				}
				if (!baseMethod.IsVirtual && !baseMethod.IsOverride && !baseMethod.IsAbstract) {
					Add(method.FilePath, method.Declaration.Span,
						$"Method '{method.Name}' cannot override non-virtual '{baseMethod.Name}'.");
					continue;
				}
				if (baseMethod.IsSealed) {
					Add(method.FilePath, method.Declaration.Span,
						$"Method '{method.Name}' cannot override sealed '{baseMethod.Name}'.");
					continue;
				}
				if (!SameInstanceSignature(baseMethod, method))
					Add(method.FilePath, method.Declaration.Span,
						$"Override '{method.Name}' must preserve the base parameter, passing-mode, return, and error signature.");
			} else if (baseMethod is not null && (baseMethod.IsVirtual || baseMethod.IsOverride ||
				baseMethod.IsAbstract)) {
				Add(method.FilePath, method.Declaration.Span,
					$"Method '{method.Name}' hides inherited virtual member '{baseMethod.Name}'. Use override explicitly.");
			}
		}

		foreach (var type in _objectTypesByName.Values.Where(type => !type.IsInterface && !type.IsAbstract)) {
			for (var current = type; current is not null; current = current.BaseType) {
				foreach (var abstractMethod in _functions.Where(function => ReferenceEquals(function.ReceiverType,
					current) && function.IsAbstract)) {
					var implementation = FindInstanceMethod(type, abstractMethod.Declaration.Name, abstractMethod);
					if (implementation is null || implementation.IsAbstract)
						Add(type.FilePath, type.Template.Declaration.Span,
							$"Concrete class '{type.Key}' does not implement abstract member '{abstractMethod.Name}'.");
				}
			}
		}

		foreach (var type in _objectTypesByName.Values.Where(type => !type.IsInterface && !type.IsAbstract)) {
			var interfaces = new HashSet<ObjectTypeSymbol>();
			for (var current = type; current is not null; current = current.BaseType)
				CollectInterfaces(current, interfaces);

			foreach (var iface in interfaces) {
				foreach (var contract in _functions.Where(function => ReferenceEquals(function.ReceiverType, iface))) {
					var implementation = FindInstanceMethod(type, contract.Declaration.Name, contract);
					if (implementation is null || implementation.IsAbstract) {
						Add(type.FilePath, type.Template.Declaration.Span,
							$"Concrete class '{type.Key}' does not implement interface member '{contract.Name}'.");
						continue;
					}
					if (!SameInstanceSignature(contract, implementation))
						Add(implementation.FilePath, implementation.Declaration.Span,
							$"Method '{implementation.Name}' does not match interface contract '{contract.Name}'.");
				}
			}
		}
	}

	private static void CollectInterfaces(ObjectTypeSymbol type, HashSet<ObjectTypeSymbol> destination) {
		foreach (var iface in type.Interfaces) {
			if (!destination.Add(iface)) continue;
			CollectInterfaces(iface, destination);
		}
	}

	private List<FunctionSymbol> FindInstanceMethods(ObjectTypeSymbol? type, string name) {
		var result = new List<FunctionSymbol>();
		var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
		for (var current = type; current is not null; current = current.BaseType) {
			if (!_instanceMethodsByQualifiedName.TryGetValue($"{current.Key}.{name}", out var methods))
				continue;
			foreach (var method in methods) {
				var signature = OverloadSignature(method.ParameterSemanticTypes, method.ParameterPassingModes);
				if (seenSignatures.Add(signature)) result.Add(method);
			}
		}
		return result;
	}

	private List<GenericFunctionTemplate> FindGenericInstanceMethods(ObjectTypeSymbol? type, string name) {
		var result = new List<GenericFunctionTemplate>();
		for (var current = type; current is not null; current = current.BaseType) {
			if (!_genericFunctionsByName.TryGetValue($"{current.Key}.{name}", out var methods))
				continue;
			result.AddRange(methods.Where(method => method.ReceiverType is not null));
		}
		return result;
	}

	private FunctionSymbol? FindInstanceMethod(ObjectTypeSymbol? type, string name) =>
		(FindInstanceMethods(type, name) is { Count: > 0 } methods ? methods[0] : null);

	private FunctionSymbol? FindInstanceMethod(ObjectTypeSymbol? type, string name, FunctionSymbol signature) =>
		FindInstanceMethods(type, name).FirstOrDefault(candidate => SameParameterSignature(candidate, signature));

	private FunctionSymbol? FindPropertyGetter(ObjectTypeSymbol? type, string name) {
		for (var current = type; current is not null; current = current.BaseType)
			if (_propertyGettersByQualifiedName.TryGetValue($"{current.Key}.{name}", out var getter))
				return getter;
		return null;
	}

	private FunctionSymbol? FindPropertySetter(ObjectTypeSymbol? type, string name) {
		for (var current = type; current is not null; current = current.BaseType)
			if (_propertySettersByQualifiedName.TryGetValue($"{current.Key}.{name}", out var setter))
				return setter;
		return null;
	}

	private void ValidateConstructorDelegationCycles() {
		var globallyVisited = new HashSet<FunctionSymbol>();
		foreach (var start in _constructorDelegations.Keys) {
			if (globallyVisited.Contains(start)) continue;
			var path = new List<FunctionSymbol>();
			var positions = new Dictionary<FunctionSymbol, int>();
			var current = start;
			while (true) {
				if (positions.TryGetValue(current, out var cycleStart)) {
					var cycle = path.Skip(cycleStart).Append(current)
						.Select(symbol => $"{symbol.ReceiverType?.Key ?? "?"}.new{FormatOverloadSignature(symbol.ParameterSemanticTypes, symbol.ParameterPassingModes)}");
					Add(start.FilePath, start.Declaration.Span, $"Constructor this(...) delegation cycle detected: {string.Join(" -> ", cycle)}.");
					break;
				}
				if (!positions.TryAdd(current, path.Count)) break;
				path.Add(current);
				if (!_constructorDelegations.TryGetValue(current, out var next)) break;
				current = next;
			}
			foreach (var symbol in path) globallyVisited.Add(symbol);
		}
	}

	private static bool SameParameterSignature(FunctionSymbol left, FunctionSymbol right) {
		if (left.ParameterSemanticTypes.Length != right.ParameterSemanticTypes.Length) return false;
		for (var i = 0; i < left.ParameterSemanticTypes.Length; i++) {
			if (!string.Equals(left.ParameterSemanticTypes[i].Key, right.ParameterSemanticTypes[i].Key,
				StringComparison.Ordinal)) return false;
			if (left.ParameterPassingModes[i] != right.ParameterPassingModes[i]) return false;
		}
		return true;
	}

	private static bool SameInstanceSignature(FunctionSymbol left, FunctionSymbol right) {
		if (!string.Equals(left.LogicalReturnType.Key, right.LogicalReturnType.Key,
			StringComparison.Ordinal)) return false;
		if (left.ParameterSemanticTypes.Length != right.ParameterSemanticTypes.Length) return false;
		if (!string.Equals(left.DeclaredErrorType?.Key, right.DeclaredErrorType?.Key,
			StringComparison.Ordinal)) return false;
		if (left.IsExplicitThrowable != right.IsExplicitThrowable) return false;
		for (var i = 0; i < left.ParameterSemanticTypes.Length; i++) {
			if (!string.Equals(left.ParameterSemanticTypes[i].Key, right.ParameterSemanticTypes[i].Key,
				StringComparison.Ordinal)) return false;
			if (left.ParameterPassingModes[i] != right.ParameterPassingModes[i]) return false;
		}
		return true;
	}

	private void CollectImplFunctions(string filePath, ImplDeclarationSyntax impl) {
		var targetName = DescribeType(impl.TargetType);
		if (targetName.Contains('<', StringComparison.Ordinal)) {
			// Generic impl specialization is resolved through the type template; keep its
			// methods available to metadata/IDE without producing an unsound Low IR body.
			return;
		}

		foreach (var member in impl.Members.OfType<FunctionDeclarationSyntax>())
			CollectFunction(filePath, member, $"{targetName}.{member.Name}");
	}

	private void ValidateGenericConstraintDeclaration(
		string filePath,
		IReadOnlyList<string> typeParameters,
		IReadOnlyList<GenericConstraintSyntax> constraints,
		TextSpan declarationSpan) {
		if (constraints.Count == 0) return;
		var parameterSet = new HashSet<string>(typeParameters, StringComparer.Ordinal);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var clause in constraints) {
			if (!parameterSet.Contains(clause.TypeParameter))
				Add(filePath, clause.Span, $"Generic constraint refers to unknown type parameter '{clause.TypeParameter}'.");
			if (!seen.Add(clause.TypeParameter))
				Add(filePath, clause.Span, $"Duplicate where-clause for type parameter '{clause.TypeParameter}'.");
			if (clause.Constraints.Count == 0)
				Add(filePath, clause.Span, $"Generic constraint for '{clause.TypeParameter}' is empty.");
		}
		if (typeParameters.Count == 0)
			Add(filePath, declarationSpan, "where constraints require at least one generic type parameter.");
	}

	private void ValidateImplDeclarations() {
		foreach (var (filePath, impl) in _implDeclarations) {
			if (impl.TargetType is not NamedTypeSyntax target) {
				Add(filePath, impl.TargetType.Span, "impl target must currently be a named type specialization.");
				continue;
			}
			if (!_typesByName.ContainsKey(target.Name) && !_delegatesByName.ContainsKey(target.Name))
				Add(filePath, target.Span, $"impl target type '{target.Name}' is not declared in the imported source graph.");

			if (impl.InterfaceType is not NamedTypeSyntax iface) continue;
			if (!_typesByName.TryGetValue(iface.Name, out var interfaceTemplate)
				|| interfaceTemplate.Declaration.DeclarationKind != TypeDeclarationKind.Interface) {
				Add(filePath, iface.Span, $"impl conformance target '{DescribeType(iface)}' is not an interface.");
				continue;
			}

			var implemented = impl.Members.OfType<FunctionDeclarationSyntax>()
				.GroupBy(member => member.Name, StringComparer.Ordinal)
				.ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
			foreach (var required in interfaceTemplate.Declaration.Members.OfType<FunctionDeclarationSyntax>()) {
				if (!implemented.TryGetValue(required.Name, out var candidates)) {
					Add(filePath, impl.Span, $"impl {DescribeType(target)} : {DescribeType(iface)} is missing member '{required.Name}'.");
					continue;
				}
				var requiredShape = GenericDeclarationShape(interfaceTemplate.FilePath, required);
				var actual = candidates.FirstOrDefault(candidate => string.Equals(GenericDeclarationShape(filePath,
					candidate), requiredShape, StringComparison.Ordinal));
				if (actual is null)
					Add(filePath, impl.Span, $"impl {DescribeType(target)} : {DescribeType(iface)} has no overload matching '{required.Name}{requiredShape}'.");
			}
		}
	}

	private void CollectFunction(
		string filePath,
		FunctionDeclarationSyntax declaration,
		string symbolName,
		ObjectTypeSymbol? receiverType = null,
		IReadOnlyDictionary<string, ResolvedType>? typeSubstitutions = null,
		bool isConstructor = false,
		bool isFinalizer = false,
		ConstructorInitializerSyntax? constructorInitializer = null) {
		if (declaration.Attributes.Any(a => string.Equals(a.Name, "Jit", StringComparison.Ordinal))
			&& declaration.Attributes.Any(a => string.Equals(a.Name, "NoJit", StringComparison.Ordinal))) {
			Add(filePath, declaration.Span, $"Function '{symbolName}' cannot use [Jit] and [NoJit] at the same time.");
			return;
		}

		if (declaration.TypeParameters.Count != 0) {
			if (isConstructor || isFinalizer) {
				Add(filePath, declaration.Span, $"'{symbolName}' cannot declare method type parameters.");
				return;
			}
			if (receiverType is not null
				&& declaration.Modifiers.Any(modifier => modifier.Kind is SyntaxKind.VirtualKeyword or SyntaxKind.OverrideKeyword or SyntaxKind.AbstractKeyword)) {
				Add(filePath, declaration.Span,
					$"Virtual/abstract generic instance method '{symbolName}' is not enabled yet; generic instance methods are currently statically monomorphized.");
				return;
			}
			ValidateGenericConstraintDeclaration(filePath, declaration.TypeParameters, declaration.Constraints,
				declaration.Span);
			var templates = GetOrCreateList(_genericFunctionsByName, symbolName);
			var genericShape = GenericDeclarationShape(filePath, declaration);
			if (templates.Any(existing => CyberPath.Comparer.Equals(existing.FilePath, filePath)
				&& string.Equals(GenericDeclarationShape(existing.FilePath, existing.Declaration), genericShape, StringComparison.Ordinal))) {
				Add(filePath, declaration.Span, $"Duplicate generic overload '{symbolName}{genericShape}'.");
				return;
			}
			templates.Add(new GenericFunctionTemplate(filePath, symbolName, declaration, receiverType,
				typeSubstitutions ?? new Dictionary<string, ResolvedType>(StringComparer.Ordinal)));
			return;
		}

		var returnType = ResolveSemanticType(filePath, declaration.ReturnType, allowVoid: true, typeSubstitutions);
		var parameterTypes = new ResolvedType[declaration.Parameters.Count];
		var valid = returnType is not null;
		for (var i = 0; i < declaration.Parameters.Count; i++) {
			var parameter = declaration.Parameters[i];
			var type = ResolveSemanticType(filePath, parameter.Type, allowVoid: false, typeSubstitutions);
			if (type is null) valid = false;
			parameterTypes[i] = type ?? new ResolvedType(CyberLowType.I32, "i32");
		}

		ResolvedType? errorType = null;
		if (declaration.ThrowsType is not null) {
			errorType = ResolveSemanticType(filePath, declaration.ThrowsType, allowVoid: false, typeSubstitutions);
			if (errorType is null) valid = false;
		}
		if (!valid) return;

		var passingModes = declaration.Parameters.Select(parameter => parameter.PassingMode).ToArray();
		var signature = OverloadSignature(parameterTypes, passingModes);

		_functionOverloadsByName.TryGetValue(symbolName, out var existingFunctions);
		var matchingSignatures = existingFunctions is null
			? Array.Empty<FunctionSymbol>()
			: existingFunctions.Where(existing => string.Equals(
				OverloadSignature(existing.ParameterSemanticTypes, existing.ParameterPassingModes), signature,
				StringComparison.Ordinal)).ToArray();
		if (matchingSignatures.Length != 0 && (receiverType is not null
			|| HasModifier(declaration.Modifiers, SyntaxKind.ExportKeyword)
			|| matchingSignatures.Any(existing => CyberPath.Comparer.Equals(existing.FilePath, filePath)
				|| existing.ReceiverType is not null
				|| HasModifier(existing.Declaration.Modifiers, SyntaxKind.ExportKeyword)))) {
			Add(filePath, declaration.Span,
				$"Duplicate overload '{symbolName}{FormatOverloadSignature(parameterTypes, passingModes)}'. Return type does not participate in overload resolution.");
			return;
		}
		if (_hostFunctionOverloadsByName.TryGetValue(symbolName, out var existingHosts)
			&& existingHosts.Any(existing => string.Equals(OverloadSignature(existing.ParameterTypes, existing.ParameterPassingModes), signature, StringComparison.Ordinal))) {
			Add(filePath, declaration.Span,
				$"Duplicate imported overload '{symbolName}{FormatOverloadSignature(parameterTypes, passingModes)}'.");
			return;
		}

		if (HasModifier(declaration.Modifiers, SyntaxKind.AsyncKeyword)) {
			for (var i = 0; i < declaration.Parameters.Count; i++) {
				if (declaration.Parameters[i].PassingMode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword
					|| parameterTypes[i].IsReference)
					Add(filePath, declaration.Parameters[i].Span,
						$"Async function '{symbolName}' cannot accept borrowed/by-reference parameter '{declaration.Parameters[i].Name}' because the borrow could cross suspension.");
			}
			if (HasErrors()) return;
		}

		var compilerIntrinsic = GetCompilerIntrinsicName(declaration);
		var runtimeImport = GetRuntimeImportName(declaration);
		var nativeImport = GetNativeImportName(declaration);

		// Standard-library intrinsics describe a source-level API without exposing the
		// Lumine host ABI in Cyber source. They are compiler-owned and lower to the
		// backend-neutral host/intrinsic boundary; Lumine binds them internally while
		// native backends generate target-specific code. User projects may not forge
		// these declarations.
		if (compilerIntrinsic is not null) {
			if (IsUserProjectSource(filePath)) {
				Add(filePath, declaration.Span,
					"[CompilerIntrinsic] is reserved for the Cyber standard library/compiler.");
				return;
			}
			if (string.IsNullOrWhiteSpace(compilerIntrinsic)) {
				Add(filePath, declaration.Span,
					$"[CompilerIntrinsic] on '{symbolName}' requires one non-empty intrinsic id.");
				return;
			}
			if (runtimeImport is not null || nativeImport is not null) {
				Add(filePath, declaration.Span,
					$"Compiler intrinsic '{symbolName}' cannot also use RuntimeImport/NativeImport.");
				return;
			}
			if (declaration.Body is not null || declaration.ExpressionBody is not null) {
				Add(filePath, declaration.Span, $"Compiler intrinsic '{symbolName}' must not have a Cyber body.");
				return;
			}
			var importIndex = GetOrAddHostImport(new CyberLowHostImport(
				compilerIntrinsic, returnType!.LowType, parameterTypes.Select(t => t.LowType).ToArray()));
			var intrinsic = new HostFunctionSymbol(importIndex, symbolName, returnType!, parameterTypes, passingModes);
			GetOrCreateList(_hostFunctionOverloadsByName, symbolName).Add(intrinsic);
			_hostFunctionsByName.TryAdd(symbolName, intrinsic);
			return;
		}

		// In systems/native projects an ordinary bodyless `extern fn foo(...)` binds the
		// linker symbol `foo` automatically. [NativeImport("other_symbol")] remains the
		// advanced escape hatch for renamed/mangled symbols, so normal C ABI interop does
		// not force source code to carry compiler/runtime plumbing attributes.
		if (runtimeImport is null && nativeImport is null
			&& declaration.Body is null && declaration.ExpressionBody is null
			&& HasModifier(declaration.Modifiers, SyntaxKind.ExternKeyword)
			&& _project.Target.IsNative && _project.Sandbox.AllowNativeInterop)
			nativeImport = declaration.Name;

		if (runtimeImport is not null && _project.Sandbox.IsGameScript && IsUserProjectSource(filePath)) {
			Add(filePath, declaration.Span,
				$"Direct [RuntimeImport] is an internal host ABI mechanism and is unavailable in sandbox profile '{_project.Sandbox.Profile}'. Use the Joy/Cyber SDK API exposed by the host instead.");
			return;
		}

		if (runtimeImport is not null && nativeImport is not null) {
			Add(filePath, declaration.Span,
				$"Function '{symbolName}' cannot use both [RuntimeImport] and [NativeImport].");
			return;
		}

		if (nativeImport is not null) {
			if (!_project.Sandbox.AllowNativeInterop) {
				Add(filePath, declaration.Span,
					$"[NativeImport] function '{symbolName}' is disabled by sandbox profile '{_project.Sandbox.Profile}'.");
				return;
			}
			if (!_project.Target.IsNative) {
				Add(filePath, declaration.Span,
					$"[NativeImport] function '{symbolName}' requires target runtime=native with an ABI-capable backend.");
				return;
			}
			if (receiverType is not null) {
				Add(filePath, declaration.Span,
					$"[NativeImport] function '{symbolName}' must be a top-level/static function.");
				return;
			}
			if (!HasModifier(declaration.Modifiers, SyntaxKind.ExternKeyword)) {
				Add(filePath, declaration.Span, $"[NativeImport] function '{symbolName}' must be declared extern.");
				return;
			}
			if (nativeImport.Length == 0) {
				Add(filePath, declaration.Span,
					$"[NativeImport] on '{symbolName}' requires exactly one non-empty native symbol name.");
				return;
			}
			if (declaration.Body is not null || declaration.ExpressionBody is not null) {
				Add(filePath, declaration.Span, $"Native import '{symbolName}' must not have a Cyber body.");
				return;
			}
			if (declaration.ThrowsType is not null || declaration.IsThrowable || HasModifier(declaration.Modifiers,
				SyntaxKind.AsyncKeyword)) {
				Add(filePath, declaration.Span,
					$"Native import '{symbolName}' cannot be async or declare throws/throwable across the native ABI boundary.");
				return;
			}
			if (declaration.Parameters.Any(parameter => parameter.PassingMode is not null)) {
				Add(filePath, declaration.Span,
					$"Native import '{symbolName}' must use value/raw-pointer parameters; in/ref/out/move are Cyber calling-convention features.");
				return;
			}
			if (!IsNativeAbiResolvedType(returnType!, allowVoid: true)
				|| parameterTypes.Any(type => !IsNativeAbiResolvedType(type, allowVoid: false))) {
				Add(filePath, declaration.Span,
					$"Native import '{symbolName}' currently supports ABI-safe scalar/enum values, function pointers and raw pointers. bool/char and aggregate-by-value parameters require an explicit ABI wrapper.");
				return;
			}

			var nativeHostImport = new CyberLowHostImport(
				"native.c:" + nativeImport,
				returnType!.LowType,
				parameterTypes.Select(t => t.LowType).ToArray());

			// Multiple Cyber declarations may intentionally bind the same C linker
			// symbol (for example a platform diagnostics module and a window module
			// both importing MessageBoxA). LLVM permits only one declaration of a
			// given symbol in a module, so canonicalize identical imports here. A
			// differing ABI is a source error rather than something to defer to clang.
			var conflictingNativeImport = _hostImports.FirstOrDefault(existing =>
				string.Equals(existing.Name, nativeHostImport.Name, StringComparison.Ordinal)
				&& (existing.ReturnType != nativeHostImport.ReturnType
					|| !existing.ParameterTypes.SequenceEqual(nativeHostImport.ParameterTypes)));
			if (conflictingNativeImport is not null) {
				Add(filePath, declaration.Span,
					$"Native symbol '{nativeImport}' is already imported with ABI '{FormatNativeHostImportSignature(conflictingNativeImport)}', but '{symbolName}' declares '{FormatNativeHostImportSignature(nativeHostImport)}'. A native linker symbol must have one ABI signature per project.");
				return;
			}

			var importIndex = GetOrAddHostImport(nativeHostImport);
			var host = new HostFunctionSymbol(importIndex, symbolName, returnType!, parameterTypes, passingModes);
			GetOrCreateList(_hostFunctionOverloadsByName, symbolName).Add(host);
			_hostFunctionsByName.TryAdd(symbolName, host); // compatibility for old single-import paths
			return;
		}

		if (runtimeImport is not null) {
			if (!_project.Sandbox.IsRuntimeImportAllowed(runtimeImport, out var deniedCapability)) {
				Add(filePath, declaration.Span,
					$"Runtime import '{runtimeImport}' is disabled by sandbox profile '{_project.Sandbox.Profile}' ({deniedCapability}).");
				return;
			}
			if (receiverType is not null) {
				Add(filePath, declaration.Span,
					$"Instance [RuntimeImport] method '{symbolName}' requires an explicit static ABI wrapper.");
				return;
			}
			if (runtimeImport.Length == 0) {
				Add(filePath, declaration.Span,
					$"[RuntimeImport] on '{symbolName}' requires exactly one non-empty string argument.");
				return;
			}
			if (declaration.Body is not null || declaration.ExpressionBody is not null) {
				Add(filePath, declaration.Span, $"Runtime import '{symbolName}' must not have a Cyber body.");
				return;
			}
			if (declaration.ThrowsType is not null || declaration.IsThrowable) {
				Add(filePath, declaration.Span,
					$"Runtime import '{symbolName}' cannot declare throws/throwable in this ABI version.");
				return;
			}

			var importIndex = _hostImports.Count;
			_hostImports.Add(new CyberLowHostImport(runtimeImport, returnType!.LowType,
				parameterTypes.Select(t => t.LowType).ToArray()));
			var host = new HostFunctionSymbol(importIndex, symbolName, returnType!, parameterTypes, passingModes);
			GetOrCreateList(_hostFunctionOverloadsByName, symbolName).Add(host);
			_hostFunctionsByName.TryAdd(symbolName, host);
			return;
		}

		var isNativeExport = _project.Target.IsNative
			&& _project.OutputType == CyberOutputType.Library
			&& HasModifier(declaration.Modifiers, SyntaxKind.ExportKeyword);
		if (isNativeExport) {
			if (receiverType is not null) {
				Add(filePath, declaration.Span,
					$"Native export '{symbolName}' must currently be top-level/static. Exported instance-object ABI requires an explicit opaque-handle adapter.");
				return;
			}
			if (declaration.IsThrowable || declaration.ThrowsType is not null || HasModifier(declaration.Modifiers,
				SyntaxKind.AsyncKeyword)) {
				Add(filePath, declaration.Span,
					$"Native export '{symbolName}' cannot be async or throwing; expose an ABI-safe Result/status adapter instead.");
				return;
			}
			if (declaration.Parameters.Any(parameter => parameter.PassingMode is not null)) {
				Add(filePath, declaration.Span,
					$"Native export '{symbolName}' cannot expose in/ref/out/move directly; use raw pointers/value parameters at the native boundary.");
				return;
			}
			if (!IsNativeAbiResolvedType(returnType!, allowVoid: true)
				|| parameterTypes.Any(type => !IsNativeAbiResolvedType(type, allowVoid: false))) {
				Add(filePath, declaration.Span,
					$"Native export '{symbolName}' uses a type outside the stable C/C++ bridge ABI. Use scalar/enum/function-pointer/raw-pointer values or an explicit adapter.");
				return;
			}
		}

		var physicalName = matchingSignatures.Length != 0
			? BuildModulePhysicalFunctionName(filePath, symbolName, signature)
			: BuildPhysicalFunctionName(
				symbolName,
				parameterTypes,
				passingModes,
				exported: HasModifier(declaration.Modifiers, SyntaxKind.ExportKeyword),
				overloaded: existingFunctions is { Count: > 0 });

		PrecompiledFunctionRef? precompiled = null;
		var abstractInstanceMethod = receiverType is not null && HasModifier(declaration.Modifiers,
			SyntaxKind.AbstractKeyword);
		var hasBody = declaration.Body is not null || declaration.ExpressionBody is not null;
		var needsPackageBody = !hasBody && !abstractInstanceMethod;
		// `new(...) {}` is a syntactically required constructor stub in the
		// stripped CYLIB projection. Prefer its verified IR when available;
		// a generic constructor is intentionally compiled from its template.
		var mayLinkConstructor = isConstructor && filePath.StartsWith("cylib://", StringComparison.Ordinal);
		if (needsPackageBody || mayLinkConstructor) {
			var found = TryResolvePrecompiledFunction(filePath, symbolName, physicalName,
				declaration, parameterTypes, receiverType is not null, out precompiled);
			if (!found && needsPackageBody) {
				Add(filePath, declaration.Span,
					$"Function '{declaration.Name}' has no body. Use 'extern fn' for native C ABI symbols in trusted native projects, a host SDK wrapper for Lumine imports, or package a portable IR implementation in CYLIB IRBC.");
				return;
			}
			if (found && precompiled is null) return;
		}
		if (abstractInstanceMethod && receiverType is not null && !receiverType.IsAbstract) {
			Add(filePath, declaration.Span, $"Abstract method '{symbolName}' requires an abstract declaring class.");
			return;
		}

		var symbol = new FunctionSymbol(
			_functions.Count,
			filePath,
			physicalName,
			symbolName,
			declaration,
			returnType!,
			parameterTypes,
			errorType,
			declaration.IsThrowable,
			precompiled,
			typeSubstitutions: typeSubstitutions,
			receiverType: receiverType,
			isConstructor: isConstructor,
			isFinalizer: isFinalizer,
			constructorInitializer: constructorInitializer);
		if (precompiled is not null && !ValidatePrecompiledSignature(symbol, precompiled))
			return;
		_functions.Add(symbol);
		_functionsByName.Add(symbol.Name, symbol);
		GetOrCreateList(_functionOverloadsByName, symbolName).Add(symbol);
		if (receiverType is not null) {
			if (isConstructor) GetOrCreateList(_constructorsByType, receiverType.Key).Add(symbol);
			else if (isFinalizer) _finalizersByType[receiverType.Key] = symbol;
			else GetOrCreateList(_instanceMethodsByQualifiedName, $"{receiverType.Key}.{declaration.Name}").Add(symbol);
		}
	}

	private static List<TValue> GetOrCreateList<TValue>(Dictionary<string, List<TValue>> dictionary, string key) {
		if (!dictionary.TryGetValue(key, out var list)) {
			list = [];
			dictionary.Add(key, list);
		}
		return list;
	}

	private string GenericDeclarationShape(string filePath, FunctionDeclarationSyntax declaration) =>
		$"<{declaration.TypeParameters.Count}>({string.Join(",", declaration.Parameters.Select(parameter => $"{parameter.PassingMode}:{CanonicalSyntaxTypeIdentity(filePath, parameter.Type)}"))})";

	private string CanonicalSyntaxTypeIdentity(string filePath, TypeSyntax type) => type switch {
		NamedTypeSyntax named => named.TypeArguments.Count == 0
			? CanonicalSystemTypeName(filePath, named.Name)
			: $"{CanonicalSystemTypeName(filePath, named.Name)}<{string.Join(",", named.TypeArguments.Select(argument => CanonicalSyntaxTypeIdentity(filePath, argument)))}>",
		PointerTypeSyntax pointer => CanonicalSyntaxTypeIdentity(filePath, pointer.ElementType) + "*",
		ReferenceTypeSyntax reference => (reference.Readonly ? "readonly " : string.Empty) + CanonicalSyntaxTypeIdentity(filePath, reference.ElementType) + "&",
		NullableTypeSyntax nullable => CanonicalSyntaxTypeIdentity(filePath, nullable.ElementType) + "?",
		ArrayTypeSyntax array => CanonicalSyntaxTypeIdentity(filePath, array.ElementType) + "[]",
		FunctionTypeSyntax function => $"fn({string.Join(",", function.Parameters.Select(parameter => CanonicalSyntaxTypeIdentity(filePath, parameter)))}) -> {CanonicalSyntaxTypeIdentity(filePath, function.ReturnType)}",
		FunctionPointerTypeSyntax functionPointer => $"fn*({string.Join(",", functionPointer.Parameters.Select(parameter => CanonicalSyntaxTypeIdentity(filePath, parameter)))}) -> {CanonicalSyntaxTypeIdentity(filePath, functionPointer.ReturnType)}",
		_ => DescribeType(type)
	};

	private string CanonicalSystemIntegerName(string filePath, string name) {
		var shortVisible = CanUseSystemIntegerShortName(filePath, name)
			&& !_typesByName.ContainsKey(name)
			&& !_typeAliasesByName.ContainsKey(name)
			&& !_delegatesByName.ContainsKey(name)
			&& !_cAbiTypesByName.ContainsKey(name);
		return CyberSystemIntegerTypes.TryResolve(name, shortVisible, out var primitive) ? primitive : name;
	}

	private string CanonicalSystemTypeName(string filePath, string name) {
		var integer = CanonicalSystemIntegerName(filePath, name);
		if (!string.Equals(integer, name, StringComparison.Ordinal)) return integer;

		var shortVisible = CanUseSystemLibraryShortName(filePath, name)
			&& !_typesByName.ContainsKey(name)
			&& !_typeAliasesByName.ContainsKey(name)
			&& !_delegatesByName.ContainsKey(name)
			&& !_cAbiTypesByName.ContainsKey(name);
		var visible = shortVisible ? VisibleSystemLibraryNames(filePath) : null;
		return CyberSystemLibraryTypes.TryResolve(name, visible, out var descriptor)
			? descriptor.Name
			: name;
	}

	private static string OverloadSignature(IReadOnlyList<ResolvedType> parameterTypes,
		IReadOnlyList<SyntaxKind?> passingModes) =>
		string.Join("|", parameterTypes.Select((type, index) => $"{(int?)(passingModes[index]) ?? -1}:{type.Key}"));

	private static string FormatOverloadSignature(IReadOnlyList<ResolvedType> parameterTypes,
		SyntaxKind?[] passingModes) =>
		"(" + string.Join(", ", parameterTypes.Select((type, index) => passingModes[index] is null ? type.Key : $"{OverloadModeText(passingModes[index])} {type.Key}")) + ")";

	private static string OverloadModeText(SyntaxKind? kind) => kind switch {
		SyntaxKind.InKeyword => "in",
		SyntaxKind.RefKeyword => "ref",
		SyntaxKind.OutKeyword => "out",
		SyntaxKind.MoveKeyword => "move",
		_ => "value"
	};

	private string BuildModulePhysicalFunctionName(string filePath, string symbolName, string signature) {
		// Native/internal mangling, not an externally visible C ABI symbol.
		// Include the owner so identically typed exports of distinct modules never
		// collide in Low IR. Source spelling is still preserved for diagnostics.
		var owner = filePath.StartsWith("cylib://", StringComparison.Ordinal)
			? filePath
			: Path.GetRelativePath(_project.ProjectDirectory, filePath);
		var identity = owner.Replace('\\', '/') + "|" + symbolName + "|" + signature;
		var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20].ToLowerInvariant();
		return "__cyber_module_" + SanitizeNativeIdentifier(symbolName) + "_" + hash;
	}

	private static string BuildPhysicalFunctionName(
		string sourceName,
		IReadOnlyList<ResolvedType> parameterTypes,
		IReadOnlyList<SyntaxKind?> passingModes,
		bool exported,
		bool overloaded) {
		if (!exported && !overloaded) return sourceName;
		var signature = OverloadSignature(parameterTypes, passingModes);
		var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sourceName + "|" + signature)))[..16].ToLowerInvariant();
		if (exported)
			return $"__cyber_export_{SanitizeNativeIdentifier(sourceName)}_{hash}";
		return $"{sourceName}__ov_{hash}";
	}

	private static string SanitizeNativeIdentifier(string name) {
		var builder = new StringBuilder(name.Length + 8);
		foreach (var ch in name)
			builder.Append(char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_');
		if (builder.Length == 0 || char.IsDigit(builder[0])) builder.Insert(0, '_');
		return builder.ToString();
	}

	private FunctionSymbol? InstantiateGenericFunction(
		GenericFunctionTemplate template,
		IReadOnlyList<ResolvedType> argumentTypes,
		TextSpan callSpan,
		IReadOnlyList<ResolvedType>? explicitTypeArguments = null) {
		var declaration = template.Declaration;
		if (argumentTypes.Count != declaration.Parameters.Count) {
			Add(template.FilePath, callSpan,
				$"Generic function '{template.SymbolName}' expects {declaration.Parameters.Count} argument(s), got {argumentTypes.Count}.");
			return null;
		}

		var substitutions = new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
		foreach (var pair in template.DeclaringTypeSubstitutions)
			substitutions[pair.Key] = pair.Value;
		if (explicitTypeArguments is not null) {
			if (explicitTypeArguments.Count != declaration.TypeParameters.Count) {
				Add(template.FilePath, callSpan,
					$"Generic function '{template.SymbolName}' expects {declaration.TypeParameters.Count} type argument(s), got {explicitTypeArguments.Count}.");
				return null;
			}
			for (var i = 0; i < declaration.TypeParameters.Count; i++)
				substitutions[declaration.TypeParameters[i]] = explicitTypeArguments[i];
		}
		var typeParameters = new HashSet<string>(declaration.TypeParameters, StringComparer.Ordinal);
		// Explicit type arguments are authoritative, exactly as in C#/C++. Do not first
		// infer an unsuffixed literal as i32 and then report a false conflict with T=u64;
		// the normal call argument compiler will contextually type/check it against the
		// specialized parameter type. Inference is used only when <T...> is omitted.
		if (explicitTypeArguments is null) {
			for (var i = 0; i < declaration.Parameters.Count; i++)
				InferGenericSubstitutions(template.FilePath, declaration.Parameters[i].Type, argumentTypes[i],
					typeParameters, substitutions, callSpan);
		}

		var missing = declaration.TypeParameters.Where(name => !substitutions.ContainsKey(name)).ToArray();
		if (missing.Length != 0) {
			Add(template.FilePath, callSpan,
				$"Cannot infer generic type argument(s) {string.Join(", ", missing)} for '{template.SymbolName}'. " +
				"Provide explicit type arguments or parameters that expose every type parameter.");
			return null;
		}

		foreach (var constraint in declaration.Constraints) {
			if (!substitutions.TryGetValue(constraint.TypeParameter, out var actual))
				continue;
			foreach (var required in constraint.Constraints)
				if (!SatisfiesGenericConstraint(template.FilePath, actual, required, substitutions, constraint.Span))
					return null;
		}

		var specializationKey = template.FilePath + "|" + template.SymbolName + GenericDeclarationShape(template.FilePath, declaration) + "<" +
			string.Join(",", declaration.TypeParameters.Select(name => substitutions[name].Key)) + ">";
		if (_genericFunctionSpecializations.TryGetValue(specializationKey, out var cached))
			return cached;

		var returnType = ResolveSemanticType(template.FilePath, declaration.ReturnType, allowVoid: true, substitutions);
		if (returnType is null) return null;

		var parameterTypes = new ResolvedType[declaration.Parameters.Count];
		for (var i = 0; i < parameterTypes.Length; i++) {
			var resolved = ResolveSemanticType(template.FilePath, declaration.Parameters[i].Type, allowVoid: false,
				substitutions);
			if (resolved is null) return null;
			parameterTypes[i] = resolved;
		}

		ResolvedType? errorType = null;
		if (declaration.ThrowsType is not null) {
			errorType = ResolveSemanticType(template.FilePath, declaration.ThrowsType, allowVoid: false, substitutions);
			if (errorType is null) return null;
		}

		if (GetRuntimeImportName(declaration) is not null) {
			Add(template.FilePath, declaration.Span,
				"Generic [RuntimeImport] declarations are not supported; wrap the host ABI in a non-generic Cyber function.");
			return null;
		}

		var mangled = MangleGenericFunction(template.SymbolName,
			declaration.TypeParameters.Select(name => substitutions[name].Key));
		if (_genericFunctionsByName.TryGetValue(template.SymbolName, out var sameNameTemplates)
			&& sameNameTemplates.Any(candidate => !CyberPath.Comparer.Equals(candidate.FilePath, template.FilePath)
				&& string.Equals(GenericDeclarationShape(candidate.FilePath, candidate.Declaration), GenericDeclarationShape(template.FilePath, declaration), StringComparison.Ordinal)))
			mangled = BuildModulePhysicalFunctionName(template.FilePath, mangled, specializationKey);
		var symbol = new FunctionSymbol(
			_functions.Count,
			template.FilePath,
			mangled,
			template.SymbolName,
			declaration,
			returnType,
			parameterTypes,
			errorType,
			declaration.IsThrowable,
			precompiled: null,
			typeSubstitutions: substitutions,
			receiverType: template.ReceiverType);
		_functions.Add(symbol);
		_genericFunctionSpecializations.Add(specializationKey, symbol);
		return symbol;
	}

	private void InferGenericSubstitutions(
		string filePath,
		TypeSyntax parameterSyntax,
		ResolvedType actual,
		HashSet<string> typeParameters,
		Dictionary<string, ResolvedType> substitutions,
		TextSpan span) {
		if (parameterSyntax is NamedTypeSyntax { TypeArguments.Count: 0 } named &&
			typeParameters.Contains(named.Name)) {
			if (substitutions.TryGetValue(named.Name, out var existing)) {
				if (!string.Equals(existing.Key, actual.Key, StringComparison.Ordinal))
					Add(filePath, span, $"Conflicting inference for generic parameter '{named.Name}': '{existing.Key}' and '{actual.Key}'.");
			} else {
				substitutions.Add(named.Name, actual);
			}
			return;
		}

		// Nested inference for the canonical runtime containers is deterministic because
		// ResolvedType keeps the awaited type for Task<T>. Other containers are validated
		// after substitution and currently require their generic parameter to be inferred
		// from another direct parameter.
		if (parameterSyntax is NamedTypeSyntax { Name: "Task", TypeArguments.Count: 1 }
			&& actual.AwaitedType is not null) {
			InferGenericSubstitutions(filePath, ((NamedTypeSyntax)parameterSyntax).TypeArguments[0], actual.AwaitedType,
				typeParameters, substitutions, span);
		}
	}

	private bool SatisfiesGenericConstraint(
		string filePath,
		ResolvedType actual,
		TypeSyntax constraintSyntax,
		Dictionary<string, ResolvedType> substitutions,
		TextSpan span) {
		if (constraintSyntax is not NamedTypeSyntax required) {
			Add(filePath, span, $"Constraint '{DescribeType(constraintSyntax)}' is not a named type/interface constraint.");
			return false;
		}

		if (required.TypeArguments.Count == 0 && substitutions.TryGetValue(required.Name, out var same))
			return string.Equals(actual.Key, same.Key, StringComparison.Ordinal);

		// Exact/base-type constraint.
		if (string.Equals(actual.Key, CanonicalSyntaxTypeIdentity(filePath, required), StringComparison.Ordinal))
			return true;

		var actualRoot = actual.Key.Split('<', 2)[0];
		if (!_typesByName.TryGetValue(required.Name, out var requiredTemplate)) {
			Add(filePath, span, $"Unknown generic constraint type '{required.Name}'.");
			return false;
		}

		if (requiredTemplate.Declaration.DeclarationKind == TypeDeclarationKind.Interface) {
			var implemented = _implDeclarations.Any(pair =>
				pair.Declaration.TargetType is NamedTypeSyntax target && string.Equals(target.Name, actualRoot, StringComparison.Ordinal)
				&& pair.Declaration.InterfaceType is NamedTypeSyntax iface && string.Equals(iface.Name, required.Name, StringComparison.Ordinal));
			if (implemented) return true;
		} else if (_typesByName.TryGetValue(actualRoot, out var actualTemplate)) {
			foreach (var baseType in actualTemplate.Declaration.BaseTypes)
				if (baseType is NamedTypeSyntax baseNamed && string.Equals(baseNamed.Name, required.Name,
					StringComparison.Ordinal))
					return true;
		}

		Add(filePath, span, $"Type '{actual.Key}' does not satisfy generic constraint '{DescribeType(required)}'.");
		return false;
	}

	private static string MangleGenericFunction(string name, IEnumerable<string> arguments) {
		const ulong offset = 14695981039346656037UL;
		const ulong prime = 1099511628211UL;
		var key = name + "<" + string.Join(",", arguments) + ">";
		var hash = offset;
		foreach (var b in Encoding.UTF8.GetBytes(key)) {
			hash ^= b;
			hash = unchecked(hash * prime);
		}
		return $"{name}$g${hash:x16}";
	}

	private bool TryResolvePrecompiledFunction(
		string filePath,
		string sourceName,
		string physicalName,
		FunctionDeclarationSyntax declaration,
		IReadOnlyList<ResolvedType> parameterTypes,
		bool hasReceiver,
		out PrecompiledFunctionRef? precompiled) {
		precompiled = null;
		if (!_librariesByVirtualPath.TryGetValue(filePath, out var library))
			return false;

		var metadata = FindLibraryFunction(library, sourceName, declaration);
		if (metadata is null || !string.Equals(metadata.ImplementationKind, "portable-ir", StringComparison.Ordinal))
			return false;

		CyberLowModule? module;
		try {
			module = library.LoadPortableIr();
		} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
			Add(filePath, declaration.Span,
				$"Cannot load portable IR for '{sourceName}' from '{library.Manifest.Module}': {ex.Message}");
			return true;
		}

		if (module is null) {
			Add(filePath, declaration.Span,
				$"CYLIB function '{sourceName}' is marked portable-ir, but library '{library.Manifest.Module}' has no IRBC section.");
			return true;
		}

		var expectedLowTypes = (hasReceiver
			? new[] { CyberLowType.Ptr }.Concat(parameterTypes.Select((type, index) =>
				declaration.Parameters[index].PassingMode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword
					? CyberLowType.Ptr : type.LowType))
			: parameterTypes.Select((type, index) =>
				declaration.Parameters[index].PassingMode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword
					? CyberLowType.Ptr : type.LowType)).ToArray();
		var semanticKey = OverloadSignature(parameterTypes,
			declaration.Parameters.Select(parameter => parameter.PassingMode).ToArray());
		var candidates = module.Functions
			.Select((function, index) => (function, index))
			.Where(item => string.Equals(item.function.DebugInfo?.DisplayName, sourceName, StringComparison.Ordinal)
				|| string.Equals(item.function.Name, physicalName, StringComparison.Ordinal)
				|| string.Equals(item.function.Name, sourceName, StringComparison.Ordinal))
			.Where(item => item.function.ParameterTypes.SequenceEqual(expectedLowTypes))
			.Where(item => string.Equals(item.function.DebugInfo?.OverloadKey, semanticKey, StringComparison.Ordinal))
			.Where(item => item.function.DebugInfo is null ||
				CyberPath.Comparer.Equals(item.function.DebugInfo.SourcePath, filePath))
			.ToArray();
		if (candidates.Length == 0) {
			Add(filePath, declaration.Span,
				$"CYLIB overload '{sourceName}{FormatOverloadSignature(parameterTypes, declaration.Parameters.Select(p => p.PassingMode).ToArray())}' is marked portable-ir, but IRBC in '{library.Manifest.Module}' has no matching physical signature.");
			return true;
		}
		if (candidates.Length > 1) {
			Add(filePath, declaration.Span,
				$"CYLIB overload '{sourceName}' is ambiguous inside IRBC '{library.Manifest.Module}'. Repack the library with current overload metadata.");
			return true;
		}

		precompiled = new PrecompiledFunctionRef(library, candidates[0].index);
		return true;
	}

	private static CyberLibraryFunction? FindLibraryFunction(
		CyberCompiledLibrary library,
		string sourceName,
		FunctionDeclarationSyntax declaration) {
		var dot = sourceName.IndexOf('.');
		IEnumerable<CyberLibraryFunction> candidates;
		if (dot < 0) {
			candidates = library.Symbols.Functions.Where(function =>
				string.Equals(function.Name, sourceName, StringComparison.Ordinal));
		} else {
			var typeName = sourceName[..dot];
			var functionName = sourceName[(dot + 1)..];
			candidates = library.Symbols.Types
				.FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))?
				.Functions.Where(function => string.Equals(function.Name, functionName, StringComparison.Ordinal))
				?? Enumerable.Empty<CyberLibraryFunction>();
		}

		var byArity = candidates.Where(function => function.Parameters.Count == declaration.Parameters.Count).ToArray();
		var expected = declaration.Parameters.Select(parameter => CyberIdeSymbolCollector.RenderType(parameter.Type)).ToArray();
		var exact = byArity.FirstOrDefault(function =>
			function.Parameters.Select(parameter => parameter.Type).SequenceEqual(expected, StringComparer.Ordinal));
		// CYLIB metadata stores canonical aliases while projected source retains
		// the user's spelling (e.g. u32/System.UInt32). A sole arity match is
		// unambiguous; the full Low IR signature check below remains authoritative.
		return exact ?? (byArity.Length == 1 ? byArity[0] : null);
	}

	private bool ValidatePrecompiledSignature(FunctionSymbol symbol, PrecompiledFunctionRef precompiled) {
		var module = precompiled.Library.LoadPortableIr()
			?? throw new InvalidDataException($"CYLIB '{precompiled.Library.Manifest.Module}' lost its IRBC section during compilation.");
		var function = module.Functions[precompiled.LocalFunctionIndex];
		if (function.ReturnType != symbol.LowReturnType) {
			Add(symbol.FilePath, symbol.Declaration.Span,
				$"Portable IR signature mismatch for '{symbol.Name}': interface returns {symbol.LowReturnType}, IRBC returns {function.ReturnType}.");
			return false;
		}
		if (!function.ParameterTypes.SequenceEqual(symbol.ParameterTypes)) {
			Add(symbol.FilePath, symbol.Declaration.Span,
				$"Portable IR signature mismatch for '{symbol.Name}': interface and IRBC parameter types differ.");
			return false;
		}
		return true;
	}

	private CyberLowFunction EmitPrecompiledFunction(FunctionSymbol symbol) {
		var precompiled = symbol.Precompiled
			?? throw new InvalidDataException($"Internal CYLIB linker error: '{symbol.Name}' has no precompiled reference.");
		var module = precompiled.Library.LoadPortableIr()
			?? throw new InvalidDataException($"CYLIB '{precompiled.Library.Manifest.Module}' has no portable IR payload.");
		var source = module.Functions[precompiled.LocalFunctionIndex];
		_pendingPrecompiled.Add(symbol.Index, precompiled);
		// Keep local indexes intact until the whole consumer function table exists.
		return new CyberLowFunction(symbol.Name, source.ReturnType,
			source.ParameterTypes.ToArray(), source.ValueTypes.ToArray(), source.Code.ToArray(),
			source.IsExported, source.DebugInfo, executionHint: source.ExecutionHint,
			nativePlacement: source.NativePlacement);
	}

	private void LinkPrecompiledModules(List<CyberLowFunction> emitted) {
		if (_pendingPrecompiled.Count == 0) return;
		var relocationJobs = new Dictionary<int, PrecompiledFunctionRef>(_pendingPrecompiled);
		// Reserve all transitive function slots before rewriting any Call index.
		foreach (var library in _pendingPrecompiled.Values.Select(item => item.Library).Distinct()) {
			var module = library.LoadPortableIr()
				?? throw new InvalidDataException($"CYLIB '{library.Manifest.Module}' has no IRBC section.");
			_ = GetPrecompiledRelocation(library, module, emitted, relocationJobs);
		}

		foreach (var (targetIndex, reference) in relocationJobs.OrderBy(pair => pair.Key)) {
			var module = reference.Library.LoadPortableIr()!;
			var context = GetPrecompiledRelocation(reference.Library, module, emitted, relocationJobs);
			var function = module.Functions[reference.LocalFunctionIndex];
			var code = function.Code.Select(instruction => RelocateInstruction(instruction, context)).ToArray();
			var name = emitted[targetIndex].Name;
			emitted[targetIndex] = new CyberLowFunction(name, function.ReturnType,
				function.ParameterTypes.ToArray(), function.ValueTypes.ToArray(), code,
				function.IsExported, function.DebugInfo, executionHint: function.ExecutionHint,
				nativePlacement: function.NativePlacement);
		}
	}

	private PrecompiledRelocationContext GetPrecompiledRelocation(
		CyberCompiledLibrary library, CyberLowModule module,
		List<CyberLowFunction> emitted,
		Dictionary<int, PrecompiledFunctionRef> relocationJobs) {
		if (_precompiledRelocations.TryGetValue(library, out var existing))
			return existing;

		var constants = new int[module.Constants.Length];
		for (var i = 0; i < constants.Length; i++)
			constants[i] = AddConstant(module.Constants[i]);

		var strings = new int[module.Strings.Length];
		for (var i = 0; i < strings.Length; i++)
			strings[i] = AddTrapString(module.Strings[i]);

		var hostImports = new int[module.HostImports.Length];
		for (var i = 0; i < hostImports.Length; i++)
			hostImports[i] = GetOrAddHostImport(module.HostImports[i]);

		var functions = new int[module.Functions.Length];
		for (var i = 0; i < functions.Length; i++) {
			var imported = module.Functions[i];
			if (_functionsByName.TryGetValue(imported.Name, out var target)
				&& target.ParameterTypes.SequenceEqual(imported.ParameterTypes)
				&& target.LowReturnType == imported.ReturnType
				&& string.Equals(OverloadSignature(target.ParameterSemanticTypes, target.ParameterPassingModes), imported.DebugInfo?.OverloadKey, StringComparison.Ordinal)
				&& string.Equals(target.SourceName, imported.DebugInfo?.DisplayName, StringComparison.Ordinal)
				&& imported.DebugInfo is not null && CyberPath.Comparer.Equals(target.FilePath, imported.DebugInfo.SourcePath)) {
				functions[i] = target.Index;
				continue;
			}

			// Physical names can change across compilation contexts. Match on
			// semantic overload identity, *not* just the Low ABI: Span<T> and
			// ReadOnlySpan<T> both lower to Ptr, but are different functions.
			var matches = _functions.Where(symbol =>
				string.Equals(symbol.SourceName, imported.DebugInfo?.DisplayName, StringComparison.Ordinal)
				&& (imported.DebugInfo is null || CyberPath.Comparer.Equals(symbol.FilePath, imported.DebugInfo.SourcePath))
				&& string.Equals(OverloadSignature(symbol.ParameterSemanticTypes, symbol.ParameterPassingModes), imported.DebugInfo?.OverloadKey, StringComparison.Ordinal)
				&& symbol.ParameterTypes.SequenceEqual(imported.ParameterTypes)
				&& symbol.LowReturnType == imported.ReturnType).ToArray();
			if (matches.Length == 1) {
				functions[i] = matches[0].Index;
				continue;
			}
			if (matches.Length > 1)
				throw new InvalidDataException($"CYLIB '{library.Manifest.Module}' has ambiguous IR relocation '{imported.Name}'.");

			// This IR-only specialization was emitted when the library was
			// compiled (e.g. Pair<usize,usize>.$ctor) and may have no matching
			// source symbol in the consumer. Carry its verified body over.
			var appended = emitted.FindIndex(function =>
				string.Equals(function.Name, imported.Name, StringComparison.Ordinal)
				&& function.ParameterTypes.SequenceEqual(imported.ParameterTypes)
				&& function.ReturnType == imported.ReturnType
				&& string.Equals(function.DebugInfo?.DisplayName, imported.DebugInfo?.DisplayName, StringComparison.Ordinal)
				&& string.Equals(function.DebugInfo?.OverloadKey, imported.DebugInfo?.OverloadKey, StringComparison.Ordinal)
				&& string.Equals(function.DebugInfo?.SourcePath, imported.DebugInfo?.SourcePath, StringComparison.Ordinal));
			if (appended >= 0) {
				functions[i] = appended;
				continue;
			}
			var newIndex = emitted.Count;
			functions[i] = newIndex;
			var uniqueName = $"$cylib${library.Manifest.Module.Replace('/', '$')}${i}";
			emitted.Add(new CyberLowFunction(uniqueName, imported.ReturnType,
				imported.ParameterTypes.ToArray(), imported.ValueTypes.ToArray(), imported.Code.ToArray(),
				imported.IsExported, imported.DebugInfo, executionHint: imported.ExecutionHint));
			relocationJobs.Add(newIndex, new PrecompiledFunctionRef(library, i));
		}

		var created = new PrecompiledRelocationContext(constants, strings, hostImports, functions);
		_precompiledRelocations.Add(library, created);
		return created;
	}

	private static string FormatNativeHostImportSignature(CyberLowHostImport import) {
		var parameters = string.Join(", ", import.ParameterTypes.Select(type => type.ToString()));
		return $"({parameters}) -> {import.ReturnType}";
	}

	private int GetOrAddHostImport(CyberLowHostImport import) {
		for (var i = 0; i < _hostImports.Count; i++) {
			var existing = _hostImports[i];
			if (string.Equals(existing.Name, import.Name, StringComparison.Ordinal)
				&& existing.ReturnType == import.ReturnType
				&& existing.ParameterTypes.SequenceEqual(import.ParameterTypes))
				return i;
		}

		_hostImports.Add(new CyberLowHostImport(import.Name, import.ReturnType, import.ParameterTypes.ToArray()));
		return _hostImports.Count - 1;
	}

	private static CyberLowInstruction RelocateInstruction(CyberLowInstruction instruction,
		PrecompiledRelocationContext relocation) => instruction.Op switch {
		CyberLowOp.Const => instruction with { B = MapIndex(relocation.Constants, instruction.B, "constant") },
		CyberLowOp.Trap => instruction with { A = MapIndex(relocation.Strings, instruction.A, "string") },
		CyberLowOp.StringLiteral => instruction with { B = MapIndex(relocation.Strings, instruction.B,
			"string literal") },
		CyberLowOp.CStringLiteral => instruction with { B = MapIndex(relocation.Strings, instruction.B,
			"C string literal") },
		CyberLowOp.Call => instruction with { B = MapIndex(relocation.Functions, instruction.B, "function") },
		CyberLowOp.FunctionAddress => instruction with { B = MapIndex(relocation.Functions, instruction.B,
			"function address") },
		CyberLowOp.CallHost => instruction with { B = MapIndex(relocation.HostImports, instruction.B, "host import") },
		_ => instruction
	};

	private static int MapIndex(int[] map, int sourceIndex, string kind) {
		if ((uint)sourceIndex >= (uint)map.Length)
			throw new InvalidDataException($"CYLIB IRBC references invalid {kind} index {sourceIndex}.");
		return map[sourceIndex];
	}

	private void InferThrowableEffects() {
		// Fixed-point effect inference. Unlike the old boolean pass, this keeps
		// known error types separate from an open `throwable` effect, so a typed
		// catch only removes the exact errors it actually handles.
		var changed = true;
		while (changed) {
			changed = false;
			foreach (var function in _functions) {
				if (function.DeclaredErrorType is not null || function.IsExplicitThrowable)
					continue;

				var effect = FunctionBodyErrors(function);
				if (function.UpdateInferredEffect(effect))
					changed = true;
			}
		}
	}

	private ErrorEffect FunctionBodyErrors(FunctionSymbol function) {
		if (function.Declaration.ExpressionBody is not null)
			return ExpressionErrors(function.Declaration.ExpressionBody);

		return function.Declaration.Body is null
			? ErrorEffect.None
			: BlockErrors(function, function.Declaration.Body);
	}

	private ErrorEffect BlockErrors(FunctionSymbol function, BlockStatementSyntax block) {
		var effect = new ErrorEffect();
		foreach (var statement in block.Statements)
			effect.UnionWith(StatementErrors(function, statement));
		return effect;
	}

	private ErrorEffect StatementErrors(FunctionSymbol function, StatementSyntax statement) {
		switch (statement) {
			case ThrowStatementSyntax @throw:
			{
				var effect = ExpressionErrors(@throw.Expression);
				var key = InferThrownTypeKey(function, @throw.Expression);
				if (key is null) effect.Open = true;
				else effect.Known.Add(key);
				return effect;
			}

			case ExpressionStatementSyntax expression:
				return ExpressionErrors(expression.Expression);

			case VariableDeclarationStatementSyntax variable:
				return variable.Initializer is null ? ErrorEffect.None : ExpressionErrors(variable.Initializer);

			case UsingVariableDeclarationStatementSyntax @using:
				return @using.Declaration.Initializer is null ? ErrorEffect.None : ExpressionErrors(@using.Declaration.Initializer);

			case ReturnStatementSyntax @return:
				return @return.Expression is null ? ErrorEffect.None : ExpressionErrors(@return.Expression);

			case AsmStatementSyntax asm:
			{
				var effect = new ErrorEffect();
				foreach (var operand in asm.Operands)
					effect.UnionWith(ExpressionErrors(operand.Expression));
				return effect;
			}

			case BlockStatementSyntax block:
				return BlockErrors(function, block);

			case IfStatementSyntax @if:
			{
				var effect = ExpressionErrors(@if.Condition);
				effect.UnionWith(StatementErrors(function, @if.Then));
				if (@if.Else is not null) effect.UnionWith(StatementErrors(function, @if.Else));
				return effect;
			}

			case WhileStatementSyntax @while:
			{
				var effect = ExpressionErrors(@while.Condition);
				effect.UnionWith(StatementErrors(function, @while.Body));
				return effect;
			}

			case LoopStatementSyntax loop:
				return StatementErrors(function, loop.Body);

			case TryStatementSyntax @try:
			{
				var body = BlockErrors(function, @try.Body);
				foreach (var clause in @try.Catches) {
					var catchKey = CanonicalSyntaxTypeIdentity(function.FilePath, clause.Type);
					body.Known.Remove(catchKey);
				}

				// An open `throwable` effect cannot be proven closed by a typed catch.
				var effect = body;
				foreach (var clause in @try.Catches)
					effect.UnionWith(BlockErrors(function, clause.Body));
				if (@try.Finally is not null)
					effect.UnionWith(BlockErrors(function, @try.Finally));
				return effect;
			}

			case MatchStatementSyntax match:
			{
				var effect = ExpressionErrors(match.Expression);
				foreach (var arm in match.Arms)
					effect.UnionWith(StatementErrors(function, arm.Body));
				return effect;
			}

			default:
				return ErrorEffect.None;
		}
	}

	private ErrorEffect ExpressionErrors(ExpressionSyntax expression) {
		switch (expression) {
			case CallExpressionSyntax call:
			{
				var effect = new ErrorEffect();
				var name = GetCallableName(call.Target);
				if (name is not null && _functionOverloadsByName.TryGetValue(name, out var overloads))
					foreach (var function in overloads) effect.UnionWith(function.GetErrorEffect());

				effect.UnionWith(ExpressionErrors(call.Target));
				foreach (var argument in call.Arguments)
					effect.UnionWith(ExpressionErrors(argument));
				return effect;
			}

			case UnaryExpressionSyntax unary:
				return ExpressionErrors(unary.Operand);

			case CastExpressionSyntax cast:
				return ExpressionErrors(cast.Expression);

			case BinaryExpressionSyntax binary:
			{
				var effect = ExpressionErrors(binary.Left);
				effect.UnionWith(ExpressionErrors(binary.Right));
				return effect;
			}

			case AssignmentExpressionSyntax assignment:
			{
				var effect = ExpressionErrors(assignment.Target);
				effect.UnionWith(ExpressionErrors(assignment.Value));
				return effect;
			}

			case ConditionalExpressionSyntax conditional:
			{
				var effect = ExpressionErrors(conditional.Condition);
				effect.UnionWith(ExpressionErrors(conditional.WhenTrue));
				effect.UnionWith(ExpressionErrors(conditional.WhenFalse));
				return effect;
			}

			case ParenthesizedExpressionSyntax parenthesized:
				return ExpressionErrors(parenthesized.Expression);

			case PassingArgumentExpressionSyntax passing:
				return ExpressionErrors(passing.Expression);

			case MemberAccessExpressionSyntax member:
				return ExpressionErrors(member.Target);

			case IndexExpressionSyntax index:
			{
				var effect = ExpressionErrors(index.Target);
				foreach (var argument in index.Arguments)
					effect.UnionWith(ExpressionErrors(argument));
				return effect;
			}

			case PostfixExpressionSyntax postfix:
				return ExpressionErrors(postfix.Operand);

			case NewExpressionSyntax @new:
			{
				var effect = new ErrorEffect();
				foreach (var argument in @new.Arguments)
					effect.UnionWith(ExpressionErrors(argument));
				foreach (var initializer in @new.Initializers)
					effect.UnionWith(ExpressionErrors(initializer.Value));
				return effect;
			}

			default:
				return ErrorEffect.None;
		}
	}

	private string? InferThrownTypeKey(FunctionSymbol function, ExpressionSyntax expression) {
		if (function.DeclaredErrorType is not null)
			return function.DeclaredErrorType.Key;

		if (expression is ParenthesizedExpressionSyntax parenthesized)
			return InferThrownTypeKey(function, parenthesized.Expression);

		if (expression is ContextualNameExpressionSyntax contextual)
			return InferUniqueNonGenericUnionKey(contextual.Name);

		if (expression is CallExpressionSyntax { Target: ContextualNameExpressionSyntax contextualCall })
			return InferUniqueNonGenericUnionKey(contextualCall.Name);

		if (expression is MemberAccessExpressionSyntax {
				NullConditional: false,
				Target: NameExpressionSyntax owner
			})
			return IsNonGenericUnion(owner.Name) ? owner.Name : null;

		if (expression is CallExpressionSyntax {
				Target: MemberAccessExpressionSyntax {
					NullConditional: false,
					Target: NameExpressionSyntax callOwner
				}
			})
			return IsNonGenericUnion(callOwner.Name) ? callOwner.Name : null;

		return null;
	}

	private string? InferUniqueNonGenericUnionKey(string variantName) {
		var candidates = _typesByName.Values
			.Where(t => t.Declaration.DeclarationKind == TypeDeclarationKind.Enum && t.Arity == 0 &&
				!IsScalarEnumTemplate(t))
			.Where(t => t.Declaration.Members.OfType<EnumVariantDeclarationSyntax>()
				.Any(v => string.Equals(v.Name, variantName, StringComparison.Ordinal)))
			.Select(t => t.Declaration.Name)
			.Distinct(StringComparer.Ordinal)
			.Take(2)
			.ToArray();

		return candidates.Length == 1 ? candidates[0] : null;
	}

	private bool IsNonGenericUnion(string typeName) =>
		_typesByName.TryGetValue(typeName, out var template)
		&& template.Declaration.DeclarationKind == TypeDeclarationKind.Enum
		&& template.Arity == 0
		&& !IsScalarEnumTemplate(template);

	private static string? GetCallableName(ExpressionSyntax target) {
		if (target is NameExpressionSyntax name) return name.Name;
		if (target is MemberAccessExpressionSyntax member && !member.NullConditional) {
			var owner = GetCallableName(member.Target);
			return owner is null ? null : $"{owner}.{member.Member}";
		}
		return null;
	}

	private void ValidateAsyncEffects() {
		foreach (var function in _functions) {
			if (!function.IsAsync || !function.MayThrow) continue;
			Add(function.FilePath, function.Declaration.Span,
				$"Async function '{function.Name}' currently cannot expose a throws/throwable effect directly. " +
				"Return Result<T,E> from the task or handle the error before the async boundary.");
		}
	}

	private int ResolveEntryPoint() {
		if (!_functionOverloadsByName.TryGetValue(_project.EntryPoint, out var overloads)) {
			Add(_project.RootSource, default,
				$"Executable project entry point '{_project.EntryPoint}' was not found in the imported source graph.");
			return CyberLowModule.NoEntryPoint;
		}
		var parameterless = overloads.Where(function => function.ParameterSemanticTypes.Length == 0).ToArray();
		if (parameterless.Length == 0) {
			Add(_project.RootSource, default,
				$"Executable entry point '{_project.EntryPoint}' has overloads, but none is parameterless.");
			return CyberLowModule.NoEntryPoint;
		}
		if (parameterless.Length > 1) {
			Add(_project.RootSource, default,
				$"Executable entry point '{_project.EntryPoint}' is ambiguous: more than one parameterless overload is available.");
			return CyberLowModule.NoEntryPoint;
		}
		var main = parameterless[0];

		if (main.ParameterTypes.Length != 0)
			Add(main.FilePath, main.Declaration.Span,
				"Executable entry point must currently have no parameters: fn main() -> i32|void.");
		if (main.BodyReturnType is not (CyberLowType.I32 or CyberLowType.Void))
			Add(main.FilePath, main.Declaration.Span,
				"Executable entry point must return i32 or void (async main is adapted through Task<T> by the runtime launcher).");
		if (main.IsAsync)
			Add(main.FilePath, main.Declaration.Span,
				"async fn main is recognized in 0.9.x, but executable entry adaptation requires the native/CLI async launcher; use a synchronous main that awaits/spawns through Task APIs for portable CYLIB output.", CyberDiagnosticSeverity.Warning);
		if (main.MayThrow)
			Add(main.FilePath, main.Declaration.Span,
				"A throwing main requires the future runtime entry adapter. Handle errors in main with try/catch for now.");
		return main.Index;
	}

	internal IReadOnlyList<FunctionSymbol> FindFunctions(string name) {
		if (_functionOverloadsByName.TryGetValue(name, out var overloads) && overloads.Count != 0)
			return overloads;

		// Function references are resolved while lowering expressions, and imported/source
		// graphs may contain symbols whose source spelling is available even if the
		// primary overload lookup key was canonicalized differently. Calls historically
		// reached those symbols through other callable-name paths, but `&function` needs
		// a direct source-name lookup as well. Keep this fallback limited to concrete
		// top-level/static functions so instance members are never captured accidentally.
		var sourceMatches = _functions
			.Where(function => function.ReceiverType is null
				&& (string.Equals(function.SourceName, name, StringComparison.Ordinal)
					|| string.Equals(function.Declaration.Name, name, StringComparison.Ordinal)))
			.ToArray();
		return sourceMatches.Length == 0 ? Array.Empty<FunctionSymbol>() : sourceMatches;
	}

	internal FunctionSymbol? FindFunction(string name) => FindFunctions(name).Count == 1 ? FindFunctions(name)[0] : null;

	internal CyberLowType? ResolveLowType(string filePath, TypeSyntax syntax, bool allowVoid) =>
		ResolveSemanticType(filePath, syntax, allowVoid)?.LowType;

	internal ResolvedType? ResolveSemanticType(
		string filePath,
		TypeSyntax syntax,
		bool allowVoid,
		IReadOnlyDictionary<string, ResolvedType>? substitutions = null) {
		switch (syntax) {
			case PointerTypeSyntax pointer:
			{
				if (!_project.Sandbox.AllowUnsafeMemory && IsUserProjectSource(filePath)) {
					Add(filePath, syntax.Span, $"Raw pointer type '{DescribeType(pointer)}' is unavailable in sandbox profile '{_project.Sandbox.Profile}'. Use managed objects, arrays, source-defined safe views, or engine handles instead.");
					return null;
				}
				// C permits void* and Vulkan uses it extensively (notably pNext and allocation callbacks).
				var element = ResolveSemanticType(filePath, pointer.ElementType, allowVoid: true, substitutions);
				return element is null ? null : new ResolvedType(CyberLowType.Ptr, $"{element.Key}*",
					ElementType: element);
			}

			case FunctionPointerTypeSyntax functionPointer:
			{
				if (!_project.Sandbox.AllowUnsafeMemory && IsUserProjectSource(filePath)) {
					Add(filePath, syntax.Span, $"Raw function pointer type '{DescribeType(functionPointer)}' is unavailable in sandbox profile '{_project.Sandbox.Profile}'. Use delegate/event APIs instead.");
					return null;
				}
				var parameters = new ResolvedType[functionPointer.Parameters.Count];
				for (var i = 0; i < parameters.Length; i++) {
					var parameter = ResolveSemanticType(filePath, functionPointer.Parameters[i], allowVoid: false,
						substitutions);
					if (parameter is null) return null;
					parameters[i] = parameter;
				}
				var result = ResolveSemanticType(filePath, functionPointer.ReturnType, allowVoid: true, substitutions);
				if (result is null) return null;
				var signature = new FunctionPointerSignature(parameters, result);
				var functionPointerKey = $"fn*({string.Join(",", parameters.Select(parameter => parameter.Key))})->{result.Key}";
				return new ResolvedType(CyberLowType.Ptr, functionPointerKey, FunctionPointer: signature);
			}

			case NamedTypeSyntax named:
			{
				if (TryResolveAliasedName(filePath, named.Name, out var scopedName, out var aliasError)) {
					if (aliasError is not null) {
						Add(filePath, syntax.Span, aliasError);
						return null;
					}
					named = named with { Name = scopedName };
				}
				if (named.TypeArguments.Count == 0 && substitutions is not null && substitutions.TryGetValue(named.Name,
					out var substitution))
					return substitution;

				if (_typeAliasesByName.TryGetValue(named.Name, out var alias)) {
					if (named.TypeArguments.Count != 0) {
						Add(filePath, syntax.Span, $"Type alias '{named.Name}' does not accept generic arguments.");
						return null;
					}
					if (!_typeAliasResolutionStack.Add(named.Name)) {
						Add(filePath, syntax.Span, $"Cyclic type alias detected while resolving '{named.Name}'.");
						return null;
					}
					try {
						// Type aliases are transparent. ABI/storage/type compatibility come
						// from the target, which is what C typedef compatibility requires.
						return ResolveSemanticType(alias.FilePath, alias.Declaration.TargetType, allowVoid,
							substitutions);
					} finally {
						_typeAliasResolutionStack.Remove(named.Name);
					}
				}

				if (named.Name == "string") {
					if (_project.Language.UsesZeroTerminatedStrings) {
						var char8 = new ResolvedType(CyberLowType.U8, "char8");
						return new ResolvedType(CyberLowType.Ptr, "string", ElementType: char8);
					}
					if (_project.Language.Strings == CyberStringSugarMode.Custom &&
						!string.IsNullOrWhiteSpace(_project.Language.StringType)) {
						var bound = ResolveSemanticType(filePath, new NamedTypeSyntax(_project.Language.StringType!, [],
							syntax.Span), allowVoid: false, substitutions);
						return bound is null ? null : bound with { Key = "string" };
					}
					if (_project.StringDefinition.TypeName is null) {
						Add(filePath, syntax.Span, "The project defines string = null, so the 'string' alias is unavailable.");
						return null;
					}
					return new ResolvedType(CyberLowType.Ptr, "string");
				}

				var resolvedPrimitiveName = named.Name;
				var userTypeShadowsSystemInteger = _typesByName.ContainsKey(named.Name)
					|| _delegatesByName.ContainsKey(named.Name)
					|| _cAbiTypesByName.ContainsKey(named.Name);
				var shortSystemIntegerVisible = CanUseSystemIntegerShortName(filePath, named.Name)
					&& !userTypeShadowsSystemInteger;
				if (CyberSystemIntegerTypes.TryResolve(
					named.Name,
					shortSystemIntegerVisible,
					out var integerPrimitive)) {
					if (named.TypeArguments.Count != 0) {
						Add(filePath, syntax.Span, $"System integer type '{named.Name}' cannot have generic arguments.");
						return null;
					}
					resolvedPrimitiveName = integerPrimitive;
				} else if (!userTypeShadowsSystemInteger && CyberSystemIntegerTypes.IsStructuralName(named.Name)) {
					Add(filePath, syntax.Span, CyberSystemIntegerTypes.MissingImportDiagnostic(named.Name));
					return null;
				}

				var primitive = resolvedPrimitiveName switch {
					"void" => CyberLowType.Void,
					"bool" => CyberLowType.Bool,
					// `char` remains a Unicode scalar value. Explicit code-unit types are
					// used for native/text ABIs so C/C++ imports never leak a parallel c_* family.
					"char" or "char32" => CyberLowType.U32,
					"char8" => CyberLowType.U8,
					"char16" => CyberLowType.U16,
					"i8" => CyberLowType.I8,
					"i16" => CyberLowType.I16,
					"i32" => CyberLowType.I32,
					"i64" => CyberLowType.I64,
					"u8" => CyberLowType.U8,
					"u16" => CyberLowType.U16,
					"u32" => CyberLowType.U32,
					"u64" => CyberLowType.U64,
					"f32" => CyberLowType.F32,
					"f64" => CyberLowType.F64,
					"isize" => CyberLowType.Isize,
					"usize" => CyberLowType.Usize,
					_ => (CyberLowType?)null
				};

				if (primitive is not null) {
					if (named.TypeArguments.Count != 0) {
						Add(filePath, syntax.Span, $"Primitive type '{named.Name}' cannot have generic arguments.");
						return null;
					}
					if (!allowVoid && primitive == CyberLowType.Void) {
						Add(filePath, syntax.Span, "void is not valid in this type position.");
						return null;
					}
					return new ResolvedType(primitive.Value, resolvedPrimitiveName);
				}

				// System-like namespace aliases are name-resolution sugar only. If a qualified
				// name maps to a real Cyber declaration loaded from std/*.cylib, continue through
				// the ordinary source-defined type path below. No System type gets a hidden
				// representation or method implementation in Cyber.Compiler.
				if (CyberSystemLibraryTypes.TryResolveQualified(named.Name, out var qualifiedSystemType)
					&& _typesByName.ContainsKey(qualifiedSystemType.Name))
				{
					named = named with { Name = qualifiedSystemType.Name };
				}

				var systemLibraryShortVisible = CanUseSystemLibraryShortName(filePath, named.Name)
					&& !_typesByName.ContainsKey(named.Name)
					&& !_typeAliasesByName.ContainsKey(named.Name)
					&& !_delegatesByName.ContainsKey(named.Name)
					&& !_cAbiTypesByName.ContainsKey(named.Name);
				var visibleSystemLibraryNames = systemLibraryShortVisible ? VisibleSystemLibraryNames(filePath) : null;
				if (!_typesByName.ContainsKey(named.Name)
					&& CyberSystemLibraryTypes.TryResolve(named.Name, visibleSystemLibraryNames, out var missingSystemType))
				{
					Add(filePath, syntax.Span,
						$"System type '{missingSystemType.QualifiedName}' is a standard-library type, but its CYLIB module is not loaded. " +
						"Import the corresponding System namespace/std module; Cyber.Compiler does not provide a hidden fallback implementation.");
					return null;
				}

				if (named.Name == "Iterator")
				{
					if (named.TypeArguments.Count != 1)
					{
						Add(filePath, syntax.Span, $"{named.Name}<T> expects exactly one type argument, got {named.TypeArguments.Count}.");
						return null;
					}
					var element = ResolveSemanticType(filePath, named.TypeArguments[0], allowVoid: false, substitutions);
					if (element is null) return null;
					return new ResolvedType(CyberLowType.Ptr, $"{named.Name}<{element.Key}>", ElementType: element);
				}

				if (named.Name == "Task")
				{
					if (named.TypeArguments.Count != 1)
					{
						Add(filePath, syntax.Span, $"Task<T> expects exactly one type argument, got {named.TypeArguments.Count}.");
						return null;
					}
					var awaited = ResolveSemanticType(filePath, named.TypeArguments[0], allowVoid: true, substitutions);
					if (awaited is null) return null;
					return new ResolvedType(CyberLowType.U64, $"Task<{awaited.Key}>", AwaitedType: awaited);
				}

				if (named.Name is "Channel" or "Actor" or "Weak" or "Managed")
				{
					if (named.TypeArguments.Count != 1)
					{
						Add(filePath, syntax.Span, $"{named.Name}<T> expects exactly one type argument, got {named.TypeArguments.Count}.");
						return null;
					}
					var element = ResolveSemanticType(filePath, named.TypeArguments[0], allowVoid: false, substitutions);
					if (element is null) return null;
					return new ResolvedType(CyberLowType.U64, $"{named.Name}<{element.Key}>", ElementType: element);
				}

				if (named.Name is "Thread" or "TypeInfo" or "MemberInfo")
				{
					if (named.TypeArguments.Count != 0)
					{
						Add(filePath, syntax.Span, $"{named.Name} does not accept type arguments.");
						return null;
					}
					return new ResolvedType(CyberLowType.U64, named.Name);
				}

				if (_cAbiTypesByName.TryGetValue(named.Name, out var cAbiType))
				{
					if (named.TypeArguments.Count != 0)
					{
						Add(filePath, syntax.Span, $"C ABI type '{named.Name}' does not accept generic arguments.");
						return null;
					}
					BuildCAbiTypeLayout(cAbiType);
					if (cAbiType.Kind == CAbiTypeKind.Enum)
					{
						var underlying = cAbiType.EnumUnderlyingType;
						return underlying is null
							? null
							: new ResolvedType(underlying.LowType, cAbiType.Key, CAbiType: cAbiType);
					}
					// C aggregate values are represented as address-backed storage in Low IR.
					// Vulkan passes these aggregates by pointer, so this preserves exact field layout
					// without forcing aggregate values into the scalar Low IR type system.
					return new ResolvedType(CyberLowType.Ptr, cAbiType.Key, CAbiType: cAbiType);
				}

				if (_typesByName.TryGetValue(named.Name, out var opaqueTemplate)
					&& opaqueTemplate.Arity == 0
					&& opaqueTemplate.Declaration.DeclarationKind == TypeDeclarationKind.Struct
					&& HasAttribute(opaqueTemplate.Declaration, "Opaque"))
				{
					return new ResolvedType(CyberLowType.Ptr, named.Name);
				}

				if (_delegatesByName.TryGetValue(named.Name, out var delegateDeclaration))
				{
					if (named.TypeArguments.Count != delegateDeclaration.TypeParameters.Count)
					{
						Add(filePath, syntax.Span, $"Delegate '{named.Name}' expects {delegateDeclaration.TypeParameters.Count} type argument(s), got {named.TypeArguments.Count}.");
						return null;
					}
					var delegateArguments = new ResolvedType[named.TypeArguments.Count];
					for (var i = 0; i < delegateArguments.Length; i++)
					{
						var argument = ResolveSemanticType(filePath, named.TypeArguments[i], allowVoid: false, substitutions);
						if (argument is null) return null;
						delegateArguments[i] = argument;
					}
					var delegateKey = delegateArguments.Length == 0
						? named.Name
						: $"{named.Name}<{string.Join(",", delegateArguments.Select(argument => argument.Key))}>";
					return new ResolvedType(CyberLowType.Ptr, delegateKey);
				}

				if (!_typesByName.TryGetValue(named.Name, out var template))
				{
					if (CyberSystemLibraryTypes.IsKnownShortName(named.Name) && !CanUseSystemLibraryShortName(filePath, named.Name))
					{
						Add(filePath, syntax.Span, CyberSystemLibraryTypes.MissingImportDiagnostic(named.Name));
						return null;
					}
					Add(filePath, syntax.Span, named.TypeArguments.Count == 0
						? $"Type '{named.Name}' is parsed but has no Low IR lowering yet."
						: $"Unknown generic type template '{named.Name}'.");
					return null;
				}

				if (named.TypeArguments.Count != template.Arity)
				{
					Add(filePath, syntax.Span,
						$"Generic type '{named.Name}' expects {template.Arity} type argument(s), got {named.TypeArguments.Count}.");
					return null;
				}

				var arguments = new ResolvedType[named.TypeArguments.Count];
				for (var i = 0; i < arguments.Length; i++)
				{
					var argument = ResolveSemanticType(filePath, named.TypeArguments[i], allowVoid: false, substitutions);
					if (argument is null) return null;
					arguments[i] = argument;
				}

				var key = arguments.Length == 0
					? named.Name
					: $"{named.Name}<{string.Join(",", arguments.Select(a => a.Key))}>";

				if (template.Declaration.DeclarationKind == TypeDeclarationKind.Enum)
				{
					// Cyber has two enum forms:
					//   enum Color : u8 { Red = 1, ... }   -> scalar/value enum
					//   enum Result<T,E> { Ok(T), Err(E) } -> tagged union
					//
					// The old lowering incorrectly represented *both* forms as heap allocated
					// tagged-union pointers. Apart from wasting allocations, that made scalar
					// equality compare pointer identity: State.Running != State.Running.
					if (IsScalarEnumTemplate(template))
						return ResolveScalarEnumType(filePath, template, syntax.Span);

					var union = GetOrCreateUnionSpecialization(filePath, template, arguments, key, syntax.Span);
					return union is null ? null : new ResolvedType(CyberLowType.Ptr, key, union);
				}

				if (template.Declaration.DeclarationKind is TypeDeclarationKind.Class or TypeDeclarationKind.RefClass or TypeDeclarationKind.Struct or TypeDeclarationKind.RefStruct or TypeDeclarationKind.Interface)
				{
					ObjectTypeSymbol? objectType;
					if (template.Arity == 0)
						_objectTypesByName.TryGetValue(named.Name, out objectType);
					else
						objectType = GetOrCreateObjectTypeSpecialization(filePath, template, arguments, key, syntax.Span);
					return objectType is null ? null : new ResolvedType(CyberLowType.Ptr, key, ObjectType: objectType);
				}

				Add(filePath, syntax.Span, $"Type template '{key}' has no runtime layout lowering.");
				return null;
			}

			case NullableTypeSyntax nullable:
			{
				var element = ResolveSemanticType(filePath, nullable.ElementType, allowVoid: false, substitutions);
				if (element is null) return null;
				if (element.LowType != CyberLowType.Ptr)
				{
					Add(filePath, syntax.Span, $"Nullable value type '{DescribeType(nullable)}' requires Optional<T> lowering; only pointer/reference-like nullable values are available in Cyber 1.");
					return null;
				}

				// Nullable is a semantic wrapper over the same pointer representation.
				// Preserve every interop/object/function-pointer facet of the underlying
				// type instead of rebuilding a partial ResolvedType. Reconstructing the
				// record here used to drop metadata and later produced contradictory
				// types such as Key="void*?" with IsNullable=false.
				return element with { Key = element.Key + "?", IsNullable = true };
			}

			case ReferenceTypeSyntax reference:
			{
				var element = ResolveSemanticType(filePath, reference.ElementType, allowVoid: false, substitutions);
				if (element is null) return null;
				if (element.LowType == CyberLowType.Void)
				{
					Add(filePath, syntax.Span, "A checked reference cannot target void.");
					return null;
				}
				return new ResolvedType(CyberLowType.Ptr, element.Key + "&", ElementType: element, IsReference: true, IsReadonlyReference: reference.Readonly);
			}

			case ArrayTypeSyntax array:
			{
				var element = ResolveSemanticType(filePath, array.ElementType, allowVoid: false, substitutions);
				if (element is null) return null;
				if (_project.Language.Arrays == CyberArraySugarMode.Custom)
				{
					var typeName = _project.Language.ArrayType;
					if (string.IsNullOrWhiteSpace(typeName))
					{
						Add(filePath, syntax.Span, "Custom T[] sugar requires language.arrays.type naming a generic source type.");
						return null;
					}
					var boundSyntax = new NamedTypeSyntax(typeName!, [array.ElementType], array.Span);
					var bound = ResolveSemanticType(filePath, boundSyntax, allowVoid: false, substitutions);
					return bound is null ? null : bound with { Key = $"{element.Key}[]", ElementType = element };
				}
				// T[] is syntax, not an ABI promise. Non-library mode is exactly T* with no hidden length descriptor.
				return new ResolvedType(CyberLowType.Ptr, $"{element.Key}[]", ElementType: element);
			}

			case FunctionTypeSyntax:
				Add(filePath, syntax.Span, "First-class function values are parsed but not lowered yet; use fn*(...) -> T for raw function-pointer types.");
				return null;

			default:
				Add(filePath, syntax.Span, $"Unsupported type syntax {syntax.GetType().Name}.");
				return null;
		}
	}

	private static bool IsScalarEnumTemplate(TypeTemplateSymbol template) =>
		template.Declaration.DeclarationKind == TypeDeclarationKind.Enum
		&& template.Declaration.BaseTypes.Count != 0;

	private ResolvedType? ResolveScalarEnumType(string filePath, TypeTemplateSymbol template, TextSpan span)
	{
		var declaration = template.Declaration;
		if (declaration.DeclarationKind != TypeDeclarationKind.Enum || declaration.BaseTypes.Count == 0)
			return null;

		if (template.Arity != 0)
		{
			Add(filePath, span, $"Scalar enum '{declaration.Name}' cannot be generic. Remove the underlying integer type or the generic parameters.");
			return null;
		}

		if (declaration.BaseTypes.Count != 1)
		{
			Add(filePath, span, $"Scalar enum '{declaration.Name}' requires exactly one integer underlying type.");
			return null;
		}

		var underlying = ResolveSemanticType(filePath, declaration.BaseTypes[0], allowVoid: false);
		if (underlying is null) return null;
		if (!IsCAbiIntegerType(underlying.LowType))
		{
			Add(filePath, declaration.BaseTypes[0].Span,
				$"Scalar enum '{declaration.Name}' requires an integer underlying type such as i32, u8, or u32; got '{underlying.Key}'.");
			return null;
		}

		foreach (var variant in declaration.Members.OfType<EnumVariantDeclarationSyntax>())
		{
			if (variant.Fields.Count == 0) continue;
			Add(filePath, variant.Span,
				$"Scalar enum '{declaration.Name}' variant '{variant.Name}' cannot contain payload fields. Remove the underlying type to declare a tagged union.");
			return null;
		}

		return new ResolvedType(underlying.LowType, declaration.Name);
	}

	private bool TryGetScalarEnumConstant(
		TypeTemplateSymbol template,
		string variantName,
		TextSpan span,
		out ResolvedType enumType,
		out CyberLowValue value)
	{
		value = default;
		var resolvedEnumType = ResolveScalarEnumType(template.FilePath, template, span);
		if (resolvedEnumType is null)
		{
			enumType = new ResolvedType(CyberLowType.I32, template.Declaration.Name);
			return false;
		}
		enumType = resolvedEnumType;

		var underlying = enumType.LowType;
		var signed = underlying is CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;
		long nextSigned = 0;
		ulong nextUnsigned = 0;

		foreach (var variant in template.Declaration.Members.OfType<EnumVariantDeclarationSyntax>())
		{
			if (variant.Fields.Count != 0)
				return false;

			bool negative;
			ulong magnitude;
			if (variant.ExplicitValue is null)
			{
				negative = signed && nextSigned < 0;
				magnitude = signed
					? (negative ? unchecked((ulong)(-nextSigned)) : (ulong)nextSigned)
					: nextUnsigned;
			}
			else if (!TryEvaluateEnumInteger(variant.ExplicitValue, out negative, out magnitude))
			{
				Add(template.FilePath, variant.Span,
					$"Scalar enum value '{template.Declaration.Name}.{variant.Name}' must be an integer compile-time literal.");
				return false;
			}

			if (!TryCreateCIntegerConstant(underlying, negative, magnitude, out var constant))
			{
				Add(template.FilePath, variant.Span,
					$"Scalar enum value '{template.Declaration.Name}.{variant.Name}' does not fit underlying type '{LowTypeKeyForDiagnostic(underlying)}'.");
				return false;
			}

			if (string.Equals(variant.Name, variantName, StringComparison.Ordinal))
			{
				value = constant;
				return true;
			}

			try
			{
				if (signed)
				{
					var current = negative ? -checked((long)magnitude) : checked((long)magnitude);
					nextSigned = checked(current + 1);
				}
				else
				{
					if (negative) return false;
					nextUnsigned = checked(magnitude + 1UL);
				}
			}
			catch (OverflowException)
			{
				Add(template.FilePath, variant.Span,
					$"Scalar enum '{template.Declaration.Name}' value sequence overflows its underlying type.");
				return false;
			}
		}

		return false;
	}

	private static string LowTypeKeyForDiagnostic(CyberLowType type) => type switch
	{
		CyberLowType.I8 => "i8",
		CyberLowType.I16 => "i16",
		CyberLowType.I32 => "i32",
		CyberLowType.I64 => "i64",
		CyberLowType.U8 => "u8",
		CyberLowType.U16 => "u16",
		CyberLowType.U32 => "u32",
		CyberLowType.U64 => "u64",
		CyberLowType.Isize => "isize",
		CyberLowType.Usize => "usize",
		_ => type.ToString()
	};

	private UnionSpecialization? GetOrCreateUnionSpecialization(
		string filePath,
		TypeTemplateSymbol template,
		ResolvedType[] arguments,
		string key,
		TextSpan span)
	{
		if (_unionSpecializations.TryGetValue(key, out var cached))
			return cached;

		var substitutions = new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
		for (var i = 0; i < template.Declaration.TypeParameters.Count; i++)
			substitutions[template.Declaration.TypeParameters[i]] = arguments[i];

		var variants = new List<UnionVariant>();
		var usedTags = new HashSet<uint>();
		var usedNames = new HashSet<string>(StringComparer.Ordinal);
		ulong nextTag = 0;
		foreach (var declaration in template.Declaration.Members.OfType<EnumVariantDeclarationSyntax>())
		{
			if (!usedNames.Add(declaration.Name))
			{
				Add(filePath, declaration.Span, $"Duplicate enum variant '{declaration.Name}' in '{template.Declaration.Name}'.");
				return null;
			}

			uint tag;
			if (declaration.ExplicitValue is LiteralExpressionSyntax { Value: ulong explicitInteger })
			{
				if (explicitInteger > uint.MaxValue)
				{
					Add(filePath, declaration.Span, $"Enum tag for '{declaration.Name}' does not fit u32.");
					return null;
				}
				tag = (uint)explicitInteger;
			}
			else if (declaration.ExplicitValue is not null)
			{
				Add(filePath, declaration.Span, "Enum explicit tag values must currently be integer compile-time literals.");
				return null;
			}
			else
			{
				if (nextTag > uint.MaxValue)
				{
					Add(filePath, declaration.Span,
						$"Enum '{template.Declaration.Name}' exhausted the u32 discriminant range; give this variant an explicit unused tag.");
					return null;
				}
				tag = (uint)nextTag;
			}

			if (!usedTags.Add(tag))
			{
				Add(filePath, declaration.Span, $"Duplicate enum tag value {tag} in '{template.Declaration.Name}'.");
				return null;
			}
			nextTag = (ulong)tag + 1UL;

			var fields = new List<UnionVariantField>();
			var fieldNames = new HashSet<string>(StringComparer.Ordinal);
			foreach (var field in declaration.Fields)
			{
				if (!fieldNames.Add(field.Name))
				{
					Add(filePath, field.Span, $"Duplicate payload field '{field.Name}' in variant '{declaration.Name}'.");
					return null;
				}

				var resolved = ResolveSemanticType(filePath, field.Type, allowVoid: false, substitutions);
				if (resolved is null) return null;
				if (resolved.LowType == CyberLowType.Void)
				{
					Add(filePath, field.Span, $"Union payload field '{field.Name}' cannot have type void.");
					return null;
				}
				fields.Add(new UnionVariantField(field.Name, resolved));
			}
			variants.Add(new UnionVariant(declaration.Name, tag, fields.ToArray()));
		}

		if (variants.Count == 0)
		{
			Add(filePath, span, $"enum '{template.Declaration.Name}' must declare at least one variant.");
			return null;
		}

		var specialization = new UnionSpecialization(key, template, variants.ToArray());
		_unionSpecializations.Add(key, specialization);
		return specialization;
	}

	internal UnionSpecialization? TryResolveNonGenericUnion(string filePath, string typeName, TextSpan span)
	{
		if (!_typesByName.TryGetValue(typeName, out var template)
			|| template.Declaration.DeclarationKind != TypeDeclarationKind.Enum
			|| template.Arity != 0
			|| IsScalarEnumTemplate(template))
			return null;
		return GetOrCreateUnionSpecialization(filePath, template, Array.Empty<ResolvedType>(), typeName, span);
	}

	internal UnionSpecialization? InferUnionByVariant(string filePath, string variantName, TextSpan span)
	{
		var candidates = _typesByName.Values
			.Where(t => t.Declaration.DeclarationKind == TypeDeclarationKind.Enum && t.Arity == 0 && !IsScalarEnumTemplate(t))
			.Where(t => t.Declaration.Members.OfType<EnumVariantDeclarationSyntax>()
				.Any(v => string.Equals(v.Name, variantName, StringComparison.Ordinal)))
			.ToArray();

		if (candidates.Length == 0) return null;
		if (candidates.Length > 1)
		{
			Add(filePath, span,
				$"Contextual variant '.{variantName}' is ambiguous between: {string.Join(", ", candidates.Select(c => c.Declaration.Name))}. Add an explicit target type.");
			return null;
		}

		var template = candidates[0];
		return GetOrCreateUnionSpecialization(filePath, template, Array.Empty<ResolvedType>(), template.Declaration.Name, span);
	}

	internal ulong GetErrorTypeId(ResolvedType type)
	{
		if (_errorTypeIds.TryGetValue(type.Key, out var existing)) return existing;

		// Stable across independently compiled modules: FNV-1a over the canonical semantic type key.
		// 0 is reserved for "no error type".
		const ulong offset = 14695981039346656037UL;
		const ulong prime = 1099511628211UL;
		var hash = offset;
		foreach (var ch in System.Text.Encoding.UTF8.GetBytes(type.Key))
		{
			hash ^= ch;
			hash = unchecked(hash * prime);
		}
		if (hash == 0) hash = 1;

		if (_errorTypeNamesById.TryGetValue(hash, out var other)
			&& !string.Equals(other, type.Key, StringComparison.Ordinal))
		{
			Add(_project.RootSource, default,
				$"Stable Cyber error type-id collision between '{other}' and '{type.Key}' (0x{hash:x16}). Rename one of the types before linking modules.");
		}

		_errorTypeIds[type.Key] = hash;
		_errorTypeNamesById[hash] = type.Key;
		return hash;
	}

	private bool ValidateTemplateTypeArgument(string filePath, TypeSyntax syntax)
	{
		switch (syntax)
		{
			case NamedTypeSyntax named:
			{
				if (named.Name == "string")
				{
					if (_project.StringDefinition.TypeName is not null)
						return true;
					Add(filePath, syntax.Span, "The project defines string = null, so it cannot be used as a template argument.");
					return false;
				}

				var userTypeShadowsSystemInteger = _typesByName.ContainsKey(named.Name)
					|| _typeAliasesByName.ContainsKey(named.Name)
					|| _delegatesByName.ContainsKey(named.Name)
					|| _cAbiTypesByName.ContainsKey(named.Name);
				var shortSystemIntegerVisible = CanUseSystemIntegerShortName(filePath, named.Name)
					&& !userTypeShadowsSystemInteger;
				if (CyberSystemIntegerTypes.TryResolve(named.Name, shortSystemIntegerVisible, out _))
				{
					if (named.TypeArguments.Count == 0)
						return true;
					Add(filePath, syntax.Span, $"System integer type '{named.Name}' cannot have generic arguments.");
					return false;
				}
				if (!userTypeShadowsSystemInteger && CyberSystemIntegerTypes.IsStructuralName(named.Name))
				{
					Add(filePath, syntax.Span, CyberSystemIntegerTypes.MissingImportDiagnostic(named.Name));
					return false;
				}

				if (IsPrimitiveTypeName(named.Name))
				{
					if (named.TypeArguments.Count == 0)
						return true;
					Add(filePath, syntax.Span, $"Primitive type '{named.Name}' cannot have generic arguments.");
					return false;
				}

				if (!_typesByName.TryGetValue(named.Name, out var template))
				{
					Add(filePath, syntax.Span, $"Unknown template type argument '{DescribeType(named)}'.");
					return false;
				}

				if (named.TypeArguments.Count != template.Arity)
				{
					Add(filePath, syntax.Span,
						$"Generic type '{named.Name}' expects {template.Arity} type argument(s), got {named.TypeArguments.Count}.");
					return false;
				}

				var valid = true;
				foreach (var argument in named.TypeArguments)
					valid &= ValidateTemplateTypeArgument(filePath, argument);
				return valid;
			}

			case PointerTypeSyntax pointer:
				return ValidateTemplateTypeArgument(filePath, pointer.ElementType);
			case ReferenceTypeSyntax reference:
				return ValidateTemplateTypeArgument(filePath, reference.ElementType);
			case NullableTypeSyntax nullable:
				return ValidateTemplateTypeArgument(filePath, nullable.ElementType);
			case ArrayTypeSyntax array:
				return ValidateTemplateTypeArgument(filePath, array.ElementType);
			case FunctionTypeSyntax function:
				return function.Parameters.All(p => ValidateTemplateTypeArgument(filePath, p))
					& ValidateTemplateTypeArgument(filePath, function.ReturnType);
			case FunctionPointerTypeSyntax functionPointer:
				return functionPointer.Parameters.All(p => ValidateTemplateTypeArgument(filePath, p))
					& ValidateTemplateTypeArgument(filePath, functionPointer.ReturnType);
			default:
				Add(filePath, syntax.Span, $"Unsupported template type argument syntax {syntax.GetType().Name}.");
				return false;
		}
	}

	private static bool IsPrimitiveTypeName(string name) => name is
		"void" or "bool" or "char" or "char8" or "char16" or "char32" or
		"i8" or "i16" or "i32" or "i64" or "u8" or "u16" or "u32" or "u64" or
		"f32" or "f64" or "isize" or "usize";


	private CyberLowTypeMetadata[] BuildReflectionMetadata()
	{
		var result = new List<CyberLowTypeMetadata>(_objectTypesByName.Count);
		foreach (var objectType in _objectTypesByName.Values.OrderBy(type => type.Key, StringComparer.Ordinal))
		{
			if (!objectType.LayoutBuilt) continue;
			var declaration = objectType.Template.Declaration;
			var members = new List<CyberLowMemberMetadata>();

			foreach (var field in objectType.Fields.Where(field => string.Equals(field.DeclaringType, objectType.Key, StringComparison.Ordinal)))
			{
				MemberSyntax? syntax = declaration.Members
					.FirstOrDefault(member => member switch
					{
						FieldDeclarationSyntax candidate => string.Equals(candidate.Name, field.Name, StringComparison.Ordinal),
						PropertyDeclarationSyntax candidate => string.Equals(candidate.Name, field.Name, StringComparison.Ordinal),
						_ => false
					});
				var attributes = syntax switch
				{
					FieldDeclarationSyntax candidate => FormatAttributes(candidate.Attributes),
					PropertyDeclarationSyntax candidate => FormatAttributes(candidate.Attributes),
					_ => []
				};
				var modifiers = syntax switch
				{
					FieldDeclarationSyntax candidate => candidate.Modifiers,
					PropertyDeclarationSyntax candidate => candidate.Modifiers,
					_ => Array.Empty<ModifierSyntax>()
				};
				members.Add(new CyberLowMemberMetadata(
					StableTypeId($"{objectType.Key}::{(field.IsProperty ? "property" : "field")}:{field.Name}"),
					field.Name,
					field.IsProperty ? "property" : "field",
					field.Type.Key,
					field.Offset,
					IsPublicReflectionMember(modifiers),
					attributes));
			}


			foreach (var constantField in declaration.Members.OfType<FieldDeclarationSyntax>()
				.Where(field => field.BindingKind == SyntaxKind.ConstKeyword && HasModifier(field.Modifiers, SyntaxKind.StaticKeyword)))
			{
				if (!TryGetStaticConstant(objectType.Key, constantField.Name, out var constantSymbol)) continue;
				var constantValue = EvaluateCompileTimeConstant(constantSymbol);
				if (constantValue is null) continue;
				members.Add(new CyberLowMemberMetadata(
					StableTypeId($"{objectType.Key}::const:{constantField.Name}"),
					constantField.Name,
					"const",
					constantValue.Value.Type.Key,
					-1,
					IsPublicReflectionMember(constantField.Modifiers),
					FormatAttributes(constantField.Attributes)));
			}

			foreach (var function in _functions.Where(function => ReferenceEquals(function.ReceiverType, objectType) && !function.IsConstructor && !function.IsFinalizer))
			{
				var parameters = string.Join(",", function.ParameterSemanticTypes.Select(type => type.Key));
				var signature = $"({parameters})->{function.LogicalReturnType.Key}";
				members.Add(new CyberLowMemberMetadata(
					StableTypeId($"{objectType.Key}::method:{function.SourceName}:{signature}"),
					function.SourceName,
					"method",
					signature,
					-1,
					IsPublicReflectionMember(function.Declaration.Modifiers),
					FormatAttributes(function.Declaration.Attributes)));
			}

			result.Add(new CyberLowTypeMetadata(
				objectType.TypeId,
				objectType.Key,
				objectType.Kind switch
				{
					TypeDeclarationKind.RefClass => "ref class",
					TypeDeclarationKind.RefStruct => "ref struct",
					TypeDeclarationKind.Interface => "interface",
					_ => "class"
				},
				objectType.Size,
				objectType.BaseType?.TypeId ?? 0,
				objectType.IsManaged,
				FormatAttributes(declaration.Attributes),
				members.OrderBy(member => member.Offset < 0 ? int.MaxValue : member.Offset).ThenBy(member => member.Name, StringComparer.Ordinal).ToArray()));
		}
		return result.ToArray();
	}

	private static bool IsPublicReflectionMember(IReadOnlyList<ModifierSyntax> modifiers) =>
		HasModifier(modifiers, SyntaxKind.PubKeyword)
		|| !modifiers.Any(modifier => modifier.Kind is SyntaxKind.PrivKeyword or SyntaxKind.ProtKeyword or SyntaxKind.InternKeyword);

	private static string[] FormatAttributes(IReadOnlyList<AttributeSyntax> attributes) =>
		attributes.Select(FormatAttribute).ToArray();

	private static string FormatAttribute(AttributeSyntax attribute)
	{
		if (attribute.Arguments.Count == 0) return attribute.Name;
		return $"{attribute.Name}({string.Join(",", attribute.Arguments.Select(FormatAttributeArgument))})";
	}

	private static string FormatAttributeArgument(ExpressionSyntax expression) => expression switch
	{
		LiteralExpressionSyntax { Value: string value } => QuoteReflectionString(value),
		LiteralExpressionSyntax { Value: bool value } => value ? "true" : "false",
		LiteralExpressionSyntax { Value: null } => "null",
		LiteralExpressionSyntax literal => Convert.ToString(literal.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
		NameExpressionSyntax name => name.Name,
		ContextualNameExpressionSyntax name => "." + name.Name,
		_ => expression.GetType().Name
	};

	private static string QuoteReflectionString(string value)
	{
		var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal)
			.Replace("\"", "\\\"", StringComparison.Ordinal);
		return "\"" + escaped + "\"";
	}

	private static ulong StableTypeId(string key)
	{
		const ulong offset = 14695981039346656037UL;
		const ulong prime = 1099511628211UL;
		var hash = offset;
		foreach (var value in Encoding.UTF8.GetBytes(key))
		{
			hash ^= value;
			hash = unchecked(hash * prime);
		}
		return hash == 0 ? 1UL : hash;
	}

	private static int AlignUp(int value, int alignment) =>
		checked((value + alignment - 1) & ~(alignment - 1));

	private int SemanticStorageSize(ResolvedType type)
	{
		if (type.CAbiType is { } aggregate)
		{
			BuildCAbiTypeLayout(aggregate);
			return Math.Max(1, aggregate.Size);
		}
		return LowTypeStorageSize(type.LowType);
	}

	private int SemanticStorageAlignment(ResolvedType type)
	{
		if (type.CAbiType is { } aggregate)
		{
			BuildCAbiTypeLayout(aggregate);
			return Math.Max(1, aggregate.Alignment);
		}
		return Math.Max(1, LowTypeStorageSize(type.LowType));
	}

	internal int LowTypeStorageSize(CyberLowType type) => type switch
	{
		CyberLowType.Bool or CyberLowType.I8 or CyberLowType.U8 => 1,
		CyberLowType.I16 or CyberLowType.U16 => 2,
		CyberLowType.I32 or CyberLowType.U32 or CyberLowType.F32 => 4,
		CyberLowType.I64 or CyberLowType.U64 or CyberLowType.F64 => 8,
		CyberLowType.Isize or CyberLowType.Usize or CyberLowType.Ptr => TargetPointerSizeBytes(),
		_ => TargetPointerSizeBytes()
	};

	internal int ProjectStringLengthOffset => TargetPointerSizeBytes();
	internal int ProjectStringCapacityOffset => checked(TargetPointerSizeBytes() * 2);
	internal int ProjectStringDescriptorSize => checked(TargetPointerSizeBytes() * 3);
	internal ulong MaximumUsizeValue => TargetPointerSizeBytes() == 4 ? uint.MaxValue : ulong.MaxValue;
	internal bool CanHoldPointerUnsignedInteger(CyberLowType type) => type switch
	{
		CyberLowType.Usize => true,
		CyberLowType.U32 => TargetPointerSizeBytes() <= 4,
		CyberLowType.U64 => true,
		_ => false
	};

	internal bool TryGetCAbiEnumConstant(CAbiTypeSymbol enumType, string variantName, out CyberLowValue value)
	{
		value = default;
		if (enumType.Kind != CAbiTypeKind.Enum || enumType.EnumUnderlyingType is null)
			return false;

		var underlying = enumType.EnumUnderlyingType.LowType;
		var signed = underlying is CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;
		long nextSigned = 0;
		ulong nextUnsigned = 0;

		foreach (var variant in enumType.Declaration.Members.OfType<EnumVariantDeclarationSyntax>())
		{
			bool negative;
			ulong magnitude;
			if (variant.ExplicitValue is null)
			{
				negative = signed && nextSigned < 0;
				magnitude = signed
					? (negative ? unchecked((ulong)(-nextSigned)) : (ulong)nextSigned)
					: nextUnsigned;
			}
			else if (!TryEvaluateEnumInteger(variant.ExplicitValue, out negative, out magnitude))
			{
				Add(enumType.FilePath, variant.Span,
					$"C ABI enum value '{enumType.Key}.{variant.Name}' must be an integer compile-time literal.");
				return false;
			}

			if (!TryCreateCIntegerConstant(underlying, negative, magnitude, out var constant))
			{
				Add(enumType.FilePath, variant.Span,
					$"C ABI enum value '{enumType.Key}.{variant.Name}' does not fit underlying type '{enumType.EnumUnderlyingType.Key}'.");
				return false;
			}

			if (string.Equals(variant.Name, variantName, StringComparison.Ordinal))
			{
				value = constant;
				return true;
			}

			if (signed)
			{
				var current = negative ? -checked((long)magnitude) : checked((long)magnitude);
				nextSigned = checked(current + 1);
			}
			else
			{
				if (negative) return false;
				nextUnsigned = checked(magnitude + 1UL);
			}
		}
		return false;
	}

	private static bool TryEvaluateEnumInteger(ExpressionSyntax expression, out bool negative, out ulong magnitude)
	{
		if (expression is LiteralExpressionSyntax { Value: ulong raw })
		{
			negative = false;
			magnitude = raw;
			return true;
		}
		if (expression is UnaryExpressionSyntax { OperatorKind: SyntaxKind.MinusToken, Operand: LiteralExpressionSyntax { Value: ulong rawNegative } })
		{
			negative = true;
			magnitude = rawNegative;
			return true;
		}
		negative = false;
		magnitude = 0;
		return false;
	}

	private static bool TryCreateCIntegerConstant(CyberLowType type, bool negative, ulong magnitude, out CyberLowValue value)
	{
		value = default;
		try
		{
			switch (type)
			{
				case CyberLowType.I8:
					if (negative && magnitude > 128 || !negative && magnitude > 127) return false;
					value = CyberLowValue.I8(checked((sbyte)(negative ? -(long)magnitude : (long)magnitude))); return true;
				case CyberLowType.I16:
					if (negative && magnitude > 32768 || !negative && magnitude > 32767) return false;
					value = CyberLowValue.I16(checked((short)(negative ? -(long)magnitude : (long)magnitude))); return true;
				case CyberLowType.I32:
					if (negative && magnitude > 2147483648UL || !negative && magnitude > int.MaxValue) return false;
					value = CyberLowValue.I32(checked((int)(negative ? -(long)magnitude : (long)magnitude))); return true;
				case CyberLowType.I64:
				case CyberLowType.Isize:
					if (negative)
					{
						if (magnitude > 0x8000000000000000UL) return false;
						var signedValue = magnitude == 0x8000000000000000UL ? long.MinValue : -checked((long)magnitude);
						value = type == CyberLowType.I64 ? CyberLowValue.I64(signedValue) : CyberLowValue.Isize(signedValue);
					}
					else
					{
						if (magnitude > long.MaxValue) return false;
						value = type == CyberLowType.I64 ? CyberLowValue.I64((long)magnitude) : CyberLowValue.Isize((long)magnitude);
					}
					return true;
				case CyberLowType.U8:
					if (negative || magnitude > byte.MaxValue) return false;
					value = CyberLowValue.U8((byte)magnitude); return true;
				case CyberLowType.U16:
					if (negative || magnitude > ushort.MaxValue) return false;
					value = CyberLowValue.U16((ushort)magnitude); return true;
				case CyberLowType.U32:
					if (negative || magnitude > uint.MaxValue) return false;
					value = CyberLowValue.U32((uint)magnitude); return true;
				case CyberLowType.U64:
					if (negative) return false;
					value = CyberLowValue.U64(magnitude); return true;
				case CyberLowType.Usize:
					if (negative) return false;
					value = CyberLowValue.Usize(magnitude); return true;
				default:
					return false;
			}
		}
		catch (OverflowException)
		{
			return false;
		}
	}

	internal int AddConstant(CyberLowValue value)
	{
		if (_constantIndexes.TryGetValue(value, out var index)) return index;
		index = _constants.Count;
		_constants.Add(value);
		_constantIndexes.Add(value, index);
		return index;
	}

	internal int AddTrapString(string value)
	{
		if (_stringIndexes.TryGetValue(value, out var index)) return index;
		index = _strings.Count;
		_strings.Add(value);
		_stringIndexes.Add(value, index);
		return index;
	}

	internal void Add(
		string filePath,
		TextSpan span,
		string message,
		CyberDiagnosticSeverity severity = CyberDiagnosticSeverity.Error,
		string? code = null) =>
		_diagnostics.Add(new CyberCompilationDiagnostic(filePath, span, message, severity, code));

	private bool HasErrors() => _diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error);
	private CyberLowBuildResult Result(CyberLowModule? module) => new(_project, _graph, module, _diagnostics.ToArray());

	private List<CyberTypeLayout> CreateTypeLayouts()
	{
		var layouts = new List<CyberTypeLayout>();

		foreach (var type in _objectTypesByName.Values.OrderBy(type => type.Key, StringComparer.Ordinal))
		{
			if (!type.LayoutBuilt) continue;
			var alignment = type.IsInterface ? 1 : Math.Max(1, type.Alignment);
			var headerSize = type.HasObjectHeader ? 8 : 0;
			var fields = type.Fields.Select(field =>
			{
				var size = SemanticStorageSize(field.Type);
				return new CyberFieldLayout(
					field.Name,
					field.Type.Key,
					field.Offset,
					size,
					SemanticStorageAlignment(field.Type),
					field.DeclaringType,
					!string.Equals(field.DeclaringType, type.Key, StringComparison.Ordinal),
					field.Mutable);
			}).ToArray();
			layouts.Add(new CyberTypeLayout(
				type.Key,
				type.Kind switch
				{
					TypeDeclarationKind.RefClass => CyberTypeLayoutKind.RefClass,
					TypeDeclarationKind.Struct => CyberTypeLayoutKind.Struct,
					TypeDeclarationKind.RefStruct => CyberTypeLayoutKind.RefStruct,
					TypeDeclarationKind.Interface => CyberTypeLayoutKind.Interface,
					_ => CyberTypeLayoutKind.Class
				},
				type.Size,
				alignment,
				headerSize,
				type.BaseType?.Key,
				type.IsInterface ? null : type.TypeId,
				null,
				type.FilePath,
				fields,
				CalculatePadding(type.Size, headerSize, fields)));
		}

		foreach (var type in _cAbiTypesByName.Values.OrderBy(type => type.Key, StringComparer.Ordinal))
		{
			if (!type.LayoutBuilt) continue;
			var fields = type.Fields.Select(field => new CyberFieldLayout(
				field.Name,
				field.Type.Key,
				field.Offset,
				field.Size,
				field.Alignment,
				type.Key,
				false,
				true,
				field.InlineArrayLength)).ToArray();
			var kind = type.Kind switch
			{
				CAbiTypeKind.Struct => CyberTypeLayoutKind.CStruct,
				CAbiTypeKind.Union => CyberTypeLayoutKind.CUnion,
				_ => CyberTypeLayoutKind.CEnum
			};
			var padding = type.Kind switch
			{
				CAbiTypeKind.Union => CalculateUnionTailPadding(type.Size, fields),
				CAbiTypeKind.Enum => [],
				_ => CalculatePadding(type.Size, 0, fields)
			};
			layouts.Add(new CyberTypeLayout(
				type.Key,
				kind,
				type.Size,
				type.Alignment,
				0,
				null,
				null,
				type.EnumUnderlyingType?.Key,
				type.FilePath,
				fields,
				padding));
		}

		return layouts;
	}

	private static List<CyberPaddingLayout> CalculatePadding(
		int totalSize,
		int headerSize,
		CyberFieldLayout[] fields)
	{
		var padding = new List<CyberPaddingLayout>();
		var cursor = Math.Min(headerSize, totalSize);
		foreach (var field in fields.OrderBy(field => field.Offset).ThenBy(field => field.Name, StringComparer.Ordinal))
		{
			if (field.Offset > cursor) padding.Add(new CyberPaddingLayout(cursor, field.Offset - cursor));
			cursor = Math.Max(cursor, checked(field.Offset + field.Size));
		}
		if (totalSize > cursor) padding.Add(new CyberPaddingLayout(cursor, totalSize - cursor));
		return padding;
	}

	private static IReadOnlyList<CyberPaddingLayout> CalculateUnionTailPadding(
		int totalSize,
		CyberFieldLayout[] fields)
	{
		var payloadSize = fields.Length == 0 ? 0 : fields.Max(field => field.Size);
		return totalSize > payloadSize
			? [new CyberPaddingLayout(payloadSize, totalSize - payloadSize)]
			: [];
	}

	private static string DescribeType(TypeSyntax type) => type switch
	{
		NamedTypeSyntax n => n.TypeArguments.Count == 0
			? n.Name
			: $"{n.Name}<{string.Join(", ", n.TypeArguments.Select(DescribeType))}>",
		PointerTypeSyntax p => $"{DescribeType(p.ElementType)}*",
		ReferenceTypeSyntax r => $"{DescribeType(r.ElementType)}&",
		NullableTypeSyntax n => $"{DescribeType(n.ElementType)}?",
		ArrayTypeSyntax a => $"{DescribeType(a.ElementType)}[]",
		FunctionTypeSyntax => "fn(...) -> ...",
		FunctionPointerTypeSyntax => "fn*(...) -> ...",
		_ => type.GetType().Name
	};

	internal sealed record TypeAliasSymbol(string FilePath, TypeAliasDeclarationSyntax Declaration);

	internal readonly record struct CompileTimeConstantValue(
		ResolvedType Type,
		CyberLowValue? Scalar,
		string? StringValue);

	internal sealed class CompileTimeConstantSymbol
	{
		public CompileTimeConstantSymbol(string filePath, string? ownerType, FieldDeclarationSyntax declaration)
		{
			FilePath = filePath;
			OwnerType = ownerType;
			Declaration = declaration;
		}

		public string FilePath { get; }
		public string? OwnerType { get; }
		public FieldDeclarationSyntax Declaration { get; }
		public string QualifiedName => OwnerType is null ? Declaration.Name : OwnerType + "." + Declaration.Name;
		public bool Evaluating { get; set; }
		public bool Evaluated { get; set; }
		public CompileTimeConstantValue? Value { get; set; }
	}

	internal sealed record ResolvedType(
		CyberLowType LowType,
		string Key,
		UnionSpecialization? Union = null,
		ResolvedType? AwaitedType = null,
		ResolvedType? ElementType = null,
		IReadOnlyList<ResolvedType>? TupleElements = null,
		bool IsReference = false,
		bool IsReadonlyReference = false,
		bool IsNullable = false,
		ObjectTypeSymbol? ObjectType = null,
		CAbiTypeSymbol? CAbiType = null,
		FunctionPointerSignature? FunctionPointer = null);

	internal sealed record FunctionPointerSignature(
		IReadOnlyList<ResolvedType> Parameters,
		ResolvedType ReturnType,
		string CallingConvention = "C");

	internal enum CAbiTypeKind : byte { Struct, Union, Enum }

	internal sealed record CAbiFieldSymbol(
		string Name,
		ResolvedType Type,
		int Offset,
		int Size,
		int Alignment,
		int InlineArrayLength = 0);

	internal sealed class CAbiTypeSymbol
	{
		public CAbiTypeSymbol(string filePath, TypeTemplateSymbol template, CAbiTypeKind kind)
		{
			FilePath = filePath;
			Template = template;
			Kind = kind;
		}

		public string FilePath { get; }
		public TypeTemplateSymbol Template { get; }
		public TypeDeclarationSyntax Declaration => Template.Declaration;
		public string Key => Declaration.Name;
		public CAbiTypeKind Kind { get; }
		public List<CAbiFieldSymbol> Fields { get; } = [];
		public ResolvedType? EnumUnderlyingType { get; set; }
		public int Size { get; set; }
		public int Alignment { get; set; } = 1;
		public bool LayoutBuilt { get; set; }
		public bool LayoutBuilding { get; set; }

		public CAbiFieldSymbol? FindField(string name) =>
			Fields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal));
	}

	internal sealed record UnionVariantField(string Name, ResolvedType Type);
	internal sealed record UnionVariant(string Name, uint Tag, UnionVariantField[] Fields);

	internal sealed class UnionSpecialization
	{
		public UnionSpecialization(string key, TypeTemplateSymbol template, UnionVariant[] variants)
		{
			Key = key;
			Template = template;
			Variants = variants;
			MaxPayloadFields = variants.Max(v => v.Fields.Length);
			StorageSize = checked(8 + (MaxPayloadFields * 8));
		}

		public string Key { get; }
		public TypeTemplateSymbol Template { get; }
		public UnionVariant[] Variants { get; }
		public int MaxPayloadFields { get; }
		public int StorageSize { get; }

		public UnionVariant? FindVariant(string name) =>
			Variants.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal));
	}

	internal sealed record GenericFunctionTemplate(
		string FilePath,
		string SymbolName,
		FunctionDeclarationSyntax Declaration,
		ObjectTypeSymbol? ReceiverType,
		IReadOnlyDictionary<string, ResolvedType> DeclaringTypeSubstitutions);

	internal sealed record ObjectFieldSymbol(
		string Name,
		ResolvedType Type,
		int Offset,
		bool Mutable,
		bool Readable,
		bool IsProperty,
		string DeclaringType,
		ExpressionSyntax? Initializer);

	internal sealed class ObjectTypeSymbol
	{
		public ObjectTypeSymbol(
			string filePath,
			TypeTemplateSymbol template,
			string? key = null,
			IReadOnlyDictionary<string, ResolvedType>? typeSubstitutions = null,
			bool managedByProfile = false)
		{
			FilePath = filePath;
			Template = template;
			Key = key ?? template.Declaration.Name;
			TypeSubstitutions = typeSubstitutions ?? new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
			TypeId = StableTypeId(Key);
			ManagedByProfile = managedByProfile;
		}

		public string FilePath { get; }
		public TypeTemplateSymbol Template { get; }
		public string Key { get; }
		public IReadOnlyDictionary<string, ResolvedType> TypeSubstitutions { get; }
		public ulong TypeId { get; }
		public TypeDeclarationKind Kind => Template.Declaration.DeclarationKind;
		public bool IsInterface => Kind == TypeDeclarationKind.Interface;
		public bool IsValueStruct => Kind is TypeDeclarationKind.Struct or TypeDeclarationKind.RefStruct;
		public bool HasObjectHeader => Kind is TypeDeclarationKind.Class or TypeDeclarationKind.RefClass;
		public bool ManagedByProfile { get; }
		public bool IsManaged => Kind == TypeDeclarationKind.RefClass || (Kind == TypeDeclarationKind.Class && ManagedByProfile);
		public bool IsRefStruct => Kind == TypeDeclarationKind.RefStruct;
		public bool IsReadOnlyRefStruct => IsRefStruct && HasModifier(Template.Declaration.Modifiers, SyntaxKind.ReadonlyKeyword);
		public bool IsReadOnlyValueStruct => IsValueStruct && HasModifier(Template.Declaration.Modifiers, SyntaxKind.ReadonlyKeyword);
		public bool IsAbstract => HasModifier(Template.Declaration.Modifiers, SyntaxKind.AbstractKeyword) || IsInterface;
		public bool IsSealed => HasModifier(Template.Declaration.Modifiers, SyntaxKind.SealedKeyword);
		public ObjectTypeSymbol? BaseType { get; set; }
		public List<ObjectTypeSymbol> Interfaces { get; } = [];
		public List<ObjectFieldSymbol> Fields { get; } = [];
		public int Size { get; set; } = 8;
		public int Alignment { get; set; } = 8;
		public bool LayoutBuilt { get; set; }
		public bool LayoutBuilding { get; set; }

		public ObjectFieldSymbol? FindField(string name) =>
			Fields.LastOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal));

		public bool IsSameOrDerivedFrom(ObjectTypeSymbol other)
		{
			for (var current = this; current is not null; current = current.BaseType)
				if (ReferenceEquals(current, other)) return true;
			return false;
		}

		public bool Implements(ObjectTypeSymbol iface)
		{
			if (ReferenceEquals(this, iface)) return true;
			if (!iface.IsInterface) return IsSameOrDerivedFrom(iface);
			for (var current = this; current is not null; current = current.BaseType)
				if (current.Interfaces.Any(candidate => ReferenceEquals(candidate, iface) || candidate.Implements(iface))) return true;
			return false;
		}
	}

	internal sealed class TypeTemplateSymbol
	{
		public TypeTemplateSymbol(string filePath, TypeDeclarationSyntax declaration)
		{
			FilePath = filePath;
			Declaration = declaration;
		}

		public string FilePath { get; }
		public TypeDeclarationSyntax Declaration { get; }
		public int Arity => Declaration.TypeParameters.Count;
	}


	private static bool IsNativeAbiResolvedType(ResolvedType type, bool allowVoid)
	{
		// Type aliases/typedefs are transparent by the time this check runs.
		// This is essential for imported headers where `uint32_t`, user typedefs
		// and enum aliases should retain their actual C ABI instead of being
		// rejected merely because the source syntax used a named alias.
		if (type.FunctionPointer is not null)
			return type.FunctionPointer.Parameters.All(parameter => IsNativeAbiResolvedType(parameter, allowVoid: false))
				&& IsNativeAbiResolvedType(type.FunctionPointer.ReturnType, allowVoid: true);

		// Any explicit raw pointer is an ABI pointer regardless of its pointee.
		// C aggregate pointers therefore remain supported while aggregate values
		// are rejected below until Low IR gains first-class by-value aggregates.
		if (type.LowType == CyberLowType.Ptr && type.ElementType is not null)
			return true;

		if (type.CAbiType is { Kind: CAbiTypeKind.Enum })
			return IsNativeAbiIntegerType(type.LowType);
		if (type.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union })
			return false;

		// Opaque handles and direct void*/fn* values are represented as Ptr.
		if (type.LowType == CyberLowType.Ptr) {
			// Source-defined classes/structs are never silently passed by their internal
			// object pointer. Native ABI exposure must use an explicit T*/void* field or
			// an ABI aggregate. This rule is semantic and contains no stdlib type names.
			if (type.ObjectType is not null) return false;
			return type.Key != "string";
		}

		if (type.Key is "bool" or "char") return false;
		if (type.LowType == CyberLowType.Void) return allowVoid;
		return type.LowType is CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
			or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64
			or CyberLowType.Isize or CyberLowType.Usize or CyberLowType.F32 or CyberLowType.F64;
	}

	private static bool IsNativeAbiIntegerType(CyberLowType type) => type is
		CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64
		or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64
		or CyberLowType.Isize or CyberLowType.Usize;

	private static CyberLowExecutionHint GetFunctionExecutionHint(FunctionDeclarationSyntax declaration) {
		var jit = declaration.Attributes.Any(attribute => string.Equals(attribute.Name, "Jit",
			StringComparison.Ordinal));
		var noJit = declaration.Attributes.Any(attribute => string.Equals(attribute.Name, "NoJit",
			StringComparison.Ordinal));
		if (jit && noJit) return CyberLowExecutionHint.Default;
		if (jit) return CyberLowExecutionHint.PreferJit;
		if (noJit) return CyberLowExecutionHint.NoRuntimeJit;
		return CyberLowExecutionHint.Default;
	}

	private static string? GetCompilerIntrinsicName(FunctionDeclarationSyntax declaration) {
		var attribute = declaration.Attributes.FirstOrDefault(a => string.Equals(a.Name, "CompilerIntrinsic",
			StringComparison.Ordinal));
		if (attribute is null) return null;
		if (attribute.Arguments.Count != 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string name } ||
			string.IsNullOrWhiteSpace(name))
			return string.Empty;
		return name.Trim();
	}

	private static string? GetRuntimeImportName(FunctionDeclarationSyntax declaration) {
		var attribute = declaration.Attributes.FirstOrDefault(a => string.Equals(a.Name, "RuntimeImport",
			StringComparison.Ordinal));
		if (attribute is null) return null;
		if (attribute.Arguments.Count != 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string name } ||
			string.IsNullOrWhiteSpace(name))
			return string.Empty;
		return name;
	}

	private static string? GetNativeImportName(FunctionDeclarationSyntax declaration) {
		var attribute = declaration.Attributes.FirstOrDefault(a => string.Equals(a.Name, "NativeImport",
			StringComparison.Ordinal));
		if (attribute is null) return null;
		if (attribute.Arguments.Count != 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string name } ||
			string.IsNullOrWhiteSpace(name))
			return string.Empty;
		var symbol = name.Trim();
		// Native symbols are toolchain-defined, not C identifiers. In particular
		// MSVC C++ names start with '?' and contain '@'. Keep the attribute safe
		// by rejecting control/NUL characters, but otherwise preserve the exact
		// symbol emitted by Clang (`mangledName`).
		if (symbol.Any(ch => ch == '\0' || char.IsControl(ch)))
			return string.Empty;
		return symbol;
	}

	private static bool HasModifier(IReadOnlyList<ModifierSyntax> modifiers, SyntaxKind kind) =>
		modifiers.Any(m => m.Kind == kind);

	internal sealed class ErrorEffect {
		public static ErrorEffect None => new();

		public HashSet<string> Known { get; } = new(StringComparer.Ordinal);
		public bool Open { get; set; }
		public bool IsEmpty => Known.Count == 0 && !Open;

		public ErrorEffect Clone() {
			var clone = new ErrorEffect { Open = Open };
			clone.Known.UnionWith(Known);
			return clone;
		}

		public void UnionWith(ErrorEffect other) {
			Known.UnionWith(other.Known);
			Open |= other.Open;
		}

		public bool SetEquals(ErrorEffect other) =>
			Open == other.Open && Known.SetEquals(other.Known);
	}

	internal sealed record HostFunctionSymbol(
		int ImportIndex,
		string Name,
		ResolvedType ReturnType,
		ResolvedType[] ParameterTypes,
		SyntaxKind?[] ParameterPassingModes);

	internal sealed class FunctionSymbol {
		private readonly ErrorEffect _inferredEffect = new();

		public FunctionSymbol(
			int index,
			string filePath,
			string name,
			string sourceName,
			FunctionDeclarationSyntax declaration,
			ResolvedType logicalReturnType,
			ResolvedType[] parameterSemanticTypes,
			ResolvedType? declaredErrorType,
			bool isThrowable,
			PrecompiledFunctionRef? precompiled = null,
			IReadOnlyDictionary<string, ResolvedType>? typeSubstitutions = null,
			ObjectTypeSymbol? receiverType = null,
			bool isConstructor = false,
			bool isFinalizer = false,
			ConstructorInitializerSyntax? constructorInitializer = null) {
			Index = index;
			FilePath = filePath;
			Name = name;
			SourceName = sourceName;
			Declaration = declaration;
			LogicalReturnType = logicalReturnType;
			ParameterSemanticTypes = parameterSemanticTypes;
			ParameterPassingModes = declaration.Parameters.Select(parameter => parameter.PassingMode).ToArray();
			var explicitParameterTypes = parameterSemanticTypes.Select((type, index) =>
				ParameterPassingModes[index] is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword
					? CyberLowType.Ptr
					: type.LowType).ToArray();
			ReceiverType = receiverType;
			IsConstructor = isConstructor;
			IsFinalizer = isFinalizer;
			ConstructorInitializer = constructorInitializer;
			IsVirtual = receiverType is not null && HasModifier(declaration.Modifiers, SyntaxKind.VirtualKeyword);
			IsOverride = receiverType is not null && HasModifier(declaration.Modifiers, SyntaxKind.OverrideKeyword);
			IsAbstract = receiverType is not null && HasModifier(declaration.Modifiers, SyntaxKind.AbstractKeyword);
			IsSealed = receiverType is not null && HasModifier(declaration.Modifiers, SyntaxKind.SealedKeyword);
			ParameterTypes = receiverType is null
				? explicitParameterTypes
				: new[] { CyberLowType.Ptr }.Concat(explicitParameterTypes).ToArray();
			DeclaredErrorType = declaredErrorType;
			IsExplicitThrowable = isThrowable;
			IsThrowable = isThrowable;
			Precompiled = precompiled;
			TypeSubstitutions = typeSubstitutions ?? new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
			IsAsync = declaration.Modifiers.Any(modifier => modifier.Kind == SyntaxKind.AsyncKeyword);
			ExecutionHint = GetFunctionExecutionHint(declaration);
		}

		public int Index { get; }
		public string FilePath { get; }
		public string Name { get; }
		public string SourceName { get; }
		public FunctionDeclarationSyntax Declaration { get; }
		public ResolvedType LogicalReturnType { get; }
		public bool IsAsync { get; }
		public CyberLowExecutionHint ExecutionHint { get; }
		public IReadOnlyDictionary<string, ResolvedType> TypeSubstitutions { get; }
		public CyberLowType BodyReturnType => LogicalReturnType.LowType;
		public CyberLowType ReturnType => IsAsync ? CyberLowType.U64 : LogicalReturnType.LowType;
		public ResolvedType CallReturnType => IsAsync
			? new ResolvedType(CyberLowType.U64, $"Task<{LogicalReturnType.Key}>", AwaitedType: LogicalReturnType)
			: LogicalReturnType;
		public ResolvedType[] ParameterSemanticTypes { get; }
		public SyntaxKind?[] ParameterPassingModes { get; }
		public CyberLowType[] ParameterTypes { get; }
		public ObjectTypeSymbol? ReceiverType { get; }
		public int ReceiverParameterOffset => ReceiverType is null ? 0 : 1;
		public bool IsConstructor { get; }
		public bool IsFinalizer { get; }
		public ConstructorInitializerSyntax? ConstructorInitializer { get; }
		public bool IsVirtual { get; }
		public bool IsOverride { get; }
		public bool IsAbstract { get; }
		public bool IsSealed { get; }
		public ResolvedType? DeclaredErrorType { get; }
		public bool IsExplicitThrowable { get; }
		public bool IsThrowable { get; private set; }
		public bool MayThrow => DeclaredErrorType is not null || IsThrowable;
		public CyberLowType LowReturnType => MayThrow ? CyberLowType.Ptr : ReturnType;
		public PrecompiledFunctionRef? Precompiled { get; }

		internal ErrorEffect GetErrorEffect() {
			if (DeclaredErrorType is not null) {
				var declared = new ErrorEffect();
				declared.Known.Add(DeclaredErrorType.Key);
				return declared;
			}

			if (IsExplicitThrowable)
				return new ErrorEffect { Open = true };

			return _inferredEffect.Clone();
		}

		internal bool UpdateInferredEffect(ErrorEffect effect) {
			if (_inferredEffect.SetEquals(effect))
				return false;

			_inferredEffect.Known.Clear();
			_inferredEffect.Known.UnionWith(effect.Known);
			_inferredEffect.Open = effect.Open;
			IsThrowable = !_inferredEffect.IsEmpty;
			return true;
		}

		public IReadOnlyCollection<string> KnownErrorTypeKeys {
			get {
				if (DeclaredErrorType is not null)
					return new[] { DeclaredErrorType.Key };
				return _inferredEffect.Known;
			}
		}

		public bool HasOpenErrorEffect => IsExplicitThrowable || _inferredEffect.Open;
	}

	internal sealed record PrecompiledFunctionRef(CyberCompiledLibrary Library, int LocalFunctionIndex);

	private sealed record PrecompiledRelocationContext(
		int[] Constants,
		int[] Strings,
		int[] HostImports,
		int[] Functions);

	private readonly record struct ExpressionValue(
		int ValueId,
		CyberLowType Type,
		string? TypeKey = null,
		UnionSpecialization? Union = null,
		ResolvedType? AwaitedType = null,
		ResolvedType? ElementType = null,
		IReadOnlyList<ResolvedType>? TupleElements = null,
		bool IsReference = false,
		bool IsReadonlyReference = false,
		bool IsNullable = false,
		ObjectTypeSymbol? ObjectType = null,
		bool BorrowsLocalStorage = false,
		bool OwnedByUsing = false,
		CAbiTypeSymbol? CAbiType = null,
		FunctionPointerSignature? FunctionPointer = null) {
		public static readonly ExpressionValue Void = new(-1, CyberLowType.Void, "void");
		public ResolvedType SemanticType => new(Type, TypeKey ?? Type.ToString(), Union, AwaitedType, ElementType,
			TupleElements, IsReference, IsReadonlyReference, IsNullable, ObjectType, CAbiType, FunctionPointer);
	}

	private sealed class LocalSymbol {
		public LocalSymbol(string name, ResolvedType semanticType, int valueId, bool mutable, int addressId = -1,
			bool readonlyAlias = false, bool definitelyAssigned = true, bool borrowsLocalStorage = false,
			bool plannedStorage = false) {
			Name = name;
			SemanticType = semanticType;
			ValueId = valueId;
			Mutable = mutable;
			AddressId = addressId;
			PlannedStorage = plannedStorage;
			ReadonlyAlias = readonlyAlias;
			DefinitelyAssigned = definitelyAssigned;
			BorrowsLocalStorage = borrowsLocalStorage;
		}

		public string Name { get; }
		public ResolvedType SemanticType { get; }
		public CyberLowType Type => SemanticType.LowType;
		public string TypeKey => SemanticType.Key;
		public UnionSpecialization? Union => SemanticType.Union;
		public int ValueId { get; }
		public bool Mutable { get; }
		public int AddressId { get; }
		public bool PlannedStorage { get; }
		public bool IsIndirect => AddressId >= 0;
		public bool ReadonlyAlias { get; }
		public bool DefinitelyAssigned { get; set; }
		public bool Moved { get; set; }
		public bool OwnedByUsing { get; set; }
		public bool BorrowsLocalStorage { get; set; }
	}

	private sealed class LoopContext {
		public int ContinueTarget { get; set; } = -1;
		public int DeferDepth { get; init; }
		public int TryDepth { get; init; }
		public List<int> BreakJumps { get; } = [];
		public List<int> ContinueJumps { get; } = [];
	}

	private sealed class CatchTarget {
		public required CatchClauseSyntax Clause { get; init; }
		public required ResolvedType Type { get; init; }
		public required int ErrorValueId { get; init; }
		public List<int> Jumps { get; } = [];
	}

	private sealed class TryContext {
		public required CatchTarget[] Catches { get; init; }
		public required BlockStatementSyntax? Finally { get; init; }
		public required int DeferDepth { get; init; }
		public bool CatchesEnabled { get; set; } = true;
	}

	private sealed partial class FunctionEmitter {
		private static readonly string[] AllowedAsmOptions = ["volatile", "pure", "nomemory", "readonly", "nostack",
			"preserves_flags"];
		private readonly CyberLowCompilation _compilation;
		private readonly FunctionSymbol _symbol;
		private readonly List<CyberLowType> _valueTypes = [];
		private readonly List<CyberLowInstruction> _code = [];
		private readonly List<CyberLowInlineAsm> _inlineAssembly = [];
		private readonly List<CyberLowDebugValue> _debugValues = [];
		private readonly Dictionary<int, TextSpan> _sequencePoints = new();
		private readonly Stack<Dictionary<string, LocalSymbol>> _scopes = new();
		private readonly Stack<LoopContext> _loops = new();
		private readonly Stack<TryContext> _tries = new();
		private readonly Stack<List<BlockStatementSyntax>> _deferScopes = new();
		private readonly HashSet<string> _flowNonNull = new(StringComparer.Ordinal);
		private readonly Dictionary<string, IntegerFlowRange> _flowIntegerRanges = new(StringComparer.Ordinal);
		private bool _inFinally;
		private bool _sawReturn;
		private int _unsafeDepth;
		private readonly List<ObjectTypeSymbol> _constructorRollbackTypes = [];

		public FunctionEmitter(CyberLowCompilation compilation, FunctionSymbol symbol) {
			_compilation = compilation;
			_symbol = symbol;
			CollectAddressTakenNames();
			_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));

			var scope = _scopes.Peek();
			if (symbol.ReceiverType is not null) {
				var receiverId = Allocate(CyberLowType.Ptr);
				var receiverSemantic = new ResolvedType(CyberLowType.Ptr, symbol.ReceiverType.Key,
					ObjectType: symbol.ReceiverType);
				scope.Add("this", new LocalSymbol("this", receiverSemantic, receiverId, mutable: false));
				RegisterDebugValue(receiverId, "this", symbol.ReceiverType.Key, CyberLowDebugValueKind.Parameter,
					symbol.Declaration.Span);
			}

			for (var i = 0; i < symbol.Declaration.Parameters.Count; i++) {
				var parameter = symbol.Declaration.Parameters[i];
				var valueId = Allocate(symbol.ParameterTypes[i + symbol.ReceiverParameterOffset]);
				if (scope.ContainsKey(parameter.Name)) {
					Error(parameter.Span, $"Duplicate parameter name '{parameter.Name}'.");
					continue;
				}
				var mode = symbol.ParameterPassingModes[i];
				if (mode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword) {
					var readonlyAlias = mode == SyntaxKind.InKeyword;
					var assigned = mode != SyntaxKind.OutKeyword;
					scope.Add(parameter.Name, new LocalSymbol(parameter.Name, symbol.ParameterSemanticTypes[i], valueId,
						mutable: !readonlyAlias, addressId: valueId, readonlyAlias: readonlyAlias,
						definitelyAssigned: assigned));
				} else {
					scope.Add(parameter.Name, new LocalSymbol(parameter.Name, symbol.ParameterSemanticTypes[i], valueId,
						mutable: true, borrowsLocalStorage: symbol.ParameterSemanticTypes[i].IsReference));
				}
				RegisterDebugValue(valueId, parameter.Name,
					mode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword ? symbol.ParameterSemanticTypes[i].Key + "&" : symbol.ParameterSemanticTypes[i].Key, CyberLowDebugValueKind.Parameter, parameter.Span);
			}
			// Parameter IDs must occupy the initial contiguous ABI range. Allocate
			// address-taken parameter slots only after that range is complete.
			foreach (var name in scope.Keys.ToArray()) {
				var local = scope[name];
				if (local.IsIndirect || !_addressTakenNames.Contains(name)) continue;
				var planned = CreateLocal(name, local.SemanticType, local.ValueId, local.Mutable,
					definitelyAssigned: local.DefinitelyAssigned, borrowsLocalStorage: local.BorrowsLocalStorage);
				scope[name] = planned;
				if (planned.IsIndirect) UpdateAddressDebugValue(local.ValueId, name, planned);
			}
		}

		private static ExpressionValue FromResolvedType(
			int valueId,
			ResolvedType type,
			bool borrowsLocalStorage = false,
			bool ownedByUsing = false) =>
			new(
				valueId, type.LowType, type.Key, type.Union, type.AwaitedType, type.ElementType, type.TupleElements,
				type.IsReference, type.IsReadonlyReference, type.IsNullable, type.ObjectType,
				borrowsLocalStorage, ownedByUsing, type.CAbiType, type.FunctionPointer);

		public CyberLowFunction Emit() {
			if (_symbol.IsAbstract) {
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString($"Abstract method '{_symbol.Name}' was invoked without a concrete override.")));
				_sawReturn = true;
			} else {
				if (_symbol.IsConstructor)
					EmitConstructorPreamble();

			if (_symbol.Declaration.ExpressionBody is not null) {
				var expressionFirstPc = _code.Count;
				if (_symbol.BodyReturnType == CyberLowType.Void) {
					CompileExpression(_symbol.Declaration.ExpressionBody);
					if (_symbol.IsAsync) {
						var task = EmitCompletedTask(ExpressionValue.Void, _symbol.LogicalReturnType);
						Emit(CyberLowInstruction.Return(task.ValueId));
					} else if (_symbol.MayThrow) {
						var success = CreateEffectResult(success: true, ExpressionValue.Void, error: null);
						Emit(CyberLowInstruction.Return(success.ValueId));
					} else {
						Emit(CyberLowInstruction.Return());
					}
				} else {
					var value = CompileExpression(
						_symbol.Declaration.ExpressionBody,
						_symbol.LogicalReturnType.LowType,
						_symbol.LogicalReturnType.Union,
						_symbol.LogicalReturnType.Key,
						_symbol.LogicalReturnType);
					RequireCompatible(_symbol.Declaration.ExpressionBody.Span, _symbol.LogicalReturnType, value);
					if (value.BorrowsLocalStorage)
						Error(_symbol.Declaration.ExpressionBody.Span,
							"A checked reference to local storage cannot escape through return.");
					if (_symbol.IsAsync) {
						var task = EmitCompletedTask(value, _symbol.LogicalReturnType);
						Emit(CyberLowInstruction.Return(task.ValueId));
					} else if (_symbol.MayThrow) {
						var success = CreateEffectResult(success: true, value, error: null);
						Emit(CyberLowInstruction.Return(success.ValueId));
					} else {
						Emit(CyberLowInstruction.Return(value.ValueId));
					}
				}
				MarkSequenceRange(expressionFirstPc, _code.Count, _symbol.Declaration.ExpressionBody.Span);
				_sawReturn = true;
			} else if (_symbol.Declaration.Body is not null) {
				CompileBlock(_symbol.Declaration.Body, createScope: false);
			}
			}

			if (_symbol.Declaration.Body is not null || _symbol.Declaration.ExpressionBody is not null)
				ValidateOutParametersAssigned(_symbol.Declaration.Span);

			if (_symbol.BodyReturnType == CyberLowType.Void) {
				if (_code.Count == 0 || _code[^1].Op != CyberLowOp.Return) {
					EmitDeferredCleanupsToDepth(0);
					if (_symbol.IsAsync) {
						var task = EmitCompletedTask(ExpressionValue.Void, _symbol.LogicalReturnType);
						Emit(CyberLowInstruction.Return(task.ValueId));
					} else if (_symbol.MayThrow) {
						var success = CreateEffectResult(success: true, ExpressionValue.Void, error: null);
						Emit(CyberLowInstruction.Return(success.ValueId));
					} else {
						Emit(CyberLowInstruction.Return());
					}
				}
			} else if (!_sawReturn) {
				Error(_symbol.Declaration.Span,
					$"Function '{_symbol.Name}' must return {_symbol.LogicalReturnType.Key}.");
				var zero = EmitConstant(Zero(_symbol.BodyReturnType));
				if (_symbol.IsAsync) {
					var task = EmitCompletedTask(zero, _symbol.LogicalReturnType);
					Emit(CyberLowInstruction.Return(task.ValueId));
				} else if (_symbol.MayThrow) {
					var success = CreateEffectResult(success: true, zero, error: null);
					Emit(CyberLowInstruction.Return(success.ValueId));
				} else {
					Emit(CyberLowInstruction.Return(zero.ValueId));
				}
			} else if (_code.Count == 0 || _code[^1].Op != CyberLowOp.Return) {
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString($"Function '{_symbol.Name}' reached a non-returning path.")));
			}

			var exported = _symbol.Declaration.Modifiers.Any(m => m.Kind == SyntaxKind.ExportKeyword);
			var debugInfo = new CyberLowFunctionDebugInfo(
				_symbol.SourceName,
				_symbol.FilePath,
				_symbol.Declaration.Span.Start,
				_symbol.Declaration.Span.Length,
				_debugValues
					.OrderBy(value => value.ValueId)
					.ThenBy(value => value.Name, StringComparer.Ordinal)
					.ToArray(),
				_sequencePoints
					.OrderBy(pair => pair.Key)
					.Select(pair => new CyberLowSequencePoint(pair.Key, pair.Value.Start, pair.Value.Length))
					.ToArray(),
				OverloadSignature(_symbol.ParameterSemanticTypes, _symbol.ParameterPassingModes));

			return new CyberLowFunction(
				_symbol.Name,
				_symbol.LowReturnType,
				_symbol.ParameterTypes,
				_valueTypes.ToArray(),
				_code.ToArray(),
				exported,
				debugInfo,
				_inlineAssembly.ToArray(),
				_symbol.ExecutionHint,
				_compilation.ReadNativePlacement(_symbol.FilePath, _symbol.Declaration.Attributes, allowThreadLocal: false));
		}

		private void EmitConstructorPreamble() {
			var objectType = _symbol.ReceiverType;
			if (objectType is null) return;
			var receiverLocal = FindLocal("this");
			if (receiverLocal is null) return;
			var receiver = new ExpressionValue(receiverLocal.ValueId, CyberLowType.Ptr, objectType.Key,
				ObjectType: objectType);
			var initializer = _symbol.ConstructorInitializer;
			if (initializer is not null && initializer.Arguments.Any(ContainsThisReference)) {
				Error(initializer.Span, "Constructor initializer arguments cannot access 'this' before base/delegated construction has completed.");
				return;
			}

			if (initializer is not null && string.Equals(initializer.Target, "this", StringComparison.Ordinal)) {
				if (!_compilation._constructorsByType.TryGetValue(objectType.Key, out var constructors) ||
					constructors.Count == 0) {
					Error(initializer.Span, $"Type '{objectType.Key}' has no constructor overloads for this(...).");
					return;
				}
				var target = ResolveFunctionOverload($"{objectType.Key}.new", constructors, initializer.Arguments,
					initializer.Span);
				if (target is null) return;
				if (ReferenceEquals(target, _symbol)) {
					Error(initializer.Span, $"Constructor '{objectType.Key}.new' cannot delegate directly to itself with this(...).");
					return;
				}
				_compilation._constructorDelegations[_symbol] = target;
				InvokeFunction(target, initializer.Arguments, initializer.Span, receiver);
				MarkConstructorRollbackChain(objectType);
				return;
			}

			var baseType = objectType.BaseType;
			if (baseType is not null) {
				var baseArguments = initializer is not null && string.Equals(initializer.Target, "base",
					StringComparison.Ordinal)
					? initializer.Arguments
					: Array.Empty<ExpressionSyntax>();
				if (!_compilation._constructorsByType.TryGetValue(baseType.Key, out var baseConstructors) ||
					baseConstructors.Count == 0) {
					Error(_symbol.Declaration.Span,
						$"Base type '{baseType.Key}' has no constructor available for '{objectType.Key}'.");
					return;
				}
				var baseConstructor = ResolveFunctionOverload($"{baseType.Key}.new", baseConstructors, baseArguments,
					initializer?.Span ?? _symbol.Declaration.Span);
				if (baseConstructor is null) {
					if (initializer is null)
						Error(_symbol.Declaration.Span,
							$"Base type '{baseType.Key}' has no parameterless constructor. Add ': base(...)' to '{objectType.Key}.new'.");
					return;
				}
				InvokeFunction(baseConstructor, baseArguments, initializer?.Span ?? _symbol.Declaration.Span, receiver);
				MarkConstructorRollbackChain(baseType);
			} else if (initializer is not null && string.Equals(initializer.Target, "base", StringComparison.Ordinal)) {
				Error(initializer.Span, $"Root type '{objectType.Key}' cannot use base(...); it has no base class.");
			}

			EmitOwnFieldInitializers();
			if (_constructorRollbackTypes.All(type => !ReferenceEquals(type, objectType)))
				_constructorRollbackTypes.Add(objectType);
		}

		private static bool ContainsThisReference(ExpressionSyntax expression) => expression switch {
			NameExpressionSyntax name => string.Equals(name.Name, "this", StringComparison.Ordinal),
			UnaryExpressionSyntax unary => ContainsThisReference(unary.Operand),
			BinaryExpressionSyntax binary => ContainsThisReference(binary.Left) || ContainsThisReference(binary.Right),
			CastExpressionSyntax cast => ContainsThisReference(cast.Expression),
			AssignmentExpressionSyntax assignment => ContainsThisReference(assignment.Target) ||
				ContainsThisReference(assignment.Value),
			ConditionalExpressionSyntax conditional => ContainsThisReference(conditional.Condition) ||
				ContainsThisReference(conditional.WhenTrue) || ContainsThisReference(conditional.WhenFalse),
			ParenthesizedExpressionSyntax parenthesized => ContainsThisReference(parenthesized.Expression),
			PassingArgumentExpressionSyntax passing => ContainsThisReference(passing.Expression),
			CallExpressionSyntax call => ContainsThisReference(call.Target) ||
				call.Arguments.Any(ContainsThisReference),
			MemberAccessExpressionSyntax member => ContainsThisReference(member.Target),
			IndexExpressionSyntax index => ContainsThisReference(index.Target) ||
				index.Arguments.Any(ContainsThisReference),
			PostfixExpressionSyntax postfix => ContainsThisReference(postfix.Operand),
			NewExpressionSyntax created => created.Arguments.Any(ContainsThisReference) ||
				created.Initializers.Any(item => ContainsThisReference(item.Value)),
			TupleExpressionSyntax tuple => tuple.Elements.Any(ContainsThisReference),
			ArrayLiteralExpressionSyntax array => array.Elements.Any(ContainsThisReference),
			MatchExpressionSyntax match => ContainsThisReference(match.Expression)
				|| match.Arms.Any(arm => (arm.Guard is not null && ContainsThisReference(arm.Guard)) ||
					ContainsThisReference(arm.Value)),
			_ => false
		};

		private void MarkConstructorRollbackChain(ObjectTypeSymbol type) {
			var chain = new Stack<ObjectTypeSymbol>();
			for (var current = type; current is not null; current = current.BaseType)
				chain.Push(current);
			while (chain.Count != 0) {
				var current = chain.Pop();
				if (_constructorRollbackTypes.All(type => !ReferenceEquals(type, current)))
					_constructorRollbackTypes.Add(current);
			}
		}

		private void EmitConstructorRollback(TextSpan span) {
			if (!_symbol.IsConstructor || _constructorRollbackTypes.Count == 0) return;
			var receiverLocal = FindLocal("this");
			if (receiverLocal is null) return;
			var receiverType = _symbol.ReceiverType;
			if (receiverType is null) return;
			var receiver = new ExpressionValue(receiverLocal.ValueId, CyberLowType.Ptr, receiverType.Key,
				ObjectType: receiverType);
			for (var i = _constructorRollbackTypes.Count - 1; i >= 0; i--) {
				var type = _constructorRollbackTypes[i];
				if (_compilation._finalizersByType.TryGetValue(type.Key, out var finalizer))
					InvokeFunction(finalizer, Array.Empty<ExpressionSyntax>(), span, receiver);
			}
		}

		private void EmitOwnFieldInitializers() {
			var objectType = _symbol.ReceiverType;
			if (objectType is null) return;
			var receiver = FindLocal("this");
			if (receiver is null) return;

			foreach (var field in objectType.Fields.Where(field => string.Equals(field.DeclaringType, objectType.Key,
				StringComparison.Ordinal))) {
				if (field.Initializer is null) continue;
				var value = CompileExpression(
					field.Initializer,
					field.Type.LowType,
					field.Type.Union,
					field.Type.Key,
					field.Type);
				RequireCompatible(field.Initializer.Span, field.Type, value);
				if (value.BorrowsLocalStorage) {
					Error(field.Initializer.Span, $"Field '{objectType.Key}.{field.Name}' cannot capture a checked reference to local storage.");
					continue;
				}
				StoreAt(receiver.ValueId, field.Offset, value);
			}
		}

		private void CompileBlock(BlockStatementSyntax block, bool createScope = true) {
			if (createScope) _scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
			_deferScopes.Push([]);
			foreach (var statement in block.Statements)
				CompileStatement(statement);
			EmitDeferredScope(_deferScopes.Peek());
			_deferScopes.Pop();
			if (createScope) _scopes.Pop();
		}

		private void EmitDeferredScope(List<BlockStatementSyntax> blocks) {
			for (var i = blocks.Count - 1; i >= 0; i--)
				CompileBlock(blocks[i]);
		}

		private void EmitDeferredCleanupsToDepth(int depth) {
			if (depth < 0) depth = 0;
			var active = _deferScopes.ToArray(); // Stack enumerates innermost -> outermost.
			var count = Math.Max(0, _deferScopes.Count - depth);
			for (var i = 0; i < count; i++)
				EmitDeferredScope(active[i]);
		}

		private void EmitFinalizersToTryDepth(int depth) {
			if (_inFinally) return;
			var count = Math.Max(0, _tries.Count - Math.Max(0, depth));
			foreach (var context in _tries.Take(count))
				if (context.Finally is not null)
					CompileFinallyBody(context.Finally);
		}

		private void CompileStatement(StatementSyntax statement) {
			var firstPc = _code.Count;
			switch (statement) {
				case BlockStatementSyntax block:
					CompileBlock(block);
					break;

				case VariableDeclarationStatementSyntax variable:
					CompileVariable(variable);
					break;

				case UsingVariableDeclarationStatementSyntax @using:
					CompileUsingVariable(@using);
					break;

				case UsingCleanupStatementSyntax cleanup:
					CompileUsingCleanup(cleanup);
					break;

				case DestructuringVariableDeclarationStatementSyntax destructuring:
					CompileDestructuringVariable(destructuring);
					break;

				case YieldStatementSyntax yield:
					Error(yield.Span, "yield is only valid in a generator function; generator state-machine lowering is not available for ordinary functions.");
					break;

				case ExpressionStatementSyntax expression:
					CompileExpression(expression.Expression);
					break;

				case ReturnStatementSyntax @return:
					CompileReturn(@return);
					break;

				case ThrowStatementSyntax @throw:
					CompileThrow(@throw);
					break;

				case IfStatementSyntax @if:
					CompileIf(@if);
					break;

				case WhileStatementSyntax @while:
					CompileWhile(@while);
					break;

				case DoWhileStatementSyntax doWhile:
					CompileDoWhile(doWhile);
					break;

				case ForStatementSyntax @for:
					CompileFor(@for);
					break;

				case ForEachStatementSyntax forEach:
					CompileForEach(forEach);
					break;

				case LoopStatementSyntax loop:
					CompileLoop(loop);
					break;

				case TryStatementSyntax @try:
					CompileTry(@try);
					break;

				case MatchStatementSyntax match:
					CompileMatch(match);
					break;

				case BreakStatementSyntax @break:
					CompileBreak(@break);
					break;

				case ContinueStatementSyntax @continue:
					CompileContinue(@continue);
					break;

				case DeferStatementSyntax defer:
					if (_deferScopes.Count == 0)
						Error(defer.Span, "defer requires a lexical block scope.");
					else
						_deferScopes.Peek().Add(defer.Body);
					break;

				case OverflowModeStatementSyntax overflowMode:
					WithOverflowMode(overflowMode.Checked, () => CompileBlock(overflowMode.Body));
					break;

				case UnsafeStatementSyntax unsafeStatement:
					// Sandboxes restrict unsafe syntax in user project sources, not in trusted
					// compiler/stdlib implementation files. Source-owned Span/String/Console need
					// small audited unsafe regions internally while still exposing safe APIs.
					if (!_compilation._project.Sandbox.AllowUnsafeMemory
						&& _compilation.IsUserProjectSource(_symbol.FilePath)) {
						Error(unsafeStatement.Span, $"unsafe memory is disabled by sandbox profile '{_compilation._project.Sandbox.Profile}'.");
						break;
					}
					_unsafeDepth++;
					try {
						CompileBlock(unsafeStatement.Body);
					} finally {
						_unsafeDepth--;
					}
					break;

				case AsmStatementSyntax asm:
					CompileAsm(asm);
					break;

				case DeleteStatementSyntax delete:
					CompileDelete(delete);
					break;

				case ErrorStatementSyntax error:
					Error(error.Span, error.Message);
					break;

				default:
					Error(statement.Span, $"Statement {statement.GetType().Name} is not lowered by the base compiler.");
					break;
			}

			MarkSequenceRange(firstPc, _code.Count, statement.Span);
		}

		private void CompileAsm(AsmStatementSyntax statement) {
			if (!_compilation._project.Sandbox.AllowInlineAssembly) {
				Error(statement.Span, $"inline asm is disabled by sandbox profile '{_compilation._project.Sandbox.Profile}'.");
				return;
			}
			if (_unsafeDepth == 0) {
				Error(statement.Span, "inline asm requires an explicit unsafe { ... } scope.");
				return;
			}
			if (!_compilation._project.Target.IsNative) {
				Error(statement.Span, "inline asm requires a native backend that supports inline assembly.");
				return;
			}

			if (statement.Condition is not null) {
				var evaluator = new CyberCompileTimeEnvironment(_compilation._project);
				if (!evaluator.EvaluateCondition(statement.Condition, _symbol.FilePath, _compilation._diagnostics))
					return;
			}

			var actualArch = CurrentAsmArchitecture();
			var actualCpu = CurrentAsmCpu();
			if (statement.Architectures.Count != 0 &&
				!statement.Architectures.Any(selector => AsmTargetSelectorMatches(selector, actualArch, actualCpu))) {
				Error(statement.Span, $"asm block targets [{string.Join(", ", statement.Architectures)}], but the current compilation architecture is arch='{actualArch}', cpu='{actualCpu}'. Guard target-specific assembly with asm(when: ...) or a top-level when block.");
				return;
			}

			if (!string.IsNullOrWhiteSpace(statement.Cpu) && !AsmCpuMatches(statement.Cpu!)) {
				Error(statement.Span, $"asm block requires CPU '{statement.Cpu}', but target.cpu/triple resolves to '{CurrentAsmCpu()}'.");
				return;
			}
			if (!string.IsNullOrWhiteSpace(statement.MinimumCpu) && !AsmMinimumCpuSatisfied(statement.MinimumCpu!)) {
				Error(statement.Span, $"asm block requires at least CPU '{statement.MinimumCpu}', but target.cpu/triple resolves to '{CurrentAsmCpu()}'.");
				return;
			}

			var missingFeatures = statement.RequiredFeatures
				.Where(feature => !AsmTargetFeatureEnabled(feature))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray();
			if (missingFeatures.Length != 0) {
				Error(statement.Span, $"asm block requires target feature(s) {string.Join(", ", missingFeatures.Select(f => "+" + f))}. Enable them in target.features.");
				return;
			}

			var syntax = NormalizeAsmSyntax(statement.Syntax, actualArch, statement.Span);
			var options = statement.Options.Select(NormalizeAsmName).Where(name => name.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
			var allowedOptions = new HashSet<string>(AllowedAsmOptions, StringComparer.OrdinalIgnoreCase);
			foreach (var option in options)
				if (!allowedOptions.Contains(option))
					Error(statement.Span, $"Unknown asm option '{option}'. Supported: volatile, pure, nomemory, readonly, nostack, preserves_flags.");
			if (options.Contains("volatile", StringComparer.OrdinalIgnoreCase) && options.Contains("pure",
				StringComparer.OrdinalIgnoreCase))
				Error(statement.Span, "asm options .volatile and .pure are mutually exclusive.");
			if (options.Contains("nomemory", StringComparer.OrdinalIgnoreCase) && options.Contains("readonly",
				StringComparer.OrdinalIgnoreCase))
				Error(statement.Span, "asm options .nomemory and .readonly are mutually exclusive.");
			if (options.Contains("pure", StringComparer.OrdinalIgnoreCase) && options.Contains("readonly",
				StringComparer.OrdinalIgnoreCase))
				Error(statement.Span, "asm option .pure cannot use hidden memory reads; pass memory through operands or use .readonly without .pure.");

			var placeholders = new HashSet<string>(StringComparer.Ordinal);
			var lowOperands = new List<CyberLowAsmOperand>();
			var outputWrites = new List<(LocalSymbol Local, int OutputValueId, TextSpan Span)>();
			foreach (var operand in statement.Operands) {
				if (string.IsNullOrWhiteSpace(operand.Placeholder) || !placeholders.Add(operand.Placeholder)) {
					Error(operand.Span, string.IsNullOrWhiteSpace(operand.Placeholder)
						? "asm operand placeholder cannot be empty."
						: $"asm operand placeholder '{operand.Placeholder}' is declared more than once.");
					continue;
				}

				var constraint = NormalizeAsmConstraint(operand.Constraint, actualArch, operand.Span);
				if (operand.Direction != AsmOperandDirection.In && string.Equals(constraint, "i",
					StringComparison.Ordinal)) {
					Error(operand.Span, "asm out/inout operands cannot use the immediate ('imm') constraint.");
					continue;
				}
				if (operand.Direction == AsmOperandDirection.In) {
					var input = CompileExpression(operand.Expression);
					if (!IsAsmScalar(input.Type)) {
						Error(operand.Span, $"asm input '{operand.Placeholder}' must be an integer, float, pointer or reference-sized scalar; got '{input.TypeKey ?? input.Type.ToString()}'.");
						continue;
					}
					lowOperands.Add(new CyberLowAsmOperand(CyberLowAsmOperandDirection.In, operand.Placeholder,
						constraint, input.Type, InputValueId: input.ValueId));
					continue;
				}

				if (operand.Expression is not NameExpressionSyntax targetName) {
					Error(operand.Span, "asm out/inout operand must target a local variable name.");
					continue;
				}
				var local = FindLocal(targetName.Name);
				if (local is null) {
					Error(targetName.Span, UnknownLocalMessage(targetName.Name));
					continue;
				}
				if (!local.Mutable || local.ReadonlyAlias) {
					Error(operand.Span, $"asm output target '{targetName.Name}' is readonly.");
					continue;
				}
				if (local.OwnedByUsing) {
					Error(operand.Span, $"asm cannot overwrite resource '{targetName.Name}' owned by using.");
					continue;
				}
				if (!IsAsmScalar(local.Type)) {
					Error(operand.Span, $"asm output '{targetName.Name}' must use a scalar LowIR type; got '{local.TypeKey}'.");
					continue;
				}
				if (operand.Direction == AsmOperandDirection.InOut && (!local.DefinitelyAssigned || local.Moved)) {
					Error(operand.Span, $"asm inout operand '{targetName.Name}' must be definitely assigned and not moved before the asm block.");
					continue;
				}

				var inputValueId = -1;
				if (operand.Direction == AsmOperandDirection.InOut) {
					inputValueId = local.IsIndirect
						? LoadAt(local.AddressId, 0, local.Type, local.TypeKey, local.Union, local.SemanticType).ValueId
						: local.ValueId;
				}
				var outputValueId = Allocate(local.Type);
				lowOperands.Add(new CyberLowAsmOperand(
					operand.Direction == AsmOperandDirection.Out ? CyberLowAsmOperandDirection.Out : CyberLowAsmOperandDirection.InOut,
					operand.Placeholder,
					constraint,
					local.Type,
					inputValueId,
					outputValueId));
				outputWrites.Add((local, outputValueId, operand.Span));
			}

			var clobbers = statement.Clobbers.Select(NormalizeAsmName).Where(name => name.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (options.Contains("nomemory", StringComparer.OrdinalIgnoreCase) && clobbers.Contains("memory",
				StringComparer.OrdinalIgnoreCase))
				Error(statement.Span, "asm option .nomemory conflicts with clobber(\"memory\").");
			if (!options.Contains("nomemory", StringComparer.OrdinalIgnoreCase)
				&& !options.Contains("pure", StringComparer.OrdinalIgnoreCase)
				&& !clobbers.Contains("memory", StringComparer.OrdinalIgnoreCase))
				clobbers.Add("memory"); // safe default: opaque assembly may touch memory unless explicitly promised otherwise.
			if ((actualArch is "x86" or "x64") && !options.Contains("preserves_flags",
				StringComparer.OrdinalIgnoreCase) && !clobbers.Contains("cc", StringComparer.OrdinalIgnoreCase))
				clobbers.Add("cc");

			if (options.Contains("pure", StringComparer.OrdinalIgnoreCase)) {
				if (clobbers.Any(c => !string.Equals(c, "cc", StringComparison.OrdinalIgnoreCase)))
					Error(statement.Span, "pure asm cannot declare memory/register clobbers; use a normal or volatile asm block for side effects.");
				if (lowOperands.All(operand => operand.Direction == CyberLowAsmOperandDirection.In))
					Error(statement.Span, "pure asm must produce at least one out/inout value.");
			}

			ValidateAsmTemplatePlaceholders(statement, placeholders);
			var template = string.Join("\n", statement.Templates);
			var descriptor = new CyberLowInlineAsm(template, actualArch, syntax, options, clobbers, lowOperands);
			var descriptorIndex = _inlineAssembly.Count;
			_inlineAssembly.Add(descriptor);
			Emit(CyberLowInstruction.InlineAsm(descriptorIndex));

			foreach (var (local, outputValueId, span) in outputWrites) {
				if (local.IsIndirect)
					Emit(CyberLowInstruction.Store(local.AddressId, outputValueId));
				else
					Emit(CyberLowInstruction.Move(local.ValueId, outputValueId));
				local.DefinitelyAssigned = true;
				local.Moved = false;
				local.BorrowsLocalStorage = false;
			}
		}

		private void ValidateAsmTemplatePlaceholders(AsmStatementSyntax statement, HashSet<string> placeholders) {
			var template = string.Join("\n", statement.Templates);
			var referenced = new HashSet<string>(StringComparer.Ordinal);
			for (var i = 0; i < template.Length; i++) {
				if (template[i] != '{') continue;
				if (i + 1 < template.Length && template[i + 1] == '{') {
					i++;
					continue;
				}
				var close = template.IndexOf('}', i + 1);
				if (close < 0) {
					Error(statement.Span, "asm template contains an unterminated '{' placeholder.");
					return;
				}
				var name = template[(i + 1)..close].Trim();
				if (name.Length == 0)
					Error(statement.Span, "asm template placeholder cannot be empty.");
				else if (!placeholders.Contains(name))
					Error(statement.Span, $"asm template references unknown operand '{{{name}}}'.");
				else
					referenced.Add(name);
				i = close;
			}

			foreach (var operand in statement.Operands)
				if (!string.IsNullOrWhiteSpace(operand.Placeholder) && !referenced.Contains(operand.Placeholder))
					_compilation.Add(_symbol.FilePath, operand.Span,
						$"asm operand '{operand.Placeholder}' is not referenced by the template.",
						CyberDiagnosticSeverity.Warning);
		}

		private string NormalizeAsmSyntax(string syntax, string arch, TextSpan span) {
			var value = NormalizeAsmName(syntax);
			if (value is "" or "default")
				return arch is "x86" or "x64" ? "intel" : "default";
			if (value is "intel" or "att") {
				if (arch is not ("x86" or "x64"))
					Error(span, $"asm syntax '.{value}' is valid only for x86/x64 targets.");
				return value;
			}
			if (value is "gnu" or "unified")
				return "default";
			Error(span, $"Unknown asm syntax '{syntax}'. Supported: default, intel, att/gnu/unified.");
			return "default";
		}

		private string NormalizeAsmConstraint(string constraint, string arch, TextSpan span) {
			var value = constraint.Trim();
			if (value.Length == 0 || string.Equals(value, "reg", StringComparison.OrdinalIgnoreCase)) return "r";
			if (string.Equals(value, "fpreg",
				StringComparison.OrdinalIgnoreCase)) return arch is "x86" or "x64" ? "x" : "w";
			if (string.Equals(value, "imm", StringComparison.OrdinalIgnoreCase)) return "i";
			if (value.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.'))) {
				Error(span, $"Invalid asm register/constraint '{constraint}'. Use reg, fpreg, imm or a concrete register such as \"rax\".");
				return "r";
			}
			return "{" + value.ToLowerInvariant() + "}";
		}

		private string CurrentAsmArchitecture() => CyberTargetDataModel.Resolve(_compilation._project.Target).Architecture;

		private static bool AsmTargetSelectorMatches(string requested, string actualArch, string actualCpu) {
			var normalized = NormalizeAsmName(requested);
			if (normalized is "i386" or "i486" or "i586" or "i686" or "x86_64_v2" or "x86_64_v3" or "x86_64_v4")
				return string.Equals(normalized, actualCpu, StringComparison.OrdinalIgnoreCase);
			normalized = normalized switch {
				"x86_64" or "amd64" => "x64",
				"aarch64" => "arm64",
				_ => normalized
			};
			return string.Equals(normalized, actualArch, StringComparison.OrdinalIgnoreCase);
		}

		private string CurrentAsmCpu() => CyberTargetDataModel.Resolve(_compilation._project.Target).Cpu;

		private bool AsmCpuMatches(string requested) =>
			string.Equals(NormalizeAsmName(requested), CurrentAsmCpu(), StringComparison.OrdinalIgnoreCase);

		private bool AsmMinimumCpuSatisfied(string requested) {
			var need = AsmCpuRank(requested);
			var current = CurrentAsmCpu();
			var actual = AsmCpuRank(current);
			if (need >= 0 && actual >= 0) return actual >= need;
			if (need >= 0 && CurrentAsmArchitecture() == "x64" && need <= 64) return true;
			return string.Equals(NormalizeAsmName(requested), current, StringComparison.OrdinalIgnoreCase);
		}

		private static int AsmCpuRank(string value) => NormalizeAsmName(value) switch {
			"i386" => 3,
			"i486" => 4,
			"i586" => 5,
			"i686" => 6,
			"x86_64" or "x64" or "amd64" => 64,
			"x86_64_v2" => 65,
			"x86_64_v3" => 66,
			"x86_64_v4" => 67,
			_ => -1
		};

		private bool AsmTargetFeatureEnabled(string requested) {
			var feature = NormalizeAsmName(requested).TrimStart('+');
			if (feature.Length == 0) return false;
			var arch = CurrentAsmArchitecture();
			var currentCpu = CurrentAsmCpu();

			var state = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
			var raw = _compilation._project.Target.Features;
			if (!string.IsNullOrWhiteSpace(raw)) {
				foreach (var item in raw.Split(',',
					StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
					var enabled = !item.StartsWith('-');
					var name = NormalizeAsmName(item.TrimStart('+', '-'));
					if (name.Length != 0) state[name] = enabled;
				}
			}
			if (state.TryGetValue(feature, out var explicitEnabled)) return explicitEnabled;

			if (arch == "x64" && (feature is "sse" or "sse2")) return true;
			if (arch == "arm64" && (feature is "neon" or "asimd")) return true;
			var rank = AsmCpuRank(currentCpu);
			if (rank >= 65 && (feature is "sse3" or "ssse3" or "sse4_1" or "sse4_2" or "popcnt" or "cx16")) return true;
			if (rank >= 66 && (feature is "avx" or "avx2" or "bmi1" or "bmi2" or "f16c" or "fma" or "lzcnt" or "movbe")) return true;
			if (rank >= 67 && (feature is "avx512f" or "avx512bw" or "avx512cd" or "avx512dq" or "avx512vl")) return true;
			return false;
		}

		private static string NormalizeAsmName(string value) => value.Trim().TrimStart('.').Replace('-',
			'_').ToLowerInvariant();

		private static bool IsAsmScalar(CyberLowType type) => type is not CyberLowType.Void;

		private void CompileDelete(DeleteStatementSyntax statement, bool isUsingCleanup = false) {
			if (statement.Expression is NameExpressionSyntax ownedName) {
				var ownedLocal = FindLocal(ownedName.Name);
				if (ownedLocal?.OwnedByUsing == true && !isUsingCleanup) {
					Error(statement.Span, $"Local '{ownedName.Name}' is owned by using and is deleted automatically at scope exit.");
					return;
				}
			}

			var value = CompileExpression(statement.Expression);

			if (_compilation._project.Language.UsesPointerArrays
				&& value.Type == CyberLowType.Ptr && value.ElementType is not null
				&& value.TypeKey?.EndsWith("[]", StringComparison.Ordinal) == true) {
				if (value.BorrowsLocalStorage) {
					Error(statement.Span, "Cannot delete a pointer-backed array literal because it borrows stack storage.");
					return;
				}
				Emit(CyberLowInstruction.Free(value.ValueId));
				if (!isUsingCleanup && statement.Expression is NameExpressionSyntax pointerArrayName) {
					var local = FindLocal(pointerArrayName.Name);
					if (local is not null) local.Moved = true;
				}
				return;
			}

			var staticType = value.ObjectType;
			if (staticType is null) {
				Error(statement.Span, "delete requires a class object or runtime array. Raw pointer release remains an unsafe/allocator operation.");
				return;
			}
			if (staticType.IsManaged) {
				Error(statement.Span, $"delete is forbidden for managed class '{staticType.Key}'; release references and let the GC reclaim it.");
				return;
			}
			if (value.IsNullable)
				EmitNonNullCheck(value, statement.Span,
					$"delete on nullable '{staticType.Key}?' requires a non-null object.");

			var candidates = _compilation._objectTypesByName.Values
				.Where(type => !type.IsInterface && !type.IsAbstract && type.IsSameOrDerivedFrom(staticType))
				.OrderBy(type => type.TypeId)
				.ToArray();

			if (candidates.Length <= 1) {
				EmitDestroyForDynamicType(value, candidates.Length == 1 ? candidates[0] : staticType, statement.Span);
			} else {
				var dynamicTypeId = LoadAt(value.ValueId, 0, CyberLowType.U64, "u64");
				var exits = new List<int>();
				foreach (var candidate in candidates) {
					var id = EmitConstant(CyberLowValue.U64(candidate.TypeId));
					var matches = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, matches, dynamicTypeId.ValueId, id.ValueId));
					var branch = Emit(CyberLowInstruction.Branch(matches, 0, 0));
					var destroyPc = _code.Count;
					EmitDestroyForDynamicType(value, candidate, statement.Span);
					exits.Add(Emit(CyberLowInstruction.Jump(0)));
					var nextPc = _code.Count;
					Patch(branch, CyberLowInstruction.Branch(matches, destroyPc, nextPc));
				}
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString($"Invalid dynamic type id while deleting '{staticType.Key}'.")));
				var join = EmitJoinPoint();
				foreach (var exit in exits) Patch(exit, CyberLowInstruction.Jump(join));
			}

			if (!isUsingCleanup && statement.Expression is NameExpressionSyntax name) {
				var local = FindLocal(name.Name);
				if (local is not null) local.Moved = true;
			}
		}

		private void EmitDestroyForDynamicType(ExpressionValue value, ObjectTypeSymbol dynamicType, TextSpan span) {
			if (dynamicType.IsManaged) {
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString($"delete reached managed ref class '{dynamicType.Key}'.")));
				return;
			}

			for (var current = dynamicType; current is not null; current = current.BaseType) {
				if (_compilation._finalizersByType.TryGetValue(current.Key, out var finalizer))
					InvokeFunction(finalizer, Array.Empty<ExpressionSyntax>(), span, value);
			}
			Emit(CyberLowInstruction.Free(value.ValueId));
		}

		private void CompileUsingVariable(UsingVariableDeclarationStatementSyntax statement) {
			CompileVariable(statement.Declaration);
			var local = FindLocal(statement.Declaration.Name);
			if (local is null)
				return;

			if (local.SemanticType.ObjectType is null) {
				Error(statement.Span, $"using resource '{local.Name}' must currently be a manual class value with deterministic lifecycle cleanup.");
				return;
			}
			if (local.SemanticType.ObjectType.IsManaged) {
				Error(statement.Span, $"using on managed ref class '{local.SemanticType.ObjectType.Key}' requires an explicit close/dispose contract until managed lifecycle finalization is implemented.");
				return;
			}
			if (_deferScopes.Count == 0) {
				Error(statement.Span, "using requires a lexical block scope.");
				return;
			}

			local.OwnedByUsing = true;
			var cleanupStatement = new UsingCleanupStatementSyntax(local.Name, statement.Span);
			var cleanup = new BlockStatementSyntax(new StatementSyntax[] { cleanupStatement }, statement.Span);
			_deferScopes.Peek().Add(cleanup);
		}

		private void CompileUsingCleanup(UsingCleanupStatementSyntax statement) {
			var local = FindLocal(statement.Name);
			if (local is null) {
				Error(statement.Span, $"Internal using cleanup could not resolve local '{statement.Name}'.");
				return;
			}

			var name = new NameExpressionSyntax(local.Name, statement.Span);
			CompileDelete(new DeleteStatementSyntax(name, statement.Span), isUsingCleanup: true);
		}

		private void CompileVariable(VariableDeclarationStatementSyntax variable) {
			var scope = _scopes.Peek();
			if (scope.ContainsKey(variable.Name)) {
				Error(variable.Span, $"Local '{variable.Name}' is already declared in this scope.");
				return;
			}

			ResolvedType? explicitType = null;
			if (variable.Type is not null)
				explicitType = _compilation.ResolveSemanticType(_symbol.FilePath, variable.Type, allowVoid: false,
					_symbol.TypeSubstitutions);

			ExpressionValue? initializer = null;
			if (variable.Initializer is not null) {
				initializer = CompileExpression(
					variable.Initializer,
					explicitType?.LowType,
					explicitType?.Union,
					explicitType?.Key,
					explicitType);
				if (initializer.Value.OwnedByUsing)
					Error(variable.Initializer.Span,
						"A resource owned by using cannot be copied into another local because that would create an independently deletable alias.");
			}

			var semanticType = explicitType ?? initializer?.SemanticType;
			if (semanticType is null || semanticType.LowType == CyberLowType.Void) {
				Error(variable.Span, $"Cannot infer a value type for local '{variable.Name}'.");
				return;
			}

			if ((variable.BindingKind is SyntaxKind.LetKeyword or SyntaxKind.ConstKeyword) && initializer is null) {
				Error(variable.Span, $"{variable.BindingKind.ToString().Replace("Keyword", string.Empty)} local '{variable.Name}' requires an initializer.");
				return;
			}

			if (semanticType.IsReference) {
				if (initializer is null) {
					Error(variable.Span, $"Reference local '{variable.Name}' must be initialized.");
					return;
				}
				if (!initializer.Value.SemanticType.IsReference || semanticType.ElementType is null ||
					initializer.Value.SemanticType.ElementType is null
					|| !string.Equals(semanticType.ElementType.Key, initializer.Value.SemanticType.ElementType.Key, StringComparison.Ordinal)) {
					Error(variable.Span, $"Reference local '{variable.Name}' expects {semanticType.Key}; initialize it with '&value' of the same element type.");
					return;
				}
				var element = semanticType.ElementType;
				scope.Add(variable.Name, new LocalSymbol(variable.Name, element, initializer.Value.ValueId,
					mutable: !semanticType.IsReadonlyReference, addressId: initializer.Value.ValueId,
					readonlyAlias: semanticType.IsReadonlyReference,
					borrowsLocalStorage: initializer.Value.BorrowsLocalStorage));
				RegisterDebugValue(initializer.Value.ValueId, variable.Name, semanticType.Key,
					CyberLowDebugValueKind.Local, variable.Span);
				return;
			}

			var valueId = Allocate(semanticType.LowType);
			if (initializer is not null) {
				RequireCompatible(variable.Span, semanticType, initializer.Value);
				Emit(CyberLowInstruction.Move(valueId, initializer.Value.ValueId));
			}

			scope.Add(variable.Name, CreateLocal(
				variable.Name,
				semanticType,
				valueId,
				variable.BindingKind == SyntaxKind.VarKeyword,
				definitelyAssigned: initializer is not null,
				borrowsLocalStorage: initializer?.BorrowsLocalStorage ?? false));
			RegisterLocalDebugValue(scope[variable.Name], CyberLowDebugValueKind.Local, variable.Span);
			if (variable.Initializer is not null)
				SetIntegerRangeFromExpression(variable.Name, semanticType.LowType, variable.Initializer);
		}

		private ExpressionValue CompileTypeOf(TypeOfExpressionSyntax expression) {
			var type = _compilation.ResolveSemanticType(_symbol.FilePath, expression.Type, allowVoid: true,
				_symbol.TypeSubstitutions);
			if (type is null)
				return EmitConstant(CyberLowValue.U64(0));

			// Compile-time reflection IDs use the same FNV-1a ABI as LumineReflectionRegistry.
			// This keeps typeof(T) valid even for projects configured with string = null.
			const ulong offset = 14695981039346656037UL;
			const ulong prime = 1099511628211UL;
			var hash = offset;
			foreach (var b in Encoding.UTF8.GetBytes(type.Key)) {
				hash ^= b;
				hash *= prime;
			}
			if (hash == 0) hash = 1UL;
			var constant = EmitConstant(CyberLowValue.U64(hash));
			return new ExpressionValue(constant.ValueId, CyberLowType.U64, "TypeInfo");
		}

		private ExpressionValue CompileTupleExpression(TupleExpressionSyntax tuple) {
			if (tuple.Elements.Count == 0) {
				Error(tuple.Span, "An empty tuple has no runtime value in Low IR.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var values = tuple.Elements.Select(element => CompileExpression(element)).ToArray();
			if (values.Any(value => value.Type == CyberLowType.Void))
				Error(tuple.Span, "Tuple elements cannot have type void.");
			if (values.Any(value => value.OwnedByUsing))
				Error(tuple.Span, "A resource owned by using cannot be captured in a tuple because that would create an alias outside deterministic ownership.");

			var size = EmitConstant(CyberLowValue.Usize(checked((ulong)(values.Length * 8))));
			var pointer = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.Alloc(pointer, size.ValueId));
			for (var i = 0; i < values.Length; i++)
				StoreAt(pointer, checked(i * 8), values[i]);

			var elementTypes = values.Select(value => value.SemanticType).ToArray();
			var key = $"({string.Join(",", elementTypes.Select(type => type.Key))})";
			return new ExpressionValue(pointer, CyberLowType.Ptr, key, TupleElements: elementTypes);
		}

		private void CompileDestructuringVariable(DestructuringVariableDeclarationStatementSyntax variable) {
			var value = CompileExpression(variable.Initializer);
			if (value.OwnedByUsing)
				Error(variable.Initializer.Span,
					"A resource owned by using cannot be destructured/copied into another binding.");
			BindDestructuringPattern(variable.Pattern, value, variable.BindingKind == SyntaxKind.VarKeyword);
		}

		private void BindDestructuringPattern(MatchPatternSyntax pattern, ExpressionValue value, bool mutable) {
			switch (pattern) {
				case WildcardMatchPatternSyntax:
					return;

				case BindingMatchPatternSyntax binding:
				{
					var scope = _scopes.Peek();
					if (scope.ContainsKey(binding.Name)) {
						Error(binding.Span, $"Local '{binding.Name}' is already declared in this scope.");
						return;
					}
					var storage = Allocate(value.Type);
					Emit(CyberLowInstruction.Move(storage, value.ValueId));
					scope.Add(binding.Name, CreateLocal(binding.Name, value.SemanticType, storage, mutable));
					RegisterLocalDebugValue(scope[binding.Name], CyberLowDebugValueKind.Local, binding.Span);
					return;
				}

				case TupleMatchPatternSyntax tuple:
				{
					var elements = value.TupleElements ?? value.SemanticType.TupleElements;
					if (elements is null) {
						Error(tuple.Span, $"Tuple destructuring requires a tuple value, got '{value.TypeKey ?? value.Type.ToString()}'.");
						return;
					}
					if (tuple.Elements.Count != elements.Count) {
						Error(tuple.Span, $"Tuple destructuring expects {elements.Count} element(s), pattern has {tuple.Elements.Count}.");
						return;
					}
					for (var i = 0; i < tuple.Elements.Count; i++) {
						var elementType = elements[i];
						var loaded = LoadAt(value.ValueId, checked(i * 8), elementType.LowType, elementType.Key,
							elementType.Union);
						loaded = FromResolvedType(loaded.ValueId, elementType, loaded.BorrowsLocalStorage,
							loaded.OwnedByUsing);
						BindDestructuringPattern(tuple.Elements[i], loaded, mutable);
					}
					return;
				}

				case EnumVariantMatchPatternSyntax enumPattern:
				{
					if (value.Union is null) {
						Error(enumPattern.Span, "Enum destructuring requires a union enum value.");
						return;
					}
					var variant = value.Union.FindVariant(enumPattern.Variant);
					if (variant is null) {
						Error(enumPattern.Span, $"Union '{value.Union.Key}' has no variant '{enumPattern.Variant}'.");
						return;
					}
					if (enumPattern.Bindings.Count != variant.Fields.Length)
						Error(enumPattern.Span, $"Variant '{variant.Name}' carries {variant.Fields.Length} field(s), pattern binds {enumPattern.Bindings.Count}.");
					var tag = LoadAt(value.ValueId, 0, CyberLowType.U32, "u32");
					var expectedTag = EmitConstant(CyberLowValue.U32(variant.Tag));
					var matches = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, matches, tag.ValueId, expectedTag.ValueId));
					var branch = Emit(CyberLowInstruction.Branch(matches, 0, 0));
					var okPc = _code.Count;
					var count = Math.Min(enumPattern.Bindings.Count, variant.Fields.Length);
					for (var i = 0; i < count; i++) {
						if (enumPattern.Bindings[i] == "_") continue;
						var field = variant.Fields[i];
						var loaded = LoadAt(value.ValueId, UnionPayloadOffset(i), field.Type.LowType, field.Type.Key,
							field.Type.Union);
						BindDestructuringPattern(new BindingMatchPatternSyntax(enumPattern.Bindings[i],
							enumPattern.Span), loaded, mutable);
					}
					var jump = Emit(CyberLowInstruction.Jump(0));
					var failPc = _code.Count;
					Emit(CyberLowInstruction.Trap(_compilation.AddTrapString($"Destructuring expected '.{variant.Name}'.")));
					var join = EmitJoinPoint();
					Patch(branch, CyberLowInstruction.Branch(matches, okPc, failPc));
					Patch(jump, CyberLowInstruction.Jump(join));
					return;
				}

				default:
					Error(pattern.Span, $"Pattern {pattern.GetType().Name} is not valid for variable destructuring.");
					return;
			}
		}

		private void CompileReturn(ReturnStatementSyntax statement) {
			if (_inFinally) {
				Error(statement.Span, "return from finally is not allowed; cleanup blocks cannot replace the enclosing control-flow result.");
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString("return from finally is not allowed.")));
				return;
			}

			ValidateOutParametersAssigned(statement.Span);

			if (_symbol.BodyReturnType == CyberLowType.Void) {
				if (statement.Expression is not null)
					Error(statement.Span, $"Void function '{_symbol.Name}' cannot return a value.");

				EmitDeferredCleanupsToDepth(0);
				EmitActiveFinalizers();

				if (_symbol.IsAsync) {
					var task = EmitCompletedTask(ExpressionValue.Void, _symbol.LogicalReturnType);
					Emit(CyberLowInstruction.Return(task.ValueId));
				} else if (_symbol.MayThrow) {
					var success = CreateEffectResult(success: true, ExpressionValue.Void, error: null);
					Emit(CyberLowInstruction.Return(success.ValueId));
				} else {
					Emit(CyberLowInstruction.Return());
				}
				_sawReturn = true;
				return;
			}

			if (statement.Expression is null) {
				Error(statement.Span, $"Function '{_symbol.Name}' must return {_symbol.LogicalReturnType.Key}.");
				return;
			}

			var value = CompileExpression(
				statement.Expression,
				_symbol.LogicalReturnType.LowType,
				_symbol.LogicalReturnType.Union,
				_symbol.LogicalReturnType.Key,
				_symbol.LogicalReturnType);
			RequireCompatible(statement.Span, _symbol.LogicalReturnType, value);
			if (value.OwnedByUsing)
				Error(statement.Span, "A resource owned by using cannot escape through return; transfer ownership before entering the using scope or use an explicit non-owning API.");
			if (value.BorrowsLocalStorage)
				Error(statement.Span, "A checked reference to local storage cannot escape through return.");
			EmitDeferredCleanupsToDepth(0);
			EmitActiveFinalizers();

			if (_symbol.IsAsync) {
				var task = EmitCompletedTask(value, _symbol.LogicalReturnType);
				Emit(CyberLowInstruction.Return(task.ValueId));
			} else if (_symbol.MayThrow) {
				var success = CreateEffectResult(success: true, value, error: null);
				Emit(CyberLowInstruction.Return(success.ValueId));
			} else {
				Emit(CyberLowInstruction.Return(value.ValueId));
			}
			_sawReturn = true;
		}

		private void CompileThrow(ThrowStatementSyntax statement) {
			if (_inFinally) {
				Error(statement.Span, "throw from finally is reserved until cleanup-control-flow lowering is completed.");
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString("throw from finally is not lowered yet.")));
				return;
			}

			// Do not force every local throw to the function's declared `throws E`.
			// A function may locally catch another error type. We only provide an
			// expected type when a contextual variant (.Missing/.Err(...)) needs
			// disambiguation; RouteKnownError validates the escaping effect later.
			var expected = ResolveContextualThrowType(statement.Expression);
			var error = CompileExpression(
				statement.Expression,
				expected?.LowType,
				expected?.Union,
				expected?.Key);

			RouteKnownError(error, statement.Span);
		}

		private ResolvedType? ResolveContextualThrowType(ExpressionSyntax expression) {
			if (expression is ParenthesizedExpressionSyntax parenthesized)
				return ResolveContextualThrowType(parenthesized.Expression);

			var variantName = expression switch {
				ContextualNameExpressionSyntax contextual => contextual.Name,
				CallExpressionSyntax { Target: ContextualNameExpressionSyntax contextual } => contextual.Name,
				_ => null
			};
			if (variantName is null)
				return null;

			var candidates = new List<ResolvedType>();
			foreach (var context in _tries) {
				if (!context.CatchesEnabled) continue;
				foreach (var target in context.Catches) {
					if (target.Type.Union?.FindVariant(variantName) is not null
						&& candidates.All(c => !string.Equals(c.Key, target.Type.Key, StringComparison.Ordinal)))
						candidates.Add(target.Type);
				}
			}

			if (_symbol.DeclaredErrorType?.Union?.FindVariant(variantName) is not null
				&& candidates.All(c => !string.Equals(c.Key, _symbol.DeclaredErrorType.Key, StringComparison.Ordinal)))
				candidates.Add(_symbol.DeclaredErrorType);

			if (candidates.Count == 1)
				return candidates[0];

			if (candidates.Count > 1)
				Error(expression.Span,
					$"Contextual thrown variant '.{variantName}' is ambiguous between error types: {string.Join(", ", candidates.Select(c => c.Key))}.");

			return null;
		}

		private void CompileTry(TryStatementSyntax statement) {
			var catches = new List<CatchTarget>();
			foreach (var clause in statement.Catches) {
				var type = _compilation.ResolveSemanticType(_symbol.FilePath, clause.Type, allowVoid: false, _symbol.TypeSubstitutions);
				if (type is null) continue;
				if (catches.Any(c => string.Equals(c.Type.Key, type.Key, StringComparison.Ordinal)))
					Error(clause.Span, $"Duplicate catch type '{type.Key}'.");
				catches.Add(new CatchTarget {
					Clause = clause,
					Type = type,
					ErrorValueId = Allocate(type.LowType)
				});
			}

			var context = new TryContext {
				Catches = catches.ToArray(),
				Finally = statement.Finally,
				DeferDepth = _deferScopes.Count,
				CatchesEnabled = true
			};
			_tries.Push(context);

			CompileBlock(statement.Body);
			var normalExit = Emit(CyberLowInstruction.Jump(0));

			context.CatchesEnabled = false;
			var catchExits = new List<int>();
			foreach (var target in context.Catches) {
				var catchPc = _code.Count;
				foreach (var jump in target.Jumps)
					Patch(jump, CyberLowInstruction.Jump(catchPc));

				_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
				_scopes.Peek()[target.Clause.Name] = CreateLocal(
					target.Clause.Name,
					target.Type,
					target.ErrorValueId,
					mutable: false);
				RegisterLocalDebugValue(_scopes.Peek()[target.Clause.Name], CyberLowDebugValueKind.Catch, target.Clause.Span);
				CompileBlock(target.Clause.Body, createScope: false);
				_scopes.Pop();
				catchExits.Add(Emit(CyberLowInstruction.Jump(0)));
			}

			_tries.Pop();
			var finalPc = _code.Count;
			if (statement.Finally is not null)
				CompileFinallyBody(statement.Finally);
			var joinPc = EmitJoinPoint();

			var exitTarget = statement.Finally is null ? joinPc : finalPc;
			Patch(normalExit, CyberLowInstruction.Jump(exitTarget));
			foreach (var jump in catchExits)
				Patch(jump, CyberLowInstruction.Jump(exitTarget));
		}

		private void CompileMatch(MatchStatementSyntax statement) {
			var subject = CompileExpression(statement.Expression);
			ExpressionValue? unionTag = subject.Union is null
				? null
				: LoadAt(subject.ValueId, 0, CyberLowType.U32, "u32");

			var endJumps = new List<int>();
			var coveredVariants = new HashSet<string>(StringComparer.Ordinal);
			var wildcardSeen = false;
			var boolTrueSeen = false;
			var boolFalseSeen = false;

			foreach (var arm in statement.Arms) {
				if (wildcardSeen) {
					Error(arm.Span, "match arm is unreachable after an unguarded wildcard pattern.");
					continue;
				}

				_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
				var condition = CompileMatchPatternCondition(arm.Pattern, subject, unionTag, bindNames: true);
				var patternBranch = Emit(CyberLowInstruction.Branch(condition.ValueId, 0, 0));

				var guardPc = _code.Count;
				int? guardBranch = null;
				if (arm.Guard is not null) {
					var guard = CompileExpression(arm.Guard, CyberLowType.Bool);
					RequireSameType(arm.Guard.Span, CyberLowType.Bool, guard.Type);
					guardBranch = Emit(CyberLowInstruction.Branch(guard.ValueId, 0, 0));
				}

				var bodyPc = _code.Count;
				CompileStatement(arm.Body);
				endJumps.Add(Emit(CyberLowInstruction.Jump(0)));
				_scopes.Pop();

				var nextPc = _code.Count;
				Patch(patternBranch, CyberLowInstruction.Branch(condition.ValueId, guardPc, nextPc));
				if (guardBranch is int guardIndex) {
					var guardValueId = _code[guardIndex].A;
					Patch(guardIndex, CyberLowInstruction.Branch(guardValueId, bodyPc, nextPc));
				}

				if (arm.Guard is null) {
					RecordPatternCoverage(arm.Pattern, coveredVariants, ref wildcardSeen, ref boolTrueSeen, ref boolFalseSeen);
				}
			}

			if (!wildcardSeen) {
				if (subject.Union is { } union) {
					var missing = union.Variants.Where(v => !coveredVariants.Contains(v.Name)).Select(v => v.Name).ToArray();
					if (missing.Length != 0)
						Error(statement.Span, $"Non-exhaustive match for '{union.Key}'. Missing: {string.Join(", ", missing)}.");
				}
				else if (subject.Type == CyberLowType.Bool) {
					if (!boolTrueSeen || !boolFalseSeen)
						Error(statement.Span, "Non-exhaustive bool match. Cover both true and false, or add '_'.");
				}
				else {
					Error(statement.Span, $"Non-exhaustive match for '{subject.TypeKey ?? subject.Type.ToString()}'. Add an unguarded '_' arm.");
				}

				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(
					$"No match arm accepted value of type '{subject.TypeKey ?? subject.Type.ToString()}'.")));
			}

			var join = EmitJoinPoint();
			foreach (var jump in endJumps)
				Patch(jump, CyberLowInstruction.Jump(join));
		}

		private ExpressionValue CompileMatchPatternCondition(
			MatchPatternSyntax pattern,
			ExpressionValue subject,
			ExpressionValue? unionTag,
			bool bindNames) {
			switch (pattern) {
				case WildcardMatchPatternSyntax:
					return EmitConstant(CyberLowValue.Bool(true));

				case BindingMatchPatternSyntax binding:
					if (bindNames) {
						var scope = _scopes.Peek();
						if (scope.ContainsKey(binding.Name))
							Error(binding.Span, $"Pattern binding '{binding.Name}' is declared more than once.");
						else {
							scope.Add(binding.Name, CreateLocal(binding.Name, subject.SemanticType, subject.ValueId, mutable: false));
							RegisterLocalDebugValue(scope[binding.Name], CyberLowDebugValueKind.Pattern, binding.Span);
						}
					}
					return EmitConstant(CyberLowValue.Bool(true));

				case EnumVariantMatchPatternSyntax enumPattern:
				{
					if (subject.Union is null || unionTag is null) {
						Error(enumPattern.Span, $"Enum variant pattern '.{enumPattern.Variant}' requires a union enum subject.");
						return EmitConstant(CyberLowValue.Bool(false));
					}

					var variant = subject.Union.FindVariant(enumPattern.Variant);
					if (variant is null) {
						Error(enumPattern.Span, $"Union '{subject.Union.Key}' has no variant '{enumPattern.Variant}'.");
						return EmitConstant(CyberLowValue.Bool(false));
					}

					if (enumPattern.Bindings.Count != variant.Fields.Length)
						Error(enumPattern.Span, $"Variant '{variant.Name}' carries {variant.Fields.Length} field(s), pattern binds {enumPattern.Bindings.Count}.");

					if (bindNames) {
						var count = Math.Min(enumPattern.Bindings.Count, variant.Fields.Length);
						for (var i = 0; i < count; i++) {
							var name = enumPattern.Bindings[i];
							if (name == "_") continue;
							var field = variant.Fields[i];
							var loaded = LoadAt(subject.ValueId, UnionPayloadOffset(i), field.Type.LowType, field.Type.Key, field.Type.Union);
							if (_scopes.Peek().ContainsKey(name))
								Error(enumPattern.Span, $"Pattern binding '{name}' is declared more than once.");
							else {
								_scopes.Peek().Add(name, CreateLocal(name, field.Type, loaded.ValueId, mutable: false));
								RegisterLocalDebugValue(_scopes.Peek()[name], CyberLowDebugValueKind.Pattern, enumPattern.Span);
							}
						}
					}

					var expectedTag = EmitConstant(CyberLowValue.U32(variant.Tag));
					var matches = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, matches, unionTag.Value.ValueId, expectedTag.ValueId));
					return new ExpressionValue(matches, CyberLowType.Bool, "bool");
				}

				case LiteralMatchPatternSyntax literalPattern:
				{
					if (subject.Union is not null) {
						Error(literalPattern.Span, "Literal patterns cannot be applied directly to a union enum; match a variant first.");
						return EmitConstant(CyberLowValue.Bool(false));
					}
					var literal = CompileExpression(literalPattern.Literal, subject.Type, expectedTypeKey: subject.TypeKey);
					RequireSameType(literalPattern.Span, subject.Type, literal.Type);
					var matches = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, matches, subject.ValueId, literal.ValueId));
					return new ExpressionValue(matches, CyberLowType.Bool, "bool");
				}

				case RangeMatchPatternSyntax range:
				{
					if (!IsNumeric(subject.Type)) {
						Error(range.Span, $"Range pattern requires a numeric subject, got {subject.TypeKey ?? subject.Type.ToString()}.");
						return EmitConstant(CyberLowValue.Bool(false));
					}
					var start = CompileExpression(range.Start, subject.Type);
					var end = CompileExpression(range.End, subject.Type);
					RequireSameType(range.Span, subject.Type, start.Type);
					RequireSameType(range.Span, subject.Type, end.Type);
					var ge = Allocate(CyberLowType.Bool);
					var upper = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpGe, ge, subject.ValueId, start.ValueId));
					Emit(CyberLowInstruction.Binary(range.Inclusive ? CyberLowOp.CmpLe : CyberLowOp.CmpLt, upper, subject.ValueId, end.ValueId));
					return CompileBooleanAnd(ge, upper);
				}

				case OrMatchPatternSyntax orPattern:
				{
					if (orPattern.Alternatives.Count == 0)
						return EmitConstant(CyberLowValue.Bool(false));
					// Binding alternatives must expose an identical binding set to be sound.
					var bindingSets = orPattern.Alternatives.Select(GetPatternBindings).ToArray();
					if (bindingSets.Skip(1).Any(set => !set.SetEquals(bindingSets[0]))) {
						Error(orPattern.Span, "All alternatives of an or-pattern must bind the same names.");
						bindNames = false;
					}
					ExpressionValue? accumulated = null;
					foreach (var alternative in orPattern.Alternatives) {
						var current = CompileMatchPatternCondition(alternative, subject, unionTag, bindNames && accumulated is null);
						accumulated = accumulated is null ? current : CompileBooleanOr(accumulated.Value.ValueId, current.ValueId);
					}
					return accumulated ?? EmitConstant(CyberLowValue.Bool(false));
				}

				case TupleMatchPatternSyntax tuple:
				{
					var elementTypes = subject.TupleElements ?? subject.SemanticType.TupleElements;
					if (elementTypes is null) {
						Error(tuple.Span, $"Tuple pattern requires a tuple subject, got '{subject.TypeKey ?? subject.Type.ToString()}'.");
						return EmitConstant(CyberLowValue.Bool(false));
					}
					if (tuple.Elements.Count != elementTypes.Count) {
						Error(tuple.Span, $"Tuple pattern expects {elementTypes.Count} element(s), got {tuple.Elements.Count}.");
						return EmitConstant(CyberLowValue.Bool(false));
					}

					ExpressionValue? accumulated = null;
					for (var i = 0; i < tuple.Elements.Count; i++) {
						var elementType = elementTypes[i];
						var loaded = LoadAt(subject.ValueId, checked(i * 8), elementType.LowType, elementType.Key, elementType.Union);
						loaded = FromResolvedType(loaded.ValueId, elementType, loaded.BorrowsLocalStorage, loaded.OwnedByUsing);
						ExpressionValue? elementTag = elementType.Union is null
							? null
							: LoadAt(loaded.ValueId, 0, CyberLowType.U32, "u32");
						var current = CompileMatchPatternCondition(tuple.Elements[i], loaded, elementTag, bindNames);
						accumulated = accumulated is null ? current : CompileBooleanAnd(accumulated.Value.ValueId, current.ValueId);
					}
					return accumulated ?? EmitConstant(CyberLowValue.Bool(true));
				}

				default:
					Error(pattern.Span, $"Unsupported match pattern {pattern.GetType().Name}.");
					return EmitConstant(CyberLowValue.Bool(false));
			}
		}

		private ExpressionValue CompileBooleanAnd(int left, int right) {
			var result = Allocate(CyberLowType.Bool);
			var branch = Emit(CyberLowInstruction.Branch(left, 0, 0));
			var truePc = _code.Count;
			Emit(CyberLowInstruction.Move(result, right));
			var jump = Emit(CyberLowInstruction.Jump(0));
			var falsePc = _code.Count;
			var falseValue = EmitConstant(CyberLowValue.Bool(false));
			Emit(CyberLowInstruction.Move(result, falseValue.ValueId));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(left, truePc, falsePc));
			Patch(jump, CyberLowInstruction.Jump(join));
			return new ExpressionValue(result, CyberLowType.Bool, "bool");
		}

		private ExpressionValue CompileBooleanOr(int left, int right) {
			var result = Allocate(CyberLowType.Bool);
			var branch = Emit(CyberLowInstruction.Branch(left, 0, 0));
			var truePc = _code.Count;
			var trueValue = EmitConstant(CyberLowValue.Bool(true));
			Emit(CyberLowInstruction.Move(result, trueValue.ValueId));
			var jump = Emit(CyberLowInstruction.Jump(0));
			var falsePc = _code.Count;
			Emit(CyberLowInstruction.Move(result, right));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(left, truePc, falsePc));
			Patch(jump, CyberLowInstruction.Jump(join));
			return new ExpressionValue(result, CyberLowType.Bool, "bool");
		}

		private static HashSet<string> GetPatternBindings(MatchPatternSyntax pattern) {
			var result = new HashSet<string>(StringComparer.Ordinal);
			void Visit(MatchPatternSyntax current) {
				switch (current) {
					case BindingMatchPatternSyntax binding when binding.Name != "_":
						result.Add(binding.Name);
						break;
					case EnumVariantMatchPatternSyntax variant:
						foreach (var binding in variant.Bindings)
							if (binding != "_") result.Add(binding);
						break;
					case TupleMatchPatternSyntax tuple:
						foreach (var element in tuple.Elements) Visit(element);
						break;
					case OrMatchPatternSyntax orPattern:
						foreach (var alternative in orPattern.Alternatives) Visit(alternative);
						break;
				}
			}
			Visit(pattern);
			return result;
		}

		private static void RecordPatternCoverage(
			MatchPatternSyntax pattern,
			HashSet<string> variants,
			ref bool wildcard,
			ref bool boolTrue,
			ref bool boolFalse) {
			switch (pattern) {
				case WildcardMatchPatternSyntax:
				case BindingMatchPatternSyntax:
					wildcard = true;
					break;
				case EnumVariantMatchPatternSyntax variant:
					variants.Add(variant.Variant);
					break;
				case LiteralMatchPatternSyntax { Literal: LiteralExpressionSyntax { Value: bool value } }:
					if (value) boolTrue = true; else boolFalse = true;
					break;
				case OrMatchPatternSyntax orPattern:
					foreach (var alternative in orPattern.Alternatives)
						RecordPatternCoverage(alternative, variants, ref wildcard, ref boolTrue, ref boolFalse);
					break;
			}
		}

		private ExpressionValue CompileMatchExpression(
			MatchExpressionSyntax expression,
			CyberLowType? expectedType,
			UnionSpecialization? expectedUnion,
			string? expectedTypeKey,
			ResolvedType? expectedSemanticType) {
			var subject = CompileExpression(expression.Expression);
			ExpressionValue? unionTag = subject.Union is null
				? null
				: LoadAt(subject.ValueId, 0, CyberLowType.U32, "u32");

			var endJumps = new List<int>();
			var coveredVariants = new HashSet<string>(StringComparer.Ordinal);
			var wildcardSeen = false;
			var boolTrueSeen = false;
			var boolFalseSeen = false;
			int resultId = -1;
			ResolvedType? resultType = null;

			foreach (var arm in expression.Arms) {
				if (wildcardSeen) {
					Error(arm.Span, "match expression arm is unreachable after an unguarded wildcard pattern.");
					continue;
				}

				_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
				var condition = CompileMatchPatternCondition(arm.Pattern, subject, unionTag, bindNames: true);
				var patternBranch = Emit(CyberLowInstruction.Branch(condition.ValueId, 0, 0));
				var guardPc = _code.Count;
				int? guardBranch = null;
				if (arm.Guard is not null) {
					var guard = CompileExpression(arm.Guard, CyberLowType.Bool);
					RequireSameType(arm.Guard.Span, CyberLowType.Bool, guard.Type);
					guardBranch = Emit(CyberLowInstruction.Branch(guard.ValueId, 0, 0));
				}

				var bodyPc = _code.Count;
				var armValue = CompileExpression(
					arm.Value,
					resultType?.LowType ?? expectedType,
					resultType?.Union ?? expectedUnion,
					resultType?.Key ?? expectedTypeKey,
					resultType ?? expectedSemanticType);
				if (armValue.Type == CyberLowType.Void) {
					Error(arm.Value.Span, "A match expression arm cannot produce void.");
				}
				else if (resultType is null) {
					resultType = expectedSemanticType ?? armValue.SemanticType;
					if (expectedType is not null && expectedType.Value != armValue.Type)
						RequireSameType(arm.Value.Span, expectedType.Value, armValue.Type);
					resultId = Allocate(resultType.LowType);
					Emit(CyberLowInstruction.Move(resultId, armValue.ValueId));
				}
				else {
					RequireCompatible(arm.Value.Span, resultType, armValue);
					Emit(CyberLowInstruction.Move(resultId, armValue.ValueId));
				}
				endJumps.Add(Emit(CyberLowInstruction.Jump(0)));
				_scopes.Pop();

				var nextPc = _code.Count;
				Patch(patternBranch, CyberLowInstruction.Branch(condition.ValueId, guardPc, nextPc));
				if (guardBranch is int guardIndex) {
					var guardValueId = _code[guardIndex].A;
					Patch(guardIndex, CyberLowInstruction.Branch(guardValueId, bodyPc, nextPc));
				}

				if (arm.Guard is null)
					RecordPatternCoverage(arm.Pattern, coveredVariants, ref wildcardSeen, ref boolTrueSeen, ref boolFalseSeen);
			}

			if (resultType is null || resultId < 0) {
				Error(expression.Span, "match expression must contain at least one value-producing arm.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			if (!wildcardSeen) {
				if (subject.Union is { } union) {
					var missing = union.Variants.Where(v => !coveredVariants.Contains(v.Name)).Select(v => v.Name).ToArray();
					if (missing.Length != 0)
						Error(expression.Span, $"Non-exhaustive match expression for '{union.Key}'. Missing: {string.Join(", ", missing)}.");
				}
				else if (subject.Type == CyberLowType.Bool) {
					if (!boolTrueSeen || !boolFalseSeen)
						Error(expression.Span, "Non-exhaustive bool match expression. Cover true and false, or add '_'.");
				}
				else {
					Error(expression.Span, $"Non-exhaustive match expression for '{subject.TypeKey ?? subject.Type.ToString()}'. Add an unguarded '_' arm.");
				}
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(
					$"No match expression arm accepted value of type '{subject.TypeKey ?? subject.Type.ToString()}'.")));
			}

			var join = EmitJoinPoint();
			foreach (var jump in endJumps)
				Patch(jump, CyberLowInstruction.Jump(join));

			return FromResolvedType(resultId, resultType);
		}

		private void CompileFinallyBody(BlockStatementSyntax body) {
			var previous = _inFinally;
			_inFinally = true;
			CompileBlock(body);
			_inFinally = previous;
		}

		private void EmitActiveFinalizers() {
			if (_inFinally) return;
			foreach (var context in _tries)
				if (context.Finally is not null)
					CompileFinallyBody(context.Finally);
		}

		private void EmitFinalizersBefore(TryContext target) {
			if (_inFinally) return;
			foreach (var context in _tries) {
				if (ReferenceEquals(context, target)) break;
				if (context.Finally is not null)
					CompileFinallyBody(context.Finally);
			}
		}

		private void RouteKnownError(ExpressionValue error, TextSpan span) {
			foreach (var context in _tries) {
				if (!context.CatchesEnabled) continue;
				var target = context.Catches.FirstOrDefault(c =>
					string.Equals(c.Type.Key, error.TypeKey ?? error.SemanticType.Key, StringComparison.Ordinal));
				if (target is null) continue;

				EmitDeferredCleanupsToDepth(context.DeferDepth);
				EmitFinalizersBefore(context);
				RequireCompatible(span, target.Type, error);
				Emit(CyberLowInstruction.Move(target.ErrorValueId, error.ValueId));
				target.Jumps.Add(Emit(CyberLowInstruction.Jump(0)));
				return;
			}

			if (!_symbol.MayThrow) {
				Error(span, "Unhandled throw in a non-throwing function. Add throws E/throwable or catch the error.");
				EmitDeferredCleanupsToDepth(0);
				EmitConstructorRollback(span);
				EmitActiveFinalizers();
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString("Unhandled Cyber error.")));
				return;
			}

			if (_symbol.DeclaredErrorType is not null &&
				!string.Equals(_symbol.DeclaredErrorType.Key, error.TypeKey ?? error.SemanticType.Key, StringComparison.Ordinal)) {
				Error(span, $"Function '{_symbol.Name}' declares throws {_symbol.DeclaredErrorType.Key}, but throws {error.TypeKey ?? error.SemanticType.Key}.");
			}

			EmitDeferredCleanupsToDepth(0);
			EmitConstructorRollback(span);
			EmitActiveFinalizers();
			var result = CreateEffectResult(success: false, ExpressionValue.Void, error);
			Emit(CyberLowInstruction.Return(result.ValueId));
			_sawReturn = true;
		}

		private readonly record struct LocalFlowState(bool DefinitelyAssigned, bool Moved, bool BorrowsLocalStorage);
		private readonly record struct IntegerFlowRange(BigInteger Min, BigInteger Max);
		private readonly record struct IntegerRangeConstraint(BigInteger? Min, BigInteger? Max);

		private Dictionary<LocalSymbol, LocalFlowState> CaptureLocalFlowState() {
			var state = new Dictionary<LocalSymbol, LocalFlowState>();
			foreach (var scope in _scopes) {
				foreach (var local in scope.Values) {
					state[local] = new LocalFlowState(
						local.DefinitelyAssigned,
						local.Moved,
						local.BorrowsLocalStorage);
				}
			}
			return state;
		}

		private static void RestoreLocalFlowState(IReadOnlyDictionary<LocalSymbol, LocalFlowState> state) {
			foreach (var pair in state) {
				pair.Key.DefinitelyAssigned = pair.Value.DefinitelyAssigned;
				pair.Key.Moved = pair.Value.Moved;
				pair.Key.BorrowsLocalStorage = pair.Value.BorrowsLocalStorage;
			}
		}

		private static bool StatementDefinitelyTerminates(StatementSyntax statement) => statement switch {
			ReturnStatementSyntax or ThrowStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax => true,
			BlockStatementSyntax block when block.Statements.Count != 0 => StatementDefinitelyTerminates(block.Statements[^1]),
			IfStatementSyntax conditional when conditional.Else is not null =>
				StatementDefinitelyTerminates(conditional.Then) && StatementDefinitelyTerminates(conditional.Else),
			_ => false
		};

		private static void MergeLocalFlowState(
			IReadOnlyDictionary<LocalSymbol, LocalFlowState> entry,
			IReadOnlyDictionary<LocalSymbol, LocalFlowState> thenState,
			bool thenTerminates,
			IReadOnlyDictionary<LocalSymbol, LocalFlowState> elseState,
			bool elseTerminates) {
			foreach (var pair in entry) {
				var local = pair.Key;
				var before = pair.Value;
				var afterThen = thenState.TryGetValue(local, out var thenValue) ? thenValue : before;
				var afterElse = elseState.TryGetValue(local, out var elseValue) ? elseValue : before;

				LocalFlowState merged;
				if (thenTerminates && elseTerminates) {
					// There is no continuing control-flow path. Restore the entry state so
					// diagnostics in subsequently parsed unreachable code do not inherit an
					// arbitrary branch's ownership state.
					merged = before;
				}
				else if (thenTerminates) {
					merged = afterElse;
				}
				else if (elseTerminates) {
					merged = afterThen;
				}
				else {
					// A value is definitely assigned only when every continuing path assigns it.
					// Conversely, if any continuing path consumed/deleted a value, later use is
					// conservatively rejected until it is assigned again.
					merged = new LocalFlowState(
						afterThen.DefinitelyAssigned && afterElse.DefinitelyAssigned,
						afterThen.Moved || afterElse.Moved,
						afterThen.BorrowsLocalStorage || afterElse.BorrowsLocalStorage);
				}

				local.DefinitelyAssigned = merged.DefinitelyAssigned;
				local.Moved = merged.Moved;
				local.BorrowsLocalStorage = merged.BorrowsLocalStorage;
			}
		}

		private void CompileIf(IfStatementSyntax statement) {
			var condition = CompileExpression(statement.Condition, CyberLowType.Bool);
			RequireSameType(statement.Condition.Span, CyberLowType.Bool, condition.Type);
			var branch = Emit(CyberLowInstruction.Branch(condition.ValueId, 0, 0));

			// Nullability is path-sensitive. In addition to narrowing inside each branch, keep
			// the facts from the only continuing branch after a guard clause such as:
			//
			//     if (handle == null) { return; }
			//     use(handle); // handle is non-null here
			//
			// Compound short-circuit guards are supported conservatively as well. For example
			// `if (status != Ok || handle == null) return;` proves handle != null afterwards.
			var entryFlow = CaptureLocalFlowState();
			var entryNonNull = new HashSet<string>(_flowNonNull, StringComparer.Ordinal);
			var entryIntegerRanges = new Dictionary<string, IntegerFlowRange>(_flowIntegerRanges, StringComparer.Ordinal);
			var thenGuaranteedNonNull = GetGuaranteedNonNullNames(statement.Condition, whenTrue: true);
			var elseGuaranteedNonNull = GetGuaranteedNonNullNames(statement.Condition, whenTrue: false);
			var thenIntegerConstraints = GetGuaranteedIntegerRanges(statement.Condition, whenTrue: true);
			var elseIntegerConstraints = GetGuaranteedIntegerRanges(statement.Condition, whenTrue: false);

			var truePc = _code.Count;
			_flowNonNull.Clear();
			_flowNonNull.UnionWith(entryNonNull);
			_flowNonNull.UnionWith(thenGuaranteedNonNull);
			RestoreIntegerRanges(entryIntegerRanges);
			ApplyIntegerRangeConstraints(thenIntegerConstraints);
			CompileStatement(statement.Then);
			var thenFlow = CaptureLocalFlowState();
			var thenNonNull = new HashSet<string>(_flowNonNull, StringComparer.Ordinal);
			var thenIntegerRanges = new Dictionary<string, IntegerFlowRange>(_flowIntegerRanges, StringComparer.Ordinal);
			var thenTerminates = StatementDefinitelyTerminates(statement.Then);
			var skipElse = Emit(CyberLowInstruction.Jump(0));

			// The else branch starts from the state at the condition, not from mutations made
			// while compiling the then branch. This is essential for delete/move/null analysis.
			RestoreLocalFlowState(entryFlow);
			_flowNonNull.Clear();
			_flowNonNull.UnionWith(entryNonNull);
			_flowNonNull.UnionWith(elseGuaranteedNonNull);
			RestoreIntegerRanges(entryIntegerRanges);
			ApplyIntegerRangeConstraints(elseIntegerConstraints);

			var falsePc = _code.Count;
			if (statement.Else is not null)
				CompileStatement(statement.Else);
			var elseFlow = CaptureLocalFlowState();
			var elseNonNull = new HashSet<string>(_flowNonNull, StringComparer.Ordinal);
			var elseIntegerRanges = new Dictionary<string, IntegerFlowRange>(_flowIntegerRanges, StringComparer.Ordinal);
			var elseTerminates = statement.Else is not null && StatementDefinitelyTerminates(statement.Else);

			MergeLocalFlowState(entryFlow, thenFlow, thenTerminates, elseFlow, elseTerminates);
			MergeIntegerRanges(entryIntegerRanges, thenIntegerRanges, thenTerminates, elseIntegerRanges, elseTerminates);

			// Keep only facts that hold on every control-flow path that can continue past the if.
			_flowNonNull.Clear();
			if (thenTerminates && elseTerminates) {
				_flowNonNull.UnionWith(entryNonNull);
			}
			else if (thenTerminates) {
				_flowNonNull.UnionWith(elseNonNull);
			}
			else if (elseTerminates) {
				_flowNonNull.UnionWith(thenNonNull);
			}
			else {
				thenNonNull.IntersectWith(elseNonNull);
				_flowNonNull.UnionWith(thenNonNull);
			}

			var joinPc = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition.ValueId, truePc, falsePc));
			Patch(skipElse, CyberLowInstruction.Jump(joinPc));
		}



		private void SetIntegerRangeFromExpression(string name, CyberLowType type, ExpressionSyntax expression) {
			if (_addressTakenNames.Contains(name) || !IsInteger(type) || !TryInferIntegerExpressionRange(expression, type, out var range)) {
				_flowIntegerRanges.Remove(name);
				return;
			}
			var full = IntegerRange(type);
			var min = BigInteger.Max(full.Min, range.Min);
			var max = BigInteger.Min(full.Max, range.Max);
			if (min <= max) _flowIntegerRanges[name] = new IntegerFlowRange(min, max);
			else _flowIntegerRanges.Remove(name);
		}

		private bool TryInferIntegerExpressionRange(ExpressionSyntax expression, CyberLowType type, out IntegerFlowRange range) {
			if (expression is ParenthesizedExpressionSyntax parenthesized)
				return TryInferIntegerExpressionRange(parenthesized.Expression, type, out range);
			if (TryGetIntegerLiteralValue(expression, out var literal)) {
				range = new IntegerFlowRange(literal, literal);
				return true;
			}
			if (expression is NameExpressionSyntax name && _flowIntegerRanges.TryGetValue(name.Name, out range))
				return true;

			if (expression is BinaryExpressionSyntax binary && TryGetIntegerLiteralValue(binary.Right, out var rhs) && rhs >= BigInteger.Zero) {
				if (binary.OperatorKind == SyntaxKind.PercentToken && rhs > BigInteger.Zero) {
					if (TryInferIntegerExpressionRange(binary.Left, type, out var left) && left.Min >= BigInteger.Zero)
						range = new IntegerFlowRange(BigInteger.Zero, BigInteger.Min(left.Max, rhs - BigInteger.One));
					else if (!IsSignedInteger(type))
						range = new IntegerFlowRange(BigInteger.Zero, rhs - BigInteger.One);
					else
						range = new IntegerFlowRange(-(rhs - BigInteger.One), rhs - BigInteger.One);
					return true;
				}
				if (binary.OperatorKind == SyntaxKind.AmpersandToken) {
					range = new IntegerFlowRange(BigInteger.Zero, rhs);
					return true;
				}
			}

			range = default;
			return false;
		}

		private void RestoreIntegerRanges(IReadOnlyDictionary<string, IntegerFlowRange> state) {
			_flowIntegerRanges.Clear();
			foreach (var pair in state)
				_flowIntegerRanges[pair.Key] = pair.Value;
		}

		private void ApplyIntegerRangeConstraints(IReadOnlyDictionary<string, IntegerRangeConstraint> constraints) {
			foreach (var pair in constraints) {
				var local = FindLocal(pair.Key);
				if (local is null || _addressTakenNames.Contains(pair.Key) || !IsInteger(local.Type)) continue;
				var full = IntegerRange(local.Type);
				var current = _flowIntegerRanges.TryGetValue(pair.Key, out var existing)
					? existing
					: new IntegerFlowRange(full.Min, full.Max);
				var min = pair.Value.Min is { } lower && lower > current.Min ? lower : current.Min;
				var max = pair.Value.Max is { } upper && upper < current.Max ? upper : current.Max;
				if (min <= max)
					_flowIntegerRanges[pair.Key] = new IntegerFlowRange(min, max);
			}
		}

		private void MergeIntegerRanges(
			IReadOnlyDictionary<string, IntegerFlowRange> entry,
			IReadOnlyDictionary<string, IntegerFlowRange> thenState,
			bool thenTerminates,
			IReadOnlyDictionary<string, IntegerFlowRange> elseState,
			bool elseTerminates) {
			if (thenTerminates && elseTerminates) {
				RestoreIntegerRanges(entry);
				return;
			}
			if (thenTerminates) {
				RestoreIntegerRanges(elseState);
				return;
			}
			if (elseTerminates) {
				RestoreIntegerRanges(thenState);
				return;
			}

			_flowIntegerRanges.Clear();
			foreach (var pair in thenState) {
				if (!elseState.TryGetValue(pair.Key, out var other)) continue;
				_flowIntegerRanges[pair.Key] = new IntegerFlowRange(
					BigInteger.Min(pair.Value.Min, other.Min),
					BigInteger.Max(pair.Value.Max, other.Max));
			}
		}

		private static Dictionary<string, IntegerRangeConstraint> GetGuaranteedIntegerRanges(ExpressionSyntax condition, bool whenTrue) {
			if (condition is ParenthesizedExpressionSyntax parenthesized)
				return GetGuaranteedIntegerRanges(parenthesized.Expression, whenTrue);

			if (condition is BinaryExpressionSyntax logical) {
				if (logical.OperatorKind == SyntaxKind.AmpersandAmpersandToken && whenTrue)
					return IntersectIntegerConstraints(
						GetGuaranteedIntegerRanges(logical.Left, true),
						GetGuaranteedIntegerRanges(logical.Right, true));
				if (logical.OperatorKind == SyntaxKind.PipePipeToken && !whenTrue)
					return IntersectIntegerConstraints(
						GetGuaranteedIntegerRanges(logical.Left, false),
						GetGuaranteedIntegerRanges(logical.Right, false));
			}

			if (TryGetIntegerComparisonConstraint(condition, whenTrue, out var name, out var constraint))
				return new Dictionary<string, IntegerRangeConstraint>(StringComparer.Ordinal) { [name] = constraint };
			return new Dictionary<string, IntegerRangeConstraint>(StringComparer.Ordinal);
		}

		private static Dictionary<string, IntegerRangeConstraint> IntersectIntegerConstraints(
			IReadOnlyDictionary<string, IntegerRangeConstraint> left,
			IReadOnlyDictionary<string, IntegerRangeConstraint> right) {
			var result = new Dictionary<string, IntegerRangeConstraint>(StringComparer.Ordinal);
			foreach (var pair in left) result[pair.Key] = pair.Value;
			foreach (var pair in right) {
				if (!result.TryGetValue(pair.Key, out var current)) {
					result[pair.Key] = pair.Value;
					continue;
				}
				BigInteger? min = current.Min;
				if (pair.Value.Min is { } rightMin && (min is null || rightMin > min.Value)) min = rightMin;
				BigInteger? max = current.Max;
				if (pair.Value.Max is { } rightMax && (max is null || rightMax < max.Value)) max = rightMax;
				result[pair.Key] = new IntegerRangeConstraint(min, max);
			}
			return result;
		}

		private static bool TryGetIntegerComparisonConstraint(
			ExpressionSyntax expression,
			bool whenTrue,
			out string name,
			out IntegerRangeConstraint constraint) {
			name = string.Empty;
			constraint = default;
			if (expression is not BinaryExpressionSyntax binary) return false;
			if (binary.OperatorKind is not (SyntaxKind.LessToken or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken or SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken))
				return false;

			SyntaxKind op;
			BigInteger constant;
			if (binary.Left is NameExpressionSyntax leftName && TryGetIntegerLiteralValue(binary.Right, out constant)) {
				name = leftName.Name;
				op = binary.OperatorKind;
			}
			else if (binary.Right is NameExpressionSyntax rightName && TryGetIntegerLiteralValue(binary.Left, out constant)) {
				name = rightName.Name;
				op = ReverseComparison(binary.OperatorKind);
			}
			else {
				return false;
			}

			if (!whenTrue) op = NegateComparison(op);
			constraint = op switch {
				SyntaxKind.LessToken => new IntegerRangeConstraint(null, constant - BigInteger.One),
				SyntaxKind.LessEqualsToken => new IntegerRangeConstraint(null, constant),
				SyntaxKind.GreaterToken => new IntegerRangeConstraint(constant + BigInteger.One, null),
				SyntaxKind.GreaterEqualsToken => new IntegerRangeConstraint(constant, null),
				SyntaxKind.EqualsEqualsToken => new IntegerRangeConstraint(constant, constant),
				_ => default
			};
			return op != SyntaxKind.BangEqualsToken;
		}

		private static SyntaxKind ReverseComparison(SyntaxKind op) => op switch {
			SyntaxKind.LessToken => SyntaxKind.GreaterToken,
			SyntaxKind.LessEqualsToken => SyntaxKind.GreaterEqualsToken,
			SyntaxKind.GreaterToken => SyntaxKind.LessToken,
			SyntaxKind.GreaterEqualsToken => SyntaxKind.LessEqualsToken,
			_ => op
		};

		private static SyntaxKind NegateComparison(SyntaxKind op) => op switch {
			SyntaxKind.LessToken => SyntaxKind.GreaterEqualsToken,
			SyntaxKind.LessEqualsToken => SyntaxKind.GreaterToken,
			SyntaxKind.GreaterToken => SyntaxKind.LessEqualsToken,
			SyntaxKind.GreaterEqualsToken => SyntaxKind.LessToken,
			SyntaxKind.EqualsEqualsToken => SyntaxKind.BangEqualsToken,
			SyntaxKind.BangEqualsToken => SyntaxKind.EqualsEqualsToken,
			_ => op
		};

		private static bool TryGetIntegerLiteralValue(ExpressionSyntax expression, out BigInteger value) {
			if (expression is ParenthesizedExpressionSyntax parenthesized)
				return TryGetIntegerLiteralValue(parenthesized.Expression, out value);
			if (expression is LiteralExpressionSyntax { Value: ulong raw }) {
				value = new BigInteger(raw);
				return true;
			}
			if (expression is UnaryExpressionSyntax { OperatorKind: SyntaxKind.MinusToken, Operand: LiteralExpressionSyntax { Value: ulong magnitude } }) {
				value = -new BigInteger(magnitude);
				return true;
			}
			value = default;
			return false;
		}

		private static HashSet<string> GetGuaranteedNonNullNames(ExpressionSyntax condition, bool whenTrue) {
			if (condition is ParenthesizedExpressionSyntax parenthesized)
				return GetGuaranteedNonNullNames(parenthesized.Expression, whenTrue);

			if (TryGetNullNarrowing(condition, out var name, out var nonNullInThen)) {
				if (name is not null && nonNullInThen == whenTrue)
					return new HashSet<string>(StringComparer.Ordinal) { name };
				return new HashSet<string>(StringComparer.Ordinal);
			}

			if (condition is not BinaryExpressionSyntax binary)
				return new HashSet<string>(StringComparer.Ordinal);

			if (binary.OperatorKind == SyntaxKind.AmpersandAmpersandToken) {
				var leftTrue = GetGuaranteedNonNullNames(binary.Left, whenTrue: true);
				var leftFalse = GetGuaranteedNonNullNames(binary.Left, whenTrue: false);
				var rightTrue = GetGuaranteedNonNullNames(binary.Right, whenTrue: true);
				var rightFalse = GetGuaranteedNonNullNames(binary.Right, whenTrue: false);

				if (whenTrue) {
					leftTrue.UnionWith(rightTrue);
					return leftTrue;
				}

				// A && B is false via either A=false, or A=true and B=false.
				leftTrue.UnionWith(rightFalse);
				leftFalse.IntersectWith(leftTrue);
				return leftFalse;
			}

			if (binary.OperatorKind == SyntaxKind.PipePipeToken) {
				var leftTrue = GetGuaranteedNonNullNames(binary.Left, whenTrue: true);
				var leftFalse = GetGuaranteedNonNullNames(binary.Left, whenTrue: false);
				var rightTrue = GetGuaranteedNonNullNames(binary.Right, whenTrue: true);
				var rightFalse = GetGuaranteedNonNullNames(binary.Right, whenTrue: false);

				if (!whenTrue) {
					leftFalse.UnionWith(rightFalse);
					return leftFalse;
				}

				// A || B is true via either A=true, or A=false and B=true.
				leftFalse.UnionWith(rightTrue);
				leftTrue.IntersectWith(leftFalse);
				return leftTrue;
			}

			return new HashSet<string>(StringComparer.Ordinal);
		}

		private static bool TryGetNullNarrowing(ExpressionSyntax condition, out string? name, out bool nonNullInThen) {
			name = null;
			nonNullInThen = false;
			if (condition is not BinaryExpressionSyntax binary || binary.OperatorKind is not (SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken))
				return false;

			if (binary.Left is NameExpressionSyntax leftName && binary.Right is LiteralExpressionSyntax { Value: null })
				name = leftName.Name;
			else if (binary.Right is NameExpressionSyntax rightName && binary.Left is LiteralExpressionSyntax { Value: null })
				name = rightName.Name;
			else
				return false;

			nonNullInThen = binary.OperatorKind == SyntaxKind.BangEqualsToken;
			return true;
		}

		private void CompileWhile(WhileStatementSyntax statement) {
			var conditionPc = _code.Count;
			var condition = CompileExpression(statement.Condition, CyberLowType.Bool);
			RequireSameType(statement.Condition.Span, CyberLowType.Bool, condition.Type);
			var branch = Emit(CyberLowInstruction.Branch(condition.ValueId, 0, 0));
			var bodyPc = _code.Count;

			var loop = new LoopContext { ContinueTarget = conditionPc, DeferDepth = _deferScopes.Count, TryDepth = _tries.Count };
			_loops.Push(loop);
			CompileStatement(statement.Body);
			_loops.Pop();
			Emit(CyberLowInstruction.Jump(conditionPc));

			var joinPc = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition.ValueId, bodyPc, joinPc));
			foreach (var jump in loop.BreakJumps)
				Patch(jump, CyberLowInstruction.Jump(joinPc));
		}

		private void CompileDoWhile(DoWhileStatementSyntax statement) {
			var bodyPc = _code.Count;
			var loop = new LoopContext { DeferDepth = _deferScopes.Count, TryDepth = _tries.Count };
			_loops.Push(loop);
			CompileStatement(statement.Body);

			var conditionPc = _code.Count;
			loop.ContinueTarget = conditionPc;
			PatchPendingContinues(loop);

			var condition = CompileExpression(statement.Condition, CyberLowType.Bool);
			RequireSameType(statement.Condition.Span, CyberLowType.Bool, condition.Type);
			var branch = Emit(CyberLowInstruction.Branch(condition.ValueId, bodyPc, 0));
			_loops.Pop();

			var joinPc = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition.ValueId, bodyPc, joinPc));
			foreach (var jump in loop.BreakJumps)
				Patch(jump, CyberLowInstruction.Jump(joinPc));
		}

		private void CompileFor(ForStatementSyntax statement) {
			_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
			if (statement.Initializer is not null)
				CompileStatement(statement.Initializer);

			var conditionPc = _code.Count;
			ExpressionValue condition;
			if (statement.Condition is null) {
				condition = EmitConstant(CyberLowValue.Bool(true));
			}
			else {
				condition = CompileExpression(statement.Condition, CyberLowType.Bool);
				RequireSameType(statement.Condition.Span, CyberLowType.Bool, condition.Type);
			}

			var branch = Emit(CyberLowInstruction.Branch(condition.ValueId, 0, 0));
			var bodyPc = _code.Count;
			var loop = new LoopContext { DeferDepth = _deferScopes.Count, TryDepth = _tries.Count };
			_loops.Push(loop);
			CompileStatement(statement.Body);

			var iteratorPc = _code.Count;
			loop.ContinueTarget = iteratorPc;
			PatchPendingContinues(loop);
			if (statement.Iterator is not null)
				CompileExpression(statement.Iterator);
			Emit(CyberLowInstruction.Jump(conditionPc));
			_loops.Pop();

			var joinPc = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition.ValueId, bodyPc, joinPc));
			foreach (var jump in loop.BreakJumps)
				Patch(jump, CyberLowInstruction.Jump(joinPc));
			_scopes.Pop();
		}

		private void CompileForEach(ForEachStatementSyntax statement) {
			if (statement.Iterable is not BinaryExpressionSyntax range ||
				range.OperatorKind is not (SyntaxKind.DotDotToken or SyntaxKind.DotDotEqualsToken)) {
				var collection = CompileExpression(statement.Iterable);
				if (_compilation._project.Language.Arrays == CyberArraySugarMode.Custom
					&& IsIndexableCollectionKey(collection.TypeKey) && collection.ObjectType is not null) {
					CompileBoundArrayForEach(statement, collection);
					return;
				}
				if (_compilation._project.Language.UsesPointerArrays && IsIndexableCollectionKey(collection.TypeKey)) {
					Error(statement.Iterable.Span, "foreach over pointer-backed T[] requires a length/iterator binding. In freestanding mode use an indexed for-loop with an explicit count, or configure a source-owned array type.");
					return;
				}
				Error(statement.Iterable.Span, $"for-in requires an integer range or a source-owned array type that exposes Length and oper []; got '{collection.TypeKey ?? collection.Type.ToString()}'.");
				return;
			}

			_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
			var start = CompileExpression(range.Left);
			var end = CompileExpression(range.Right, start.Type);
			RequireSameType(range.Span, start.Type, end.Type);
			if (!IsInteger(start.Type)) {
				Error(range.Span, $"Range iteration requires integer bounds, got {start.Type}.");
				_scopes.Pop();
				return;
			}

			// Evaluate both range bounds exactly once before entering the loop.
			var endSnapshotId = Allocate(end.Type);
			Emit(CyberLowInstruction.Move(endSnapshotId, end.ValueId));

			var indexId = Allocate(start.Type);
			Emit(CyberLowInstruction.Move(indexId, start.ValueId));
			var mutable = statement.BindingKind == SyntaxKind.VarKeyword;
			var indexLocal = CreateLocal(statement.VariableName, start.SemanticType, indexId, mutable);
			_scopes.Peek().Add(statement.VariableName, indexLocal);
			RegisterLocalDebugValue(indexLocal, CyberLowDebugValueKind.Local, statement.Span);

			var conditionPc = _code.Count;
			var conditionId = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(
				range.OperatorKind == SyntaxKind.DotDotEqualsToken ? CyberLowOp.CmpLe : CyberLowOp.CmpLt,
				conditionId, ReadLocalStorage(indexLocal), endSnapshotId));
			var branch = Emit(CyberLowInstruction.Branch(conditionId, 0, 0));
			var bodyPc = _code.Count;

			var loop = new LoopContext { DeferDepth = _deferScopes.Count, TryDepth = _tries.Count };
			_loops.Push(loop);
			CompileStatement(statement.Body);

			var iteratorPc = _code.Count;
			loop.ContinueTarget = iteratorPc;
			PatchPendingContinues(loop);

			// Inclusive ranges must not increment past the maximum representable value.
			// After the body has processed the end value, exit before index + 1 can overflow.
			var inclusiveEndBranch = -1;
			var atInclusiveEnd = -1;
			if (range.OperatorKind == SyntaxKind.DotDotEqualsToken) {
				atInclusiveEnd = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, atInclusiveEnd, ReadLocalStorage(indexLocal), endSnapshotId));
				inclusiveEndBranch = Emit(CyberLowInstruction.Branch(atInclusiveEnd, 0, 0));
			}

			var incrementPc = _code.Count;
			var one = EmitIntegerOne(start.Type);
			var updated = Allocate(start.Type);
			Emit(CyberLowInstruction.Binary(CyberLowOp.Add, updated, ReadLocalStorage(indexLocal), one.ValueId));
			WriteLocalStorage(indexLocal, updated);
			Emit(CyberLowInstruction.Jump(conditionPc));
			_loops.Pop();

			var joinPc = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(conditionId, bodyPc, joinPc));
			if (inclusiveEndBranch >= 0)
				Patch(inclusiveEndBranch, CyberLowInstruction.Branch(atInclusiveEnd, joinPc, incrementPc));
			foreach (var jump in loop.BreakJumps)
				Patch(jump, CyberLowInstruction.Jump(joinPc));
			_scopes.Pop();
		}

		private void CompileBoundArrayForEach(ForEachStatementSyntax statement, ExpressionValue collection) {
			var objectType = collection.ObjectType!;
			var element = collection.ElementType;
			if (element is null) {
				Error(statement.Iterable.Span, $"Bound array type '{objectType.Key}' has no element type metadata.");
				return;
			}
			var lengthGetter = _compilation.FindPropertyGetter(objectType, "Length") ?? _compilation.FindPropertyGetter(objectType, "length");
			var indexer = _compilation.FindInstanceMethod(objectType, "$op_index");
			if (lengthGetter is null || indexer is null) {
				Error(statement.Iterable.Span, $"Custom T[] binding '{objectType.Key}' must expose Length and oper [](usize) -> T& for foreach sugar.");
				return;
			}

			_scopes.Push(new Dictionary<string, LocalSymbol>(StringComparer.Ordinal));
			var scope = _scopes.Peek();
			var aggregateElement = element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } ? element.CAbiType : null;
			var itemStorage = Allocate(element.LowType);
			if (aggregateElement is not null) {
				_compilation.BuildCAbiTypeLayout(aggregateElement);
				var itemBytes = EmitConstant(CyberLowValue.Usize((ulong)Math.Max(1, aggregateElement.Size)));
				Emit(CyberLowInstruction.StackAlloc(itemStorage, itemBytes.ValueId));
			}
			var mutable = statement.BindingKind == SyntaxKind.VarKeyword;
			var itemLocal = CreateLocal(statement.VariableName, element, itemStorage, mutable, definitelyAssigned: aggregateElement is not null);
			scope.Add(statement.VariableName, itemLocal);
			RegisterLocalDebugValue(itemLocal, CyberLowDebugValueKind.Local, statement.Span);

			var indexId = Allocate(CyberLowType.Usize);
			var zero = EmitConstant(CyberLowValue.Usize(0));
			Emit(CyberLowInstruction.Move(indexId, zero.ValueId));
			var hiddenIndex = "__cyber_foreach_index$" + indexId.ToString(System.Globalization.CultureInfo.InvariantCulture);
			scope.Add(hiddenIndex, new LocalSymbol(hiddenIndex, new ResolvedType(CyberLowType.Usize, "usize"), indexId, true));

			var lengthValue = InvokePropertyAccessor(collection, lengthGetter, Array.Empty<ExpressionSyntax>(), statement.Iterable.Span);
			if (!IsInteger(lengthValue.Type)) {
				Error(statement.Iterable.Span, $"Custom array Length must be an integer, got '{lengthValue.TypeKey ?? lengthValue.Type.ToString()}'.");
				_scopes.Pop();
				return;
			}
			var length = ConvertToUsize(lengthValue);

			var conditionPc = _code.Count;
			var condition = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLt, condition, indexId, length.ValueId));
			var branch = Emit(CyberLowInstruction.Branch(condition, 0, 0));
			var bodyPc = _code.Count;

			var indexSyntax = new NameExpressionSyntax(hiddenIndex, statement.Iterable.Span);
			var reference = InvokeFunction(indexer, [indexSyntax], statement.Iterable.Span, collection);
			if (!reference.IsReference || reference.ElementType is null) {
				Error(statement.Iterable.Span, $"Custom array indexer '{objectType.Key}.oper []' must return T& or readonly T&.");
			}
			else if (aggregateElement is not null) {
				var itemBytes = EmitConstant(CyberLowValue.Usize((ulong)Math.Max(1, aggregateElement.Size)));
				Emit(CyberLowInstruction.MemCopy(itemStorage, reference.ValueId, itemBytes.ValueId));
				if (itemLocal.IsIndirect) WriteLocalStorage(itemLocal, itemStorage);
			}
			else {
				var loaded = Allocate(element.LowType);
				Emit(CyberLowInstruction.Load(loaded, reference.ValueId));
				WriteLocalStorage(itemLocal, loaded);
			}

			itemLocal.DefinitelyAssigned = true;
			var loop = new LoopContext { DeferDepth = _deferScopes.Count, TryDepth = _tries.Count };
			_loops.Push(loop);
			CompileStatement(statement.Body);
			var iteratorPc = _code.Count;
			loop.ContinueTarget = iteratorPc;
			PatchPendingContinues(loop);
			var one = EmitConstant(CyberLowValue.Usize(1));
			var updated = Allocate(CyberLowType.Usize);
			Emit(CyberLowInstruction.Binary(CyberLowOp.Add, updated, indexId, one.ValueId));
			Emit(CyberLowInstruction.Move(indexId, updated));
			Emit(CyberLowInstruction.Jump(conditionPc));
			_loops.Pop();

			var joinPc = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition, bodyPc, joinPc));
			foreach (var jump in loop.BreakJumps) Patch(jump, CyberLowInstruction.Jump(joinPc));
			_scopes.Pop();
		}

		private ExpressionValue EmitIntegerOne(CyberLowType type) => type switch {
			CyberLowType.I8 => EmitConstant(CyberLowValue.I8(1)),
			CyberLowType.I16 => EmitConstant(CyberLowValue.I16(1)),
			CyberLowType.I32 => EmitConstant(CyberLowValue.I32(1)),
			CyberLowType.I64 => EmitConstant(CyberLowValue.I64(1)),
			CyberLowType.U8 => EmitConstant(CyberLowValue.U8(1)),
			CyberLowType.U16 => EmitConstant(CyberLowValue.U16(1)),
			CyberLowType.U32 => EmitConstant(CyberLowValue.U32(1)),
			CyberLowType.U64 => EmitConstant(CyberLowValue.U64(1)),
			CyberLowType.Isize => EmitConstant(CyberLowValue.Isize(1)),
			CyberLowType.Usize => EmitConstant(CyberLowValue.Usize(1)),
			_ => throw new InvalidOperationException($"Cannot create range step for {type}.")
		};

		private void PatchPendingContinues(LoopContext loop) {
			if (loop.ContinueTarget < 0) return;
			foreach (var jump in loop.ContinueJumps)
				Patch(jump, CyberLowInstruction.Jump(loop.ContinueTarget));
			loop.ContinueJumps.Clear();
		}

		private void CompileLoop(LoopStatementSyntax statement) {
			var loopPc = _code.Count;
			var loop = new LoopContext { ContinueTarget = loopPc, DeferDepth = _deferScopes.Count, TryDepth = _tries.Count };
			_loops.Push(loop);
			CompileStatement(statement.Body);
			_loops.Pop();
			Emit(CyberLowInstruction.Jump(loopPc));

			var joinPc = EmitJoinPoint();
			foreach (var jump in loop.BreakJumps)
				Patch(jump, CyberLowInstruction.Jump(joinPc));
		}

		private void CompileBreak(BreakStatementSyntax statement) {
			if (_loops.Count == 0) {
				Error(statement.Span, "break can only be used inside a loop.");
				return;
			}
			var loop = _loops.Peek();
			EmitDeferredCleanupsToDepth(loop.DeferDepth);
			EmitFinalizersToTryDepth(loop.TryDepth);
			loop.BreakJumps.Add(Emit(CyberLowInstruction.Jump(0)));
		}

		private void CompileContinue(ContinueStatementSyntax statement) {
			if (_loops.Count == 0) {
				Error(statement.Span, "continue can only be used inside a loop.");
				return;
			}
			var loop = _loops.Peek();
			EmitDeferredCleanupsToDepth(loop.DeferDepth);
			EmitFinalizersToTryDepth(loop.TryDepth);
			if (loop.ContinueTarget >= 0)
				Emit(CyberLowInstruction.Jump(loop.ContinueTarget));
			else
				loop.ContinueJumps.Add(Emit(CyberLowInstruction.Jump(0)));
		}

		private ExpressionValue CompileExpression(
			ExpressionSyntax expression,
			CyberLowType? expectedType = null,
			UnionSpecialization? expectedUnion = null,
			string? expectedTypeKey = null,
			ResolvedType? expectedSemanticType = null) {
			switch (expression) {
				case InterpolatedStringExpressionSyntax interpolated:
					return CompileInterpolatedString(interpolated, expectedSemanticType);

				case OverflowModeExpressionSyntax overflowMode:
					return CompileOverflowModeExpression(overflowMode, expectedType,
						expectedUnion, expectedTypeKey, expectedSemanticType);

				case LiteralExpressionSyntax literal:
					if (literal.Value is null) {
						if (expectedSemanticType is not null && expectedSemanticType.LowType == CyberLowType.Ptr && !expectedSemanticType.IsNullable)
							Error(literal.Span, $"Cannot assign null to non-nullable type '{expectedSemanticType.Key}'. Add '?' to the type if null is intentional.");
						var value = EmitConstant(CyberLowValue.Ptr(0));
						return new ExpressionValue(value.ValueId, CyberLowType.Ptr, "null");
					}
					return CompileLiteral(literal, expectedType, expectedSemanticType);

				case CStringLiteralExpressionSyntax cString:
					return CompileCStringLiteral(cString.Value, cString.Span);

				case NameExpressionSyntax name:
					return CompileName(name, expectedSemanticType);

				case PassingArgumentExpressionSyntax passing:
					Error(passing.Span, $"'{passing.PassingMode.ToString().Replace("Keyword", string.Empty).ToLowerInvariant()}' is only valid on a function-call argument.");
					return CompileExpression(passing.Expression, expectedType, expectedUnion, expectedTypeKey, expectedSemanticType);

				case ContextualNameExpressionSyntax contextual:
					return CompileContextualVariant(contextual, expectedUnion, expectedTypeKey);

				case MemberAccessExpressionSyntax member:
					return CompileMemberAccess(member, expectedUnion, expectedTypeKey, expectedSemanticType);

				case ParenthesizedExpressionSyntax parenthesized:
					return CompileExpression(parenthesized.Expression, expectedType, expectedUnion, expectedTypeKey, expectedSemanticType);

				case UnaryExpressionSyntax unary:
					return CompileUnary(unary, expectedType, expectedSemanticType);

				case BinaryExpressionSyntax binary:
					return CompileBinary(binary, expectedType);

				case CastExpressionSyntax cast:
					return CompileCast(cast);

				case AssignmentExpressionSyntax assignment:
					return CompileAssignment(assignment);

				case CallExpressionSyntax call:
					return CompileCall(call, expectedUnion, expectedTypeKey, expectedSemanticType);

				case ConditionalExpressionSyntax conditional:
					return CompileConditional(conditional, expectedType, expectedUnion, expectedTypeKey);

				case PostfixExpressionSyntax postfix:
					return CompilePostfix(postfix);

				case NewExpressionSyntax @new:
					return CompileNew(@new);

				case IndexExpressionSyntax index:
					return CompileIndex(index);

				case TypeOfExpressionSyntax typeOf:
					return CompileTypeOf(typeOf);

				case TupleExpressionSyntax tuple:
					return CompileTupleExpression(tuple);

				case ArrayLiteralExpressionSyntax arrayLiteral:
					return CompileArrayLiteral(arrayLiteral, expectedSemanticType);

				case MatchExpressionSyntax match:
					return CompileMatchExpression(match, expectedType, expectedUnion, expectedTypeKey, expectedSemanticType);

				case ErrorExpressionSyntax error:
					Error(error.Span, error.Message);
					return EmitConstant(CyberLowValue.I32(0));

				default:
					Error(expression.Span, $"Expression {expression.GetType().Name} is parsed but not lowered by the base compiler.");
					return EmitConstant(CyberLowValue.I32(0));
			}
		}

		private ExpressionValue CompileLiteral(LiteralExpressionSyntax literal, CyberLowType? expectedType, ResolvedType? expectedSemanticType = null) {
			if (literal.Value is bool boolean)
				return EmitConstant(CyberLowValue.Bool(boolean));

			if (literal.Value is string text) {
				// A plain string literal can become a static C UTF-8 string when the
				// destination explicitly expects char8*/u8*/i8*. No runtime String
				// object, allocation or encoding conversion is introduced.
				if (expectedSemanticType is not null && IsCStringPointerType(expectedSemanticType))
					return CompileCStringLiteral(text, literal.Span);

				return CompileStringLiteral(text, literal.Span);
			}

			if (literal.Value is uint character && literal.Text.StartsWith('\'')) {
				var constant = EmitConstant(CyberLowValue.U32(character));
				return new ExpressionValue(constant.ValueId, CyberLowType.U32, "char");
			}

			try {
				var value = CreateNumericValue(literal, expectedType);
				return EmitConstant(value);
			}
			catch (Exception ex) when (ex is FormatException or OverflowException) {
				Error(literal.Span, $"Invalid numeric literal '{literal.Text}': {ex.Message}");
				return EmitConstant(CyberLowValue.I32(0));
			}
		}

		private ExpressionValue CompileCStringLiteral(string text, TextSpan span) {
			var char8 = new ResolvedType(CyberLowType.U8, "char8");
			if (!_compilation._project.Sandbox.AllowUnsafeMemory && _compilation.IsUserProjectSource(_symbol.FilePath)) {
				Error(span, $"C string literals expose a raw native pointer and are unavailable in sandbox profile '{_compilation._project.Sandbox.Profile}'. Use a typed SDK/string API instead.");
				var zero = EmitConstant(CyberLowValue.Ptr(0));
				return new ExpressionValue(zero.ValueId, CyberLowType.Ptr, "char8*", ElementType: char8);
			}

			if (text.Contains('\0')) {
				Error(span, "C string literal cannot contain an embedded NUL character; the native callee would observe a truncated string.");
				var zero = EmitConstant(CyberLowValue.Ptr(0));
				return new ExpressionValue(zero.ValueId, CyberLowType.Ptr, "char8*", ElementType: char8);
			}

			var literalIndex = _compilation.AddTrapString(text);
			var pointer = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.CStringLiteral(pointer, literalIndex));
			return new ExpressionValue(pointer, CyberLowType.Ptr, "char8*", ElementType: char8);
		}

		private static bool IsCStringPointerType(ResolvedType type) =>
			type.LowType == CyberLowType.Ptr
			&& type.FunctionPointer is null
			&& !type.IsReference
			&& type.ElementType is { Key: "char8" or "u8" or "i8" };

		private ExpressionValue CompileStringLiteral(string text, TextSpan span) {
			var language = _compilation._project.Language;
			if (language.UsesZeroTerminatedStrings) {
				var cString = CompileCStringLiteral(text, span);
				return cString with { TypeKey = "string" };
			}

			if (language.Strings == CyberStringSugarMode.Custom) {
				if (string.IsNullOrWhiteSpace(language.StringLiteralFactory)) {
					Error(span, "Custom string sugar requires language.strings.literalFactory(data,length). The compiler never constructs a custom string ABI itself.");
					return EmitConstant(CyberLowValue.Ptr(0));
				}
				var literal = new CStringLiteralExpressionSyntax(text, "c\"<language-binding>\"", span);
				var utf8Length = (ulong)System.Text.Encoding.UTF8.GetByteCount(text);
				var length = new LiteralExpressionSyntax(utf8Length, utf8Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "usize", span);
				var call = new CallExpressionSyntax(new NameExpressionSyntax(language.StringLiteralFactory!, span), [literal, length], span);
				var value = CompileCall(call, expectedUnion: null, expectedTypeKey: null, expectedSemanticType: null);
				return value with { TypeKey = "string" };
			}

			var definition = _compilation._project.StringDefinition;
			if (definition.Mode == CyberStringMode.None || definition.TypeName is null) {
				Error(span, "String literal is unavailable because project setting string = null.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}
			if (definition.Mode == CyberStringMode.Custom) {
				Error(span, $"String literal construction for custom string type '{definition.TypeName}' requires language.strings.literalFactory.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			if (definition.Mode == CyberStringMode.Ascii && text.Any(ch => ch > 0x7f)) {
				Error(span, "ASCII string contains a non-ASCII character. Choose utf8/utf16/utf32 or a custom string implementation.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			// Keep literals as a first-class Low IR operation. The old lowering
			// expanded every source literal into two heap allocations plus one
			// pointer-add/store pair per code unit. Apart from producing very
			// large LLVM IR, native literals had no matching deterministic free.
			// Backends now own the representation: LLVM uses pooled immutable
			// globals while Lumine materializes the standard String ABI lazily.
			var literalIndex = _compilation.AddTrapString(text);
			var objectPointer = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.StringLiteral(objectPointer, literalIndex));
			return new ExpressionValue(objectPointer, CyberLowType.Ptr, "string");
		}

		private ExpressionValue CompileInterpolatedString(InterpolatedStringExpressionSyntax interpolated, ResolvedType? expectedSemanticType) {
			if (expectedSemanticType is not null && IsCStringPointerType(expectedSemanticType)) {
				Error(interpolated.Span, "Interpolated/runtime strings cannot be implicitly converted to a C string pointer. Use c\"...\" or an explicit runtime CString adapter.");
				var zero = EmitConstant(CyberLowValue.Ptr(0));
				return new ExpressionValue(zero.ValueId, CyberLowType.Ptr, expectedSemanticType.Key, ElementType: expectedSemanticType.ElementType);
			}

			var pieces = new List<ExpressionValue>();
			foreach (var part in interpolated.Parts) {
				switch (part) {
					case InterpolatedStringTextPartSyntax text when text.Text.Length != 0:
						pieces.Add(CompileStringLiteral(text.Text, text.Span));
						break;
					case InterpolatedStringExpressionPartSyntax expressionPart:
					{
						var value = CompileExpression(expressionPart.Expression, CyberLowType.Ptr, expectedTypeKey: "string");
						if (!string.Equals(value.TypeKey, "string", StringComparison.Ordinal)) {
							Error(expressionPart.Span, $"Interpolation currently requires a string expression, got '{value.TypeKey ?? value.Type.ToString()}'. Explicitly convert the value to string before interpolation.");
							break;
						}
						pieces.Add(value);
						break;
					}
				}
			}
			if (pieces.Count == 0) return CompileStringLiteral(string.Empty, interpolated.Span);
			if (pieces.Count == 1) return pieces[0];
			return CompileStringConcatManyStack(pieces, interpolated.Span);
		}

		private CyberLowValue CreateNumericValue(LiteralExpressionSyntax literal, CyberLowType? expectedType) {
			if (literal.Value is double floating) {
				var type = NumericSuffixType(literal.Text) ?? (expectedType is CyberLowType.F32 or CyberLowType.F64 ? expectedType.Value : CyberLowType.F64);
				if (!double.IsFinite(floating) || (type == CyberLowType.F32 && !float.IsFinite((float)floating)))
					throw new OverflowException($"floating literal '{literal.Text}' exceeds the range of {type}");
				return type switch {
					CyberLowType.F32 => CyberLowValue.F32((float)floating),
					CyberLowType.F64 => CyberLowValue.F64(floating),
					_ => throw new FormatException($"floating literal cannot initialize {type}")
				};
			}

			if (literal.Value is not ulong integer)
				throw new FormatException("unsupported numeric token value");

			var explicitType = NumericSuffixType(literal.Text);
			// Contextually type only unsuffixed integer literals; existing typed values
			// and explicit suffixes never receive an implicit numeric conversion.
			var target = explicitType ?? (IsNumeric(expectedType) ? expectedType!.Value : DefaultIntegerLiteralType(integer));
			return target switch {
				CyberLowType.F32 => CyberLowValue.F32((float)integer),
				CyberLowType.F64 => CyberLowValue.F64((double)integer),
				CyberLowType.I8 => CyberLowValue.I8(checked((sbyte)integer)),
				CyberLowType.I16 => CyberLowValue.I16(checked((short)integer)),
				CyberLowType.I32 => CyberLowValue.I32(checked((int)integer)),
				CyberLowType.I64 => CyberLowValue.I64(checked((long)integer)),
				CyberLowType.U8 => CyberLowValue.U8(checked((byte)integer)),
				CyberLowType.U16 => CyberLowValue.U16(checked((ushort)integer)),
				CyberLowType.U32 => CyberLowValue.U32(checked((uint)integer)),
				CyberLowType.U64 => CyberLowValue.U64(integer),
				CyberLowType.Isize => _compilation.TargetPointerSizeBytes() == 4
					? CyberLowValue.Isize(checked((int)integer))
					: CyberLowValue.Isize(checked((long)integer)),
				CyberLowType.Usize => integer <= _compilation.MaximumUsizeValue
					? CyberLowValue.Usize(integer)
					: throw new OverflowException($"usize literal {integer} does not fit the target pointer width."),
				_ => throw new FormatException($"integer literal cannot initialize {target}")
			};
		}

		private static CyberLowType? NumericSuffixType(string text) {
			var lower = text.ToLowerInvariant();
			// Hexadecimal 'f' belongs to the digits (0xff), never to the f32 suffix.
			var nonDecimal = lower.StartsWith("0x", StringComparison.Ordinal)
				|| lower.StartsWith("0b", StringComparison.Ordinal)
				|| lower.StartsWith("0o", StringComparison.Ordinal);
			foreach (var (suffix, type) in NumericSuffixes) {
				if (nonDecimal && (type is CyberLowType.F32 or CyberLowType.F64)) continue;
				if (lower.EndsWith(suffix, StringComparison.Ordinal)) return type;
			}
			return null;
		}

		private static readonly (string Suffix, CyberLowType Type)[] NumericSuffixes =
		[
			("isize", CyberLowType.Isize), ("usize", CyberLowType.Usize),
			("i16", CyberLowType.I16), ("i32", CyberLowType.I32), ("i64", CyberLowType.I64), ("i8", CyberLowType.I8),
			("u16", CyberLowType.U16), ("u32", CyberLowType.U32), ("u64", CyberLowType.U64), ("u8", CyberLowType.U8),
			("f32", CyberLowType.F32), ("f64", CyberLowType.F64), ("f", CyberLowType.F32)
		];

		private ExpressionValue CompileRuntimeGlobalValue(RuntimeGlobalSymbol global) {
			var ptr = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.GlobalAddress(ptr, global.Index));
			if (global.StorageBytes > 0)
				return new ExpressionValue(ptr, CyberLowType.Ptr, global.Type.Key,
					ElementType: global.Type.ElementType, IsReadonlyReference: !global.Mutable,
					CAbiType: global.Type.CAbiType);
			return LoadAt(ptr, 0, global.Type.LowType, global.Type.Key, global.Type.Union, global.Type);
		}

		private ExpressionValue AssignRuntimeGlobal(RuntimeGlobalSymbol global, AssignmentExpressionSyntax assignment) {
			if (global.StorageBytes > 0) {
				Error(assignment.Span, $"Whole-value assignment to aggregate global '{global.Name}' is not supported; write its fields or array elements.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}
			if (!global.Mutable)
				Error(assignment.Span, $"Global '{global.Name}' is immutable ('let').");
			var rhs = CompileExpression(assignment.Value, global.Type.LowType, global.Type.Union, global.Type.Key, global.Type);
			RequireCompatible(assignment.Value.Span, global.Type, rhs);
			if (rhs.BorrowsLocalStorage || rhs.OwnedByUsing)
				Error(assignment.Value.Span, $"Global '{global.Name}' cannot capture stack borrows or using-owned resources.");
			var ptr = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.GlobalAddress(ptr, global.Index));
			if (assignment.OperatorKind != SyntaxKind.EqualsToken) {
				var op = assignment.OperatorKind switch {
					SyntaxKind.PlusEqualsToken => CyberLowOp.Add,
					SyntaxKind.MinusEqualsToken => CyberLowOp.Sub,
					SyntaxKind.StarEqualsToken => CyberLowOp.Mul,
					SyntaxKind.SlashEqualsToken => CyberLowOp.Div,
					SyntaxKind.PercentEqualsToken => CyberLowOp.Rem,
					SyntaxKind.AmpersandEqualsToken => CyberLowOp.BitAnd,
					SyntaxKind.PipeEqualsToken => CyberLowOp.BitOr,
					SyntaxKind.CaretEqualsToken => CyberLowOp.BitXor,
					SyntaxKind.LessLessEqualsToken => CyberLowOp.Shl,
					SyntaxKind.GreaterGreaterEqualsToken => CyberLowOp.Shr,
					_ => (CyberLowOp?)null
				};
				if (op is null)
					Error(assignment.Span, $"Unsupported compound assignment on global '{global.Name}'.");
				else {
					var previous = LoadAt(ptr, 0, global.Type.LowType, global.Type.Key, global.Type.Union, global.Type);
					var result = Allocate(global.Type.LowType);
					GuardCheckedArithmetic(op.Value, previous.ValueId, rhs.ValueId, global.Type.LowType, assignment.Span);
					Emit(CyberLowInstruction.Binary(op.Value, result, previous.ValueId, rhs.ValueId));
					rhs = FromResolvedType(result, global.Type);
				}
			}
			if (global.Mutable)
				Emit(CyberLowInstruction.Store(ptr, rhs.ValueId));
			return rhs;
		}

		private ExpressionValue CompileName(NameExpressionSyntax name, ResolvedType? expectedSemanticType = null) {
			var local = FindLocal(name.Name);
			if (local is not null) {
				if (local.Moved)
					Error(name.Span, $"Local '{name.Name}' was moved and must be assigned before it can be used again.");
				if (!local.DefinitelyAssigned)
					Error(name.Span, $"Local/out parameter '{name.Name}' is read before it is definitely assigned.");
				var semantic = local.SemanticType;
				var narrowed = semantic.IsNullable && _flowNonNull.Contains(name.Name);
				var key = narrowed && semantic.Key.EndsWith('?') ? semantic.Key[..^1] : semantic.Key;
				if (local.IsIndirect) {
					var loaded = LoadAt(local.AddressId, 0, local.Type, key, local.Union, semantic);
					return new ExpressionValue(loaded.ValueId, loaded.Type, key, local.Union, semantic.AwaitedType, semantic.ElementType, semantic.TupleElements, local.PlannedStorage && semantic.IsReference, local.PlannedStorage && semantic.IsReadonlyReference, narrowed ? false : semantic.IsNullable, semantic.ObjectType, local.PlannedStorage && local.BorrowsLocalStorage, local.OwnedByUsing, semantic.CAbiType, semantic.FunctionPointer);
				}
				return new ExpressionValue(local.ValueId, local.Type, key, local.Union, semantic.AwaitedType, semantic.ElementType, semantic.TupleElements, semantic.IsReference, semantic.IsReadonlyReference, narrowed ? false : semantic.IsNullable, semantic.ObjectType, local.BorrowsLocalStorage, local.OwnedByUsing, semantic.CAbiType, semantic.FunctionPointer);
			}

			if (_compilation.TryGetRuntimeGlobal(name.Name, _symbol.FilePath, out var runtimeGlobal))
				return CompileRuntimeGlobalValue(runtimeGlobal);

			if (_compilation.TryGetModuleConstant(name.Name, out var compileTimeConstant))
				return CompileConstantSymbol(compileTimeConstant, name.Span);

			if (_compilation.FindFunctions(name.Name).Count != 0)
				return CompileFunctionReference(name.Name, name.Span, expectedSemanticType);

			Error(name.Span, UnknownNameMessage(name.Name));
			return EmitConstant(CyberLowValue.I32(0));
		}

		private ExpressionValue CompileFunctionReference(
			string name,
			TextSpan span,
			ResolvedType? expectedSemanticType = null) {
			if (!_compilation._project.Sandbox.AllowUnsafeMemory && _compilation.IsUserProjectSource(_symbol.FilePath)) {
				Error(span, $"Raw Cyber function references are unavailable in sandbox profile '{_compilation._project.Sandbox.Profile}'. Use a delegate/event API exposed by the host instead.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			if (!_compilation._project.Target.IsNative) {
				Error(span, "Raw Cyber function references require a native backend.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var candidates = _compilation.FindFunctions(name);
			if (candidates.Count == 0) {
				Error(span, UnknownFunctionMessage(name));
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			FunctionPointerSignature? expectedSignature = expectedSemanticType?.FunctionPointer;
			if (expectedSemanticType is not null && expectedSignature is null) {
				Error(span, $"Function '{name}' can only be converted to an explicit fn*(...) -> T target type; expected '{expectedSemanticType.Key}'.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var viable = candidates
				.Where(candidate => RawFunctionPointerRestriction(candidate) is null)
				.Where(candidate => expectedSignature is null || FunctionMatchesPointerSignature(candidate, expectedSignature))
				.ToArray();

			if (viable.Length == 0) {
				if (expectedSignature is not null) {
					var available = string.Join(", ", candidates.Select(DescribeOverload));
					Error(span, $"No addressable overload of '{name}' matches '{FunctionPointerKey(expectedSignature)}'. Available: {available}.");
				}
				else {
					var reasons = candidates
						.Select(candidate => (Candidate: candidate, Reason: RawFunctionPointerRestriction(candidate)))
						.Where(item => item.Reason is not null)
						.Select(item => $"{DescribeOverload(item.Candidate)}: {item.Reason}");
					Error(span, $"Function '{name}' cannot be used as a raw function pointer. {string.Join("; ", reasons)}");
				}
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			if (viable.Length > 1) {
				var hint = expectedSignature is null
					? "Add an explicit fn*(...) -> T type (or cast) to select an overload."
					: "The overload set remains ambiguous for the requested fn* signature.";
				Error(span, $"Function reference '{name}' is ambiguous between: {string.Join(", ", viable.Select(DescribeOverload))}. {hint}");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var function = viable[0];
			var signature = new FunctionPointerSignature(function.ParameterSemanticTypes, function.LogicalReturnType);
			var naturalKey = FunctionPointerKey(signature);
			var type = expectedSemanticType is null
				? new ResolvedType(CyberLowType.Ptr, naturalKey, FunctionPointer: signature)
				: expectedSemanticType with {
					Key = expectedSemanticType.Key.EndsWith('?') ? expectedSemanticType.Key[..^1] : expectedSemanticType.Key,
					IsNullable = false,
					FunctionPointer = signature
				};
			var destination = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.FunctionAddress(destination, function.Index));
			return FromResolvedType(destination, type);
		}

		private static string? RawFunctionPointerRestriction(FunctionSymbol function) {
			if (function.ReceiverType is not null)
				return "bound instance methods capture a receiver; raw fn* supports only non-capturing/top-level functions";
			if (function.IsConstructor || function.IsFinalizer)
				return "constructors/finalizers are not ordinary callable function-pointer targets";
			if (function.IsAbstract)
				return "abstract methods have no concrete code address";
			if (function.IsAsync)
				return "async functions use the Cyber task ABI and cannot be exposed as raw fn*";
			if (function.MayThrow)
				return "throwing functions use the Cyber effect ABI and cannot be exposed as raw fn*";
			if (function.ParameterPassingModes.Any(mode => mode is not null))
				return "in/ref/out/move parameters are Cyber calling-convention features; expose raw pointer/value parameters instead";
			return null;
		}

		private static bool FunctionMatchesPointerSignature(FunctionSymbol function, FunctionPointerSignature signature) {
			if (!string.Equals(signature.CallingConvention, "C", StringComparison.OrdinalIgnoreCase)) return false;
			if (function.ParameterSemanticTypes.Length != signature.Parameters.Count) return false;
			if (!ResolvedFunctionPointerTypeEquals(function.LogicalReturnType, signature.ReturnType)) return false;
			for (var i = 0; i < function.ParameterSemanticTypes.Length; i++)
				if (!ResolvedFunctionPointerTypeEquals(function.ParameterSemanticTypes[i], signature.Parameters[i])) return false;
			return true;
		}

		private static bool ResolvedFunctionPointerTypeEquals(ResolvedType left, ResolvedType right) {
			if (left.LowType != right.LowType || left.IsNullable != right.IsNullable) return false;
			if (left.FunctionPointer is not null || right.FunctionPointer is not null) {
				if (left.FunctionPointer is null || right.FunctionPointer is null) return false;
				return FunctionPointerSignaturesEqual(left.FunctionPointer, right.FunctionPointer);
			}
			return string.Equals(left.Key, right.Key, StringComparison.Ordinal);
		}

		private static bool FunctionPointerSignaturesEqual(FunctionPointerSignature left, FunctionPointerSignature right) {
			if (!string.Equals(left.CallingConvention, right.CallingConvention, StringComparison.OrdinalIgnoreCase)) return false;
			if (left.Parameters.Count != right.Parameters.Count) return false;
			if (!ResolvedFunctionPointerTypeEquals(left.ReturnType, right.ReturnType)) return false;
			for (var i = 0; i < left.Parameters.Count; i++)
				if (!ResolvedFunctionPointerTypeEquals(left.Parameters[i], right.Parameters[i])) return false;
			return true;
		}

		private static string FunctionPointerKey(FunctionPointerSignature signature) =>
			$"fn*({string.Join(",", signature.Parameters.Select(parameter => parameter.Key))})->{signature.ReturnType.Key}";

		private ExpressionValue CompileConstantSymbol(CompileTimeConstantSymbol symbol, TextSpan span) {
			var evaluated = _compilation.EvaluateCompileTimeConstant(symbol);
			if (evaluated is null) {
				Error(span, $"Compile-time constant '{symbol.QualifiedName}' could not be evaluated.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			var value = evaluated.Value;
			if (value.StringValue is not null) {
				var literal = CompileStringLiteral(value.StringValue, span);
				return new ExpressionValue(literal.ValueId, value.Type.LowType, value.Type.Key, value.Type.Union,
					value.Type.AwaitedType, value.Type.ElementType, value.Type.TupleElements, value.Type.IsReference,
					value.Type.IsReadonlyReference, value.Type.IsNullable, value.Type.ObjectType,
					CAbiType: value.Type.CAbiType, FunctionPointer: value.Type.FunctionPointer);
			}

			if (value.Scalar is null) {
				Error(span, $"Compile-time constant '{symbol.QualifiedName}' has no scalar/string representation.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			var emitted = EmitConstant(value.Scalar.Value);
			return new ExpressionValue(emitted.ValueId, value.Type.LowType, value.Type.Key, value.Type.Union,
				value.Type.AwaitedType, value.Type.ElementType, value.Type.TupleElements, value.Type.IsReference,
				value.Type.IsReadonlyReference, value.Type.IsNullable, value.Type.ObjectType,
				CAbiType: value.Type.CAbiType, FunctionPointer: value.Type.FunctionPointer);
		}

		private string UnknownNameMessage(string name) {
			var candidates = _scopes.SelectMany(scope => scope.Keys)
				.Concat(_compilation._moduleConstantsByName.Keys)
				.Concat(_compilation._functionOverloadsByName.Keys)
				.Concat(_compilation._genericFunctionsByName.Keys)
				.Concat(_compilation._hostFunctionOverloadsByName.Keys);
			return BuildUnknownMessage("name", name, candidates);
		}

		private string UnknownLocalMessage(string name) =>
			BuildUnknownMessage("local", name, _scopes.SelectMany(scope => scope.Keys));

		private string UnknownFunctionMessage(string name) {
			var candidates = _compilation._functionOverloadsByName.Keys
				.Concat(_compilation._genericFunctionsByName.Keys)
				.Concat(_compilation._hostFunctionOverloadsByName.Keys);
			return BuildUnknownMessage("function", name, candidates);
		}

		private static string BuildUnknownMessage(string kind, string name, IEnumerable<string> candidates) {
			var suggestion = FindClosestName(name, candidates);
			return suggestion is null
				? $"Unknown {kind} '{name}'."
				: $"Unknown {kind} '{name}'. Did you mean '{suggestion}'?";
		}

		private static string? FindClosestName(string name, IEnumerable<string> candidates) {
			string? best = null;
			var bestDistance = int.MaxValue;
			foreach (var candidate in candidates.Distinct(StringComparer.Ordinal)) {
				if (string.Equals(name, candidate, StringComparison.Ordinal)) continue;
				var distance = EditDistance(name, candidate);
				if (distance < bestDistance || (distance == bestDistance && string.CompareOrdinal(candidate, best) < 0)) {
					best = candidate;
					bestDistance = distance;
				}
			}

			if (best is null) return null;
			var threshold = name.Length <= 4 ? 1 : name.Length <= 8 ? 2 : 3;
			return bestDistance <= threshold ? best : null;
		}

		private static int EditDistance(string left, string right) {
			if (left.Length == 0) return right.Length;
			if (right.Length == 0) return left.Length;

			var previous = new int[right.Length + 1];
			var current = new int[right.Length + 1];
			for (var j = 0; j <= right.Length; j++) previous[j] = j;

			for (var i = 1; i <= left.Length; i++) {
				current[0] = i;
				for (var j = 1; j <= right.Length; j++) {
					var cost = left[i - 1] == right[j - 1] ? 0 : 1;
					current[j] = Math.Min(
						Math.Min(current[j - 1] + 1, previous[j] + 1),
						previous[j - 1] + cost);
				}
				(previous, current) = (current, previous);
			}

			return previous[right.Length];
		}

		private ExpressionValue CompileUnary(UnaryExpressionSyntax unary, CyberLowType? expectedType, ResolvedType? expectedSemanticType = null) {
			if (unary.OperatorKind == SyntaxKind.AwaitKeyword)
				return CompileAwait(unary);

			if (unary.OperatorKind == SyntaxKind.AmpersandToken) {
				// Native ABI code frequently needs the address of an array element or a
				// concrete object/C-aggregate field (Vulkan output parameters are the
				// canonical example). Preserve checked-reference semantics while exposing
				// the exact storage address; this is not pointer arithmetic and therefore
				// does not require an unsafe block by itself.
				if (unary.Operand is IndexExpressionSyntax indexed) {
					var address = CompileIndexAddress(indexed, out var element, forWrite: false,
						out var borrowsLocalStorage, out var readonlyTarget);
					if (element is null) return EmitConstant(CyberLowValue.Ptr(0));
					return new ExpressionValue(
						address, CyberLowType.Ptr, element.Key + "&", ElementType: element,
						IsReference: true, IsReadonlyReference: readonlyTarget,
						BorrowsLocalStorage: borrowsLocalStorage);
				}

				if (unary.Operand is MemberAccessExpressionSyntax addressedMember && !addressedMember.NullConditional) {
					var receiver = CompileExpression(addressedMember.Target);
					if (receiver.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAggregate) {
						var field = cAggregate.FindField(addressedMember.Member);
						if (field is null) {
							Error(addressedMember.Span, $"C ABI type '{cAggregate.Key}' has no field named '{addressedMember.Member}'.");
							return EmitConstant(CyberLowValue.Ptr(0));
						}
						if (field.InlineArrayLength > 0) {
							Error(addressedMember.Span, "Take the address of an inline-array element (for example '&value.items[0]'), not the inline-array field itself.");
							return EmitConstant(CyberLowValue.Ptr(0));
						}
						var fieldAddress = PointerAt(receiver.ValueId, field.Offset);
						return new ExpressionValue(
							fieldAddress, CyberLowType.Ptr, field.Type.Key + "&", ElementType: field.Type,
							IsReference: true, IsReadonlyReference: receiver.IsReadonlyReference,
							BorrowsLocalStorage: receiver.BorrowsLocalStorage);
					}

					if (receiver.ObjectType is not null) {
						if (receiver.IsNullable)
							EmitNonNullCheck(receiver, addressedMember.Span, $"Address-of '{receiver.ObjectType.Key}.{addressedMember.Member}' used a null receiver.");
						var field = receiver.ObjectType.FindField(addressedMember.Member);
						if (field is null) {
							Error(addressedMember.Span, $"Object type '{receiver.ObjectType.Key}' has no addressable field named '{addressedMember.Member}'.");
							return EmitConstant(CyberLowValue.Ptr(0));
						}
						var fieldAddress = PointerAt(receiver.ValueId, field.Offset);
						return new ExpressionValue(
							fieldAddress, CyberLowType.Ptr, field.Type.Key + "&", ElementType: field.Type,
							IsReference: true, IsReadonlyReference: !field.Mutable, BorrowsLocalStorage: true);
					}
				}

				if (unary.Operand is NameExpressionSyntax functionOrLocal) {
					// Preserve ordinary local address-of semantics when a local shadows a function.
					var local = FindLocal(functionOrLocal.Name);
					if (local is not null) {
						// Once mutable storage is exposed by address, an external/native call may
						// change it. Drop any path-sensitive numeric fact rather than keeping a
						// stale range across aliasing.
						_flowIntegerRanges.Remove(functionOrLocal.Name);
						_flowNonNull.Remove(functionOrLocal.Name);
						if (local.SemanticType.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union }) {
							// C aggregates are already represented by the address of their stack storage.
							return new ExpressionValue(ReadLocalStorage(local), CyberLowType.Ptr, local.TypeKey + "*", ElementType: local.SemanticType, BorrowsLocalStorage: true);
						}
						var address = GetLocalAddress(local, unary.Span);
						var reference = new ResolvedType(CyberLowType.Ptr, local.TypeKey + "&", ElementType: local.SemanticType, IsReference: true, IsReadonlyReference: !local.Mutable || local.ReadonlyAlias);
						return new ExpressionValue(address, CyberLowType.Ptr, reference.Key, ElementType: local.SemanticType, IsReference: true, IsReadonlyReference: reference.IsReadonlyReference, BorrowsLocalStorage: true);
					}

					if (_compilation.FindFunctions(functionOrLocal.Name).Count != 0)
						return CompileFunctionReference(functionOrLocal.Name, unary.Span, expectedSemanticType);

					Error(functionOrLocal.Span, UnknownNameMessage(functionOrLocal.Name));
					return EmitConstant(CyberLowValue.Ptr(0));
				}

				var staticName = GetStaticCallableName(unary.Operand);
				if (staticName is not null && _compilation.FindFunctions(staticName).Count != 0)
					return CompileFunctionReference(staticName, unary.Span, expectedSemanticType);

				Error(unary.Span, "Checked address-of '&' requires a local value or a non-capturing Cyber function.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			if (unary.OperatorKind == SyntaxKind.StarToken) {
				var pointer = CompileExpression(unary.Operand);
				var element = pointer.SemanticType.ElementType;
				if (pointer.Type != CyberLowType.Ptr || element is null) {
					Error(unary.Span, "Dereference '*' requires ptr<T> or T& with known element type.");
					return EmitConstant(CyberLowValue.I32(0));
				}
				if (!pointer.IsReference && _unsafeDepth == 0) {
					Error(unary.Span, "Dereferencing a raw pointer requires an explicit unsafe { ... } scope.");
					return EmitConstant(CyberLowValue.I32(0));
				}
				if (element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAggregate)
					return new ExpressionValue(pointer.ValueId, CyberLowType.Ptr, cAggregate.Key, CAbiType: cAggregate);
				return LoadAt(pointer.ValueId, 0, element.LowType, element.Key, element.Union, element);
			}

			if (unary.OperatorKind == SyntaxKind.MinusToken && unary.Operand is LiteralExpressionSyntax negativeLiteralSyntax
				&& _compilation.TryCreateNegativeIntegerLiteral(negativeLiteralSyntax, expectedType, out var negativeLiteral)) {
				var emitted = EmitConstant(negativeLiteral);
				return new ExpressionValue(emitted.ValueId, negativeLiteral.Type, ConstantLowTypeKey(negativeLiteral.Type));
			}

			var operand = CompileExpression(unary.Operand, expectedType);
			if (operand.ObjectType is not null && TryCompileUserUnaryOperator(unary, operand, out var userUnaryResult))
				return userUnaryResult;
			switch (unary.OperatorKind) {
				case SyntaxKind.PlusToken:
					return operand;

				case SyntaxKind.MinusToken:
				{
					if (!IsSignedNumeric(operand.Type)) {
						Error(unary.Span, $"Unary '-' requires a signed integer or floating-point value, got {operand.Type}.");
						return operand;
					}
					var destination = Allocate(operand.Type);
					GuardCheckedNegation(operand.ValueId, operand.Type, unary.Span);
					Emit(CyberLowInstruction.Unary(CyberLowOp.Neg, destination, operand.ValueId));
					return new ExpressionValue(destination, operand.Type);
				}

				case SyntaxKind.BangToken:
				{
					RequireSameType(unary.Span, CyberLowType.Bool, operand.Type);
					var falseValue = EmitConstant(CyberLowValue.Bool(false));
					var destination = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, destination, operand.ValueId, falseValue.ValueId));
					return new ExpressionValue(destination, CyberLowType.Bool);
				}

				case SyntaxKind.TildeToken:
				{
					if (!IsInteger(operand.Type)) {
						Error(unary.Span, $"Bitwise '~' requires an integer, got {operand.Type}.");
						return operand;
					}
					// ~x == x XOR all-ones; no new persisted Low IR opcode needed.
					var ones = operand.Type switch {
						CyberLowType.I8 => EmitConstant(CyberLowValue.I8(-1)),
						CyberLowType.I16 => EmitConstant(CyberLowValue.I16(-1)),
						CyberLowType.I32 => EmitConstant(CyberLowValue.I32(-1)),
						CyberLowType.I64 => EmitConstant(CyberLowValue.I64(-1)),
						CyberLowType.U8 => EmitConstant(CyberLowValue.U8(byte.MaxValue)),
						CyberLowType.U16 => EmitConstant(CyberLowValue.U16(ushort.MaxValue)),
						CyberLowType.U32 => EmitConstant(CyberLowValue.U32(uint.MaxValue)),
						CyberLowType.U64 => EmitConstant(CyberLowValue.U64(ulong.MaxValue)),
						CyberLowType.Isize => EmitConstant(CyberLowValue.Isize(-1)),
						CyberLowType.Usize => EmitConstant(CyberLowValue.Usize(_compilation.MaximumUsizeValue)),
						_ => throw new InvalidOperationException($"Unexpected integer type {operand.Type}.")
					};
					var destination = Allocate(operand.Type);
					Emit(CyberLowInstruction.Binary(CyberLowOp.BitXor, destination, operand.ValueId, ones.ValueId));
					return new ExpressionValue(destination, operand.Type, operand.TypeKey);
				}

				default:
					Error(unary.Span, $"Unary operator {unary.OperatorKind} is not lowered by the base compiler.");
					return operand;
			}
		}

		private bool TryCompileUserUnaryOperator(UnaryExpressionSyntax unary, ExpressionValue operand, out ExpressionValue result) {
			result = ExpressionValue.Void;
			if (operand.ObjectType is null) return false;
			var operatorText = unary.OperatorKind switch {
				SyntaxKind.PlusToken => "+",
				SyntaxKind.MinusToken => "-",
				SyntaxKind.BangToken => "!",
				SyntaxKind.TildeToken => "~",
				_ => null
			};
			if (operatorText is null) return false;
			var functionName = OperatorFunctionName(operatorText, 0);
			if (functionName is null) return false;
			var candidates = _compilation.FindInstanceMethods(operand.ObjectType, functionName);
			if (candidates.Count == 0) return false;
			var selected = candidates.FirstOrDefault(candidate => candidate.ParameterSemanticTypes.Length == 0);
			if (selected is null) return false;
			result = InvokeFunction(selected, Array.Empty<ExpressionSyntax>(), unary.Span, operand);
			if (unary.OperatorKind == SyntaxKind.BangToken && result.Type != CyberLowType.Bool)
				Error(unary.Span, $"Unary operator '{operand.ObjectType.Key}.oper !' must return bool.");
			return true;
		}

		private ExpressionValue CompileAwait(UnaryExpressionSyntax unary) {
			if (!_symbol.IsAsync)
				Error(unary.Span, "await can only be used inside an async function.");

			var liveBorrow = _scopes.SelectMany(scope => scope.Values)
				.FirstOrDefault(local => local.BorrowsLocalStorage && !local.Moved);
			if (liveBorrow is not null)
				Error(unary.Span, $"Checked reference '{liveBorrow.Name}' borrows local storage and cannot remain live across await. Copy the value or end the borrow before suspension.");

			var task = CompileExpression(unary.Operand);
			var awaited = task.AwaitedType ?? task.SemanticType.AwaitedType;
			if (task.Type != CyberLowType.U64 || awaited is null) {
				Error(unary.Operand.Span, $"Expression of type '{task.TypeKey ?? task.Type.ToString()}' is not awaitable; expected Task<T>.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			var firstArg = Allocate(CyberLowType.U64);
			Emit(CyberLowInstruction.Move(firstArg, task.ValueId));
			var import = _compilation.GetOrAddHostImport(new CyberLowHostImport(
				"cyber.task.await_" + RuntimeTypeSuffix(awaited.LowType),
				awaited.LowType,
				[CyberLowType.U64]));

			if (awaited.LowType == CyberLowType.Void) {
				Emit(CyberLowInstruction.CallHost(-1, import, firstArg, 1));
				return ExpressionValue.Void;
			}

			var destination = Allocate(awaited.LowType);
			Emit(CyberLowInstruction.CallHost(destination, import, firstArg, 1));
			return FromResolvedType(destination, awaited);
		}

		private ExpressionValue EmitCompletedTask(ExpressionValue value, ResolvedType logicalType) {
			if (logicalType.LowType == CyberLowType.Void) {
				var import = _compilation.GetOrAddHostImport(new CyberLowHostImport(
					"cyber.task.completed_void", CyberLowType.U64, Array.Empty<CyberLowType>()));
				var destination = Allocate(CyberLowType.U64);
				Emit(CyberLowInstruction.CallHost(destination, import, 0, 0));
				return new ExpressionValue(destination, CyberLowType.U64, "Task<void>", AwaitedType: logicalType);
			}

			var firstArg = Allocate(logicalType.LowType);
			Emit(CyberLowInstruction.Move(firstArg, value.ValueId));
			var completedImport = _compilation.GetOrAddHostImport(new CyberLowHostImport(
				"cyber.task.completed_" + RuntimeTypeSuffix(logicalType.LowType),
				CyberLowType.U64,
				[logicalType.LowType]));
			var task = Allocate(CyberLowType.U64);
			Emit(CyberLowInstruction.CallHost(task, completedImport, firstArg, 1));
			return new ExpressionValue(task, CyberLowType.U64, $"Task<{logicalType.Key}>", AwaitedType: logicalType);
		}

		private static string RuntimeTypeSuffix(CyberLowType type) => type switch {
			CyberLowType.Void => "void",
			CyberLowType.Bool => "bool",
			CyberLowType.I8 => "i8",
			CyberLowType.I16 => "i16",
			CyberLowType.I32 => "i32",
			CyberLowType.I64 => "i64",
			CyberLowType.U8 => "u8",
			CyberLowType.U16 => "u16",
			CyberLowType.U32 => "u32",
			CyberLowType.U64 => "u64",
			CyberLowType.Isize => "isize",
			CyberLowType.Usize => "usize",
			CyberLowType.F32 => "f32",
			CyberLowType.F64 => "f64",
			CyberLowType.Ptr => "ptr",
			_ => throw new InvalidDataException($"No Cyber runtime ABI suffix for {type}.")
		};

		private ExpressionValue CompileCast(CastExpressionSyntax cast) {
			var source = CompileExpression(cast.Expression);
			var target = _compilation.ResolveSemanticType(
				_symbol.FilePath,
				cast.TargetType,
				allowVoid: false,
				_symbol.TypeSubstitutions);

			if (target is null)
				return source;

			// Transparent aliases/enums can share the same lowered representation.
			// Keep the target semantic identity even when no machine conversion is needed.
			// Pointer/object casts are excluded here because identical Low IR `Ptr` does
			// not prove runtime type compatibility.
			if (source.Type == target.LowType
				&& (source.Type != CyberLowType.Ptr
					|| string.Equals(source.TypeKey, target.Key, StringComparison.Ordinal))) {
				return new ExpressionValue(
					source.ValueId,
					target.LowType,
					target.Key,
					target.Union,
					target.AwaitedType,
					target.ElementType,
					target.TupleElements,
					target.IsReference,
					target.IsReadonlyReference,
					target.IsNullable,
					target.ObjectType,
					source.BorrowsLocalStorage,
					source.OwnedByUsing,
					target.CAbiType,
					target.FunctionPointer);
			}

			// Numeric casts are explicit, but Cyber still distinguishes three intents:
			//   `as T`  - normal conversion; potentially lossy conversions are diagnosed.
			//   `as! T` - checked/exact conversion; runtime guards trap on range/precision loss.
			//   `as~ T` - explicitly lossy conversion; wrap/truncate/rounding is intentional.
			if (IsNumeric(source.Type) && IsNumeric(target.LowType)) {
				var lossy = IsPotentiallyLossyNumericCast(source.Type, target.LowType);
				var flowProvenExact = lossy && IsNumericCastProvenSafeByFlow(cast.Expression, source.Type, target.LowType);
				if (cast.Checked && lossy && !flowProvenExact)
					return CompileCheckedNumericCast(cast, source, target);

				if (lossy && !cast.ExplicitLossy && !flowProvenExact)
					WarnNumericCast(cast.Span, source.Type, source.TypeKey, target.LowType, target.Key);

				var converted = Allocate(target.LowType);
				Emit(CyberLowInstruction.Convert(converted, source.ValueId));
				return BuildCastResult(converted, source, target);
			}

			if (cast.ExplicitLossy) {
				Error(cast.Span, "The 'as~' operator is reserved for numeric wrap/truncate/rounding conversions.");
				return source;
			}

			// Raw pointer/integer casts are intentionally restricted to unsafe code.
			// This is useful for native interop while keeping ordinary `as` type-safe.
			if ((source.Type == CyberLowType.Ptr && _compilation.CanHoldPointerUnsignedInteger(target.LowType))
				|| (target.LowType == CyberLowType.Ptr && _compilation.CanHoldPointerUnsignedInteger(source.Type))) {
				if (_unsafeDepth == 0) {
					Error(cast.Span, $"Pointer cast from '{source.TypeKey ?? source.Type.ToString()}' to '{target.Key}' requires unsafe context.");
					return source;
				}

				var converted = Allocate(target.LowType);
				Emit(CyberLowInstruction.Convert(converted, source.ValueId));
				return new ExpressionValue(
					converted,
					target.LowType,
					target.Key,
					target.Union,
					target.AwaitedType,
					target.ElementType,
					target.TupleElements,
					target.IsReference,
					target.IsReadonlyReference,
					target.IsNullable,
					target.ObjectType,
					false,
					source.OwnedByUsing,
					target.CAbiType,
					target.FunctionPointer);
			}

			// Escaping a checked reference into an unmanaged pointer is an explicit unsafe
			// operation. It is required by C APIs such as WriteFile(void*) when the address
			// originates from &pointer[index]. The checked-reference lifetime guarantee is
			// deliberately dropped here; outside unsafe this conversion remains forbidden.
			if (source.Type == CyberLowType.Ptr && source.IsReference
				&& target.LowType == CyberLowType.Ptr && target.ObjectType is null && !target.IsReference) {
				if (_unsafeDepth == 0) {
					Error(cast.Span, $"Converting checked reference '{source.TypeKey ?? source.Type.ToString()}' to unmanaged pointer '{target.Key}' requires unsafe context.");
					return source;
				}
				return new ExpressionValue(
					source.ValueId, CyberLowType.Ptr, target.Key, target.Union, target.AwaitedType, target.ElementType, target.TupleElements,
					target.IsReference, target.IsReadonlyReference, target.IsNullable, target.ObjectType,
					false, source.OwnedByUsing, target.CAbiType, target.FunctionPointer);
			}

			// Native raw-pointer reinterpretation is a language/ABI primitive, analogous to C/C++.
			// It covers void* <-> T* and loader-provided generic fn* <-> exact fn* casts.
			// Keep it deliberately inside `unsafe`: ordinary object/reference casts still
			// go through runtime type metadata rather than becoming unchecked bitcasts.
			if (source.Type == CyberLowType.Ptr && target.LowType == CyberLowType.Ptr
				&& source.ObjectType is null && target.ObjectType is null
				&& !source.IsReference && !target.IsReference) {
				if (_unsafeDepth == 0) {
					Error(cast.Span, $"Reinterpreting native pointer '{source.TypeKey ?? source.Type.ToString()}' as '{target.Key}' requires unsafe context.");
					return source;
				}

				return new ExpressionValue(
					source.ValueId,
					CyberLowType.Ptr,
					target.Key,
					target.Union,
					target.AwaitedType,
					target.ElementType,
					target.TupleElements,
					target.IsReference,
					target.IsReadonlyReference,
					target.IsNullable,
					target.ObjectType,
					false,
					source.OwnedByUsing,
					target.CAbiType,
					target.FunctionPointer);
			}

			// Safe/checked runtime object downcasts are part of the language surface,
			// but require runtime type metadata that the current base compilation does
			// not emit yet. Diagnose them explicitly instead of mis-lowering as binary.
			if (source.Type == CyberLowType.Ptr && target.LowType == CyberLowType.Ptr) {
				Error(
					cast.Span,
					cast.Checked
						? $"Checked runtime cast 'as!' to '{target.Key}' requires runtime type metadata, which is not available in the base compiler yet."
						: $"Safe runtime cast 'as' to '{target.Key}' requires runtime type metadata, which is not available in the base compiler yet.");
				return source;
			}

			Error(
				cast.Span,
				$"Cannot cast '{source.TypeKey ?? source.Type.ToString()}' to '{target.Key}' with {CastOperatorText(cast)}.");
			return source;
		}



		private static string CastOperatorText(CastExpressionSyntax cast) =>
			cast.Checked ? "as!" : cast.ExplicitLossy ? "as~" : "as";

		private bool IsNumericCastProvenSafeByFlow(ExpressionSyntax expression, CyberLowType sourceType, CyberLowType targetType) {
			IntegerFlowRange range;
			if (expression is NameExpressionSyntax name && _flowIntegerRanges.TryGetValue(name.Name, out var narrowed)) {
				range = narrowed;
			}
			else if (TryGetIntegerLiteralValue(expression, out var literal) && IsInteger(sourceType)) {
				range = new IntegerFlowRange(literal, literal);
			}
			else if (IsInteger(sourceType)) {
				var full = IntegerRange(sourceType);
				range = new IntegerFlowRange(full.Min, full.Max);
			}
			else {
				return false;
			}

			if (IsInteger(targetType)) {
				var target = IntegerRange(targetType);
				return range.Min >= target.Min && range.Max <= target.Max;
			}

			if (targetType is CyberLowType.F32 or CyberLowType.F64) {
				var exactIntegerLimit = BigInteger.One << (targetType == CyberLowType.F32 ? 24 : 53);
				return range.Min >= -exactIntegerLimit && range.Max <= exactIntegerLimit;
			}

			return false;
		}

		private static ExpressionValue BuildCastResult(int valueId, ExpressionValue source, ResolvedType target) =>
			new(
				valueId,
				target.LowType,
				target.Key,
				target.Union,
				target.AwaitedType,
				target.ElementType,
				target.TupleElements,
				target.IsReference,
				target.IsReadonlyReference,
				target.IsNullable,
				target.ObjectType,
				false,
				source.OwnedByUsing,
				target.CAbiType,
				target.FunctionPointer);

		private ExpressionValue CompileCheckedNumericCast(CastExpressionSyntax cast, ExpressionValue source, ResolvedType target) {
			if (IsInteger(source.Type) && IsInteger(target.LowType)) {
				EmitCheckedIntegerRange(source, target.LowType, cast.Span);
				var convertedInteger = Allocate(target.LowType);
				Emit(CyberLowInstruction.Convert(convertedInteger, source.ValueId));
				return BuildCastResult(convertedInteger, source, target);
			}

			if ((source.Type is CyberLowType.F32 or CyberLowType.F64) && IsInteger(target.LowType)) {
				EmitCheckedFloatToIntegerRange(source, target.LowType, cast.Span);
				var convertedInteger = Allocate(target.LowType);
				Emit(CyberLowInstruction.Convert(convertedInteger, source.ValueId));

				// `as!` is exact, not merely in-range: reject fractional values as well.
				var roundTrip = Allocate(source.Type);
				Emit(CyberLowInstruction.Convert(roundTrip, convertedInteger));
				var exact = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, exact, roundTrip, source.ValueId));
				EmitTrapUnless(exact, $"Checked numeric cast from {source.TypeKey ?? source.Type.ToString()} to {target.Key} loses fractional precision.");
				return BuildCastResult(convertedInteger, source, target);
			}

			if (IsInteger(source.Type) && (target.LowType is CyberLowType.F32 or CyberLowType.F64)) {
				var convertedFloat = Allocate(target.LowType);
				Emit(CyberLowInstruction.Convert(convertedFloat, source.ValueId));

				// Guard the reverse conversion before using it for an exactness test. The
				// integer-domain endpoints are powers of two, so they are exactly representable
				// in both f32 and f64 even for 64-bit integer source types.
				EmitCheckedFloatWithinIntegerDomain(convertedFloat, target.LowType, source.Type,
					$"Checked numeric cast from {source.TypeKey ?? source.Type.ToString()} to {target.Key} is outside the exact integer domain.");

				var roundTrip = Allocate(source.Type);
				Emit(CyberLowInstruction.Convert(roundTrip, convertedFloat));
				var exact = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, exact, roundTrip, source.ValueId));
				EmitTrapUnless(exact, $"Checked numeric cast from {source.TypeKey ?? source.Type.ToString()} to {target.Key} loses integer precision.");
				return BuildCastResult(convertedFloat, source, target);
			}

			// The only lossy float-to-float primitive cast is f64 -> f32. Round-trip
			// comparison catches overflow and finite precision loss. NaN is deliberately not
			// considered an exact checked cast because NaN != NaN by IEEE-754 rules.
			var converted = Allocate(target.LowType);
			Emit(CyberLowInstruction.Convert(converted, source.ValueId));
			var back = Allocate(source.Type);
			Emit(CyberLowInstruction.Convert(back, converted));
			var same = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, same, back, source.ValueId));
			EmitTrapUnless(same, $"Checked numeric cast from {source.TypeKey ?? source.Type.ToString()} to {target.Key} loses floating-point precision.");
			return BuildCastResult(converted, source, target);
		}

		private void EmitCheckedIntegerRange(ExpressionValue source, CyberLowType targetType, TextSpan span) {
			var (sourceMin, sourceMax) = IntegerRange(source.Type);
			var (targetMin, targetMax) = IntegerRange(targetType);
			var message = $"Checked numeric cast from {source.TypeKey ?? source.Type.ToString()} to {LowTypeKey(targetType)} is out of range.";

			if (targetMin > sourceMin) {
				var min = EmitConstant(IntegerConstant(source.Type, targetMin));
				var ge = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpGe, ge, source.ValueId, min.ValueId));
				EmitTrapUnless(ge, message);
			}
			if (targetMax < sourceMax) {
				var max = EmitConstant(IntegerConstant(source.Type, targetMax));
				var le = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLe, le, source.ValueId, max.ValueId));
				EmitTrapUnless(le, message);
			}
		}

		private void EmitCheckedFloatToIntegerRange(ExpressionValue source, CyberLowType targetType, TextSpan span) {
			var bits = NumericBitWidth(targetType);
			var signed = IsSignedInteger(targetType);
			var lower = signed ? -Math.Pow(2.0, bits - 1) : 0.0;
			var upperExclusive = signed ? Math.Pow(2.0, bits - 1) : Math.Pow(2.0, bits);
			var message = $"Checked numeric cast from {source.TypeKey ?? source.Type.ToString()} to {LowTypeKey(targetType)} is out of range.";

			var lowerValue = EmitConstant(FloatConstant(source.Type, lower));
			var ge = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpGe, ge, source.ValueId, lowerValue.ValueId));
			EmitTrapUnless(ge, message);

			var upperValue = EmitConstant(FloatConstant(source.Type, upperExclusive));
			var lt = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLt, lt, source.ValueId, upperValue.ValueId));
			EmitTrapUnless(lt, message);
		}

		private void EmitCheckedFloatWithinIntegerDomain(int floatValueId, CyberLowType floatType, CyberLowType integerType, string message) {
			var bits = NumericBitWidth(integerType);
			var signed = IsSignedInteger(integerType);
			var lower = signed ? -Math.Pow(2.0, bits - 1) : 0.0;
			var upperExclusive = signed ? Math.Pow(2.0, bits - 1) : Math.Pow(2.0, bits);

			var lowerValue = EmitConstant(FloatConstant(floatType, lower));
			var ge = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpGe, ge, floatValueId, lowerValue.ValueId));
			EmitTrapUnless(ge, message);

			var upperValue = EmitConstant(FloatConstant(floatType, upperExclusive));
			var lt = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLt, lt, floatValueId, upperValue.ValueId));
			EmitTrapUnless(lt, message);
		}

		private void EmitTrapUnless(int conditionValueId, string message) {
			var branch = Emit(CyberLowInstruction.Branch(conditionValueId, 0, 0));
			var okPc = _code.Count;
			var skipTrap = Emit(CyberLowInstruction.Jump(0));
			var trapPc = _code.Count;
			Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(message)));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(conditionValueId, okPc, trapPc));
			Patch(skipTrap, CyberLowInstruction.Jump(join));
		}

		private (BigInteger Min, BigInteger Max) IntegerRange(CyberLowType type) {
			var bits = NumericBitWidth(type);
			if (bits <= 0 || !IsInteger(type)) throw new InvalidOperationException($"{type} is not an integer type.");
			if (IsSignedInteger(type)) {
				var half = BigInteger.One << (bits - 1);
				return (-half, half - BigInteger.One);
			}
			return (BigInteger.Zero, (BigInteger.One << bits) - BigInteger.One);
		}

		private static CyberLowValue IntegerConstant(CyberLowType type, BigInteger value) => type switch {
			CyberLowType.I8 => CyberLowValue.I8((sbyte)value),
			CyberLowType.I16 => CyberLowValue.I16((short)value),
			CyberLowType.I32 => CyberLowValue.I32((int)value),
			CyberLowType.I64 => CyberLowValue.I64((long)value),
			CyberLowType.Isize => CyberLowValue.Isize((long)value),
			CyberLowType.U8 => CyberLowValue.U8((byte)value),
			CyberLowType.U16 => CyberLowValue.U16((ushort)value),
			CyberLowType.U32 => CyberLowValue.U32((uint)value),
			CyberLowType.U64 => CyberLowValue.U64((ulong)value),
			CyberLowType.Usize => CyberLowValue.Usize((ulong)value),
			_ => throw new InvalidOperationException($"{type} is not an integer type.")
		};

		private static CyberLowValue FloatConstant(CyberLowType type, double value) => type switch {
			CyberLowType.F32 => CyberLowValue.F32((float)value),
			CyberLowType.F64 => CyberLowValue.F64(value),
			_ => throw new InvalidOperationException($"{type} is not a floating-point type.")
		};

		private void WarnNumericCast(TextSpan span, CyberLowType source, string? sourceKey, CyberLowType target, string targetKey) {
			var sourceName = sourceKey ?? source.ToString();
			if (source is CyberLowType.F32 or CyberLowType.F64) {
				if (IsInteger(target)) {
					Warning(span,
						$"Floating-to-integer cast from {sourceName} to {targetKey} may truncate a fractional value or exceed the destination range. Use 'as! {targetKey}' for an exact checked conversion or 'as~ {targetKey}' when truncation is intentional.",
						"CY2104");
					return;
				}
				Warning(span,
					$"Floating-point cast from {sourceName} to {targetKey} may lose precision or range. Use 'as! {targetKey}' for an exact checked conversion or 'as~ {targetKey}' when rounding is intentional.",
					"CY2105");
				return;
			}

			if (target is CyberLowType.F32 or CyberLowType.F64) {
				Warning(span,
					$"Integer-to-floating cast from {sourceName} to {targetKey} may lose integer precision. Use 'as! {targetKey}' for an exact checked conversion or 'as~ {targetKey}' when rounding is intentional.",
					"CY2103");
				return;
			}

			if (IsSignedInteger(source) && !IsSignedInteger(target)) {
				Warning(span,
					$"Signed-to-unsigned cast from {sourceName} to {targetKey} can change negative values. Use 'as! {targetKey}' for a checked conversion or 'as~ {targetKey}' when wrapping is intentional.",
					"CY2101");
				return;
			}

			Warning(span,
				$"Integer cast from {sourceName} to {targetKey} may exceed the destination range. Use 'as! {targetKey}' for a checked conversion or 'as~ {targetKey}' when truncation is intentional.",
				"CY2102");
		}

		private bool IsPotentiallyLossyNumericCast(CyberLowType source, CyberLowType target) {
			if (source == target) return false;

			if (source is CyberLowType.F32 or CyberLowType.F64)
				return target != CyberLowType.F64 || source == CyberLowType.F64 && target == CyberLowType.F32;

			if (target is CyberLowType.F32)
				return source is CyberLowType.I32 or CyberLowType.U32 or CyberLowType.I64 or CyberLowType.U64
					or CyberLowType.Isize or CyberLowType.Usize;

			if (target is CyberLowType.F64)
				return source is CyberLowType.I64 or CyberLowType.U64 or CyberLowType.Isize or CyberLowType.Usize;

			var sourceWidth = NumericBitWidth(source);
			var targetWidth = NumericBitWidth(target);
			var sourceSigned = IsSignedInteger(source);
			var targetSigned = IsSignedInteger(target);

			if (sourceSigned == targetSigned)
				return targetWidth < sourceWidth;

			// signed -> unsigned can always lose negative values.
			if (sourceSigned && !targetSigned)
				return true;

			// unsigned -> signed is lossless only when the signed destination has
			// strictly more value bits (for example u32 -> i64).
			return targetWidth <= sourceWidth;
		}

		private int NumericBitWidth(CyberLowType type) => type switch {
			CyberLowType.I8 or CyberLowType.U8 => 8,
			CyberLowType.I16 or CyberLowType.U16 => 16,
			CyberLowType.I32 or CyberLowType.U32 or CyberLowType.F32 => 32,
			CyberLowType.I64 or CyberLowType.U64 or CyberLowType.F64 => 64,
			CyberLowType.Isize or CyberLowType.Usize => _compilation.TargetPointerSizeBytes() * 8,
			_ => 0
		};

		private static bool IsSignedInteger(CyberLowType type) => type is
			CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize;

		private static bool IsUnsignedInteger(CyberLowType type) => type is
			CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or CyberLowType.Usize;

		private ExpressionValue CompileBinary(BinaryExpressionSyntax binary, CyberLowType? expectedType) {
			if (binary.OperatorKind is SyntaxKind.AmpersandAmpersandToken or SyntaxKind.PipePipeToken)
				return CompileLogical(binary);

			// String concatenation is syntax sugar over a source-owned binding. The compiler
			// does not know a custom/freestanding string layout and therefore never copies
			// its storage directly. Literal+literal may still fold to one immutable literal.
			if (binary.OperatorKind == SyntaxKind.PlusToken
				&& _compilation._project.Language.UsesZeroTerminatedStrings
				&& !(binary.Left is LiteralExpressionSyntax { Value: string, Text: var lt } && !IsInterpolatedStringToken(lt)
					&& binary.Right is LiteralExpressionSyntax { Value: string, Text: var rt } && !IsInterpolatedStringToken(rt))) {
				var leftType = TryInferOverloadExpressionType(binary.Left);
				var rightType = TryInferOverloadExpressionType(binary.Right);
				if (leftType?.Key == "string" && rightType?.Key == "string") {
					var concat = _compilation._project.Language.StringConcat;
					if (string.IsNullOrWhiteSpace(concat)) {
						Error(binary.Span, "Runtime string concatenation has no language binding. Configure language.strings.concat(left,right); freestanding ZT strings intentionally have no hidden compiler allocator.");
						return CompileExpression(binary.Left);
					}
					var call = new CallExpressionSyntax(new NameExpressionSyntax(concat!, binary.Span), [binary.Left, binary.Right], binary.Span);
					return CompileCall(call, expectedUnion: null, expectedTypeKey: "string", expectedSemanticType: null);
				}
			}

			// String literals are immutable module constants. Fold literal + literal before
			// any runtime materialization, so "a" + "b" is one StringLiteral and not a
			// temporary builder/copy. Runtime string + string uses one frame-local result;
			// ordinary library calls consume the resulting value through normal Cyber code.
			if (binary.OperatorKind == SyntaxKind.PlusToken
				&& binary.Left is LiteralExpressionSyntax { Value: string leftText, Text: var leftToken }
				&& binary.Right is LiteralExpressionSyntax { Value: string rightText, Text: var rightToken }
				&& !IsInterpolatedStringToken(leftToken)
				&& !IsInterpolatedStringToken(rightToken)) {
				return CompileStringLiteral(leftText + rightText, binary.Span);
			}

			// Binary expressions are symmetric for unsuffixed literals. In `4 + speed`
			// the typed RHS supplies a context for the literal just as `speed + 4`
			// does. Do not reinterpret explicitly-suffixed literals or non-literals.
			var leftExpected = expectedType;
			if (!IsNumeric(leftExpected)
				&& binary.Left is LiteralExpressionSyntax { Value: ulong or double } leftLiteral
				&& NumericSuffixType(leftLiteral.Text) is null) {
				var inferredRight = TryInferOverloadExpressionType(binary.Right);
				if (inferredRight is not null && IsNumeric(inferredRight.LowType))
					leftExpected = inferredRight.LowType;
			}
			var left = CompileExpression(binary.Left, leftExpected);

			// User-defined operator dispatch is a language mechanism. It intentionally
			// contains no knowledge of System.Numerics (or any other stdlib type).
			// The semantic implementation lives in the declaring Cyber type.
			if (left.ObjectType is not null && TryCompileUserBinaryOperator(binary, left, out var userOperatorResult))
				return userOperatorResult;

			if (binary.OperatorKind == SyntaxKind.PlusToken && string.Equals(left.TypeKey, "string", StringComparison.Ordinal)) {
				var rightString = CompileExpression(binary.Right, CyberLowType.Ptr, expectedTypeKey: "string");
				if (!string.Equals(rightString.TypeKey, "string", StringComparison.Ordinal)) {
					Error(binary.Right.Span, $"String concatenation requires string operands, got '{rightString.TypeKey ?? rightString.Type.ToString()}'.");
					return left;
				}
				return CompileStringConcatStack(left, rightString, binary.Span);
			}

			var right = CompileExpression(binary.Right, left.Type);
			RequireSameType(binary.Span, left.Type, right.Type);

			var comparison = binary.OperatorKind switch {
				SyntaxKind.EqualsEqualsToken => CyberLowOp.CmpEq,
				SyntaxKind.BangEqualsToken => CyberLowOp.CmpNe,
				SyntaxKind.LessToken => CyberLowOp.CmpLt,
				SyntaxKind.LessEqualsToken => CyberLowOp.CmpLe,
				SyntaxKind.GreaterToken => CyberLowOp.CmpGt,
				SyntaxKind.GreaterEqualsToken => CyberLowOp.CmpGe,
				_ => (CyberLowOp?)null
			};
			if (comparison is not null) {
				if (binary.OperatorKind is SyntaxKind.LessToken or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken) {
					if (!IsNumeric(left.Type) && left.Type != CyberLowType.Ptr) {
						Error(binary.Span, $"Ordered comparison requires numeric or pointer operands, got {left.Type}.");
						return EmitConstant(CyberLowValue.Bool(false));
					}
				}
				var destination = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(comparison.Value, destination, left.ValueId, right.ValueId));
				return new ExpressionValue(destination, CyberLowType.Bool);
			}

			var op = binary.OperatorKind switch {
				SyntaxKind.PlusToken => CyberLowOp.Add,
				SyntaxKind.MinusToken => CyberLowOp.Sub,
				SyntaxKind.StarToken => CyberLowOp.Mul,
				SyntaxKind.SlashToken => CyberLowOp.Div,
				SyntaxKind.PercentToken => CyberLowOp.Rem,
				SyntaxKind.AmpersandToken => CyberLowOp.BitAnd,
				SyntaxKind.PipeToken => CyberLowOp.BitOr,
				SyntaxKind.CaretToken => CyberLowOp.BitXor,
				SyntaxKind.LessLessToken => CyberLowOp.Shl,
				SyntaxKind.GreaterGreaterToken => CyberLowOp.Shr,
				_ => (CyberLowOp?)null
			};

			if (op is null) {
				Error(binary.Span, $"Binary operator {binary.OperatorKind} is not lowered by the base compiler.");
				return left;
			}

			if (binary.OperatorKind is SyntaxKind.AmpersandToken or SyntaxKind.PipeToken or SyntaxKind.CaretToken or SyntaxKind.LessLessToken or SyntaxKind.GreaterGreaterToken) {
				if (!IsInteger(left.Type)) {
					Error(binary.Span, $"Operator {binary.OperatorKind} requires integer operands, got {left.Type}.");
					return left;
				}
			}
			else if (!IsNumeric(left.Type)) {
				Error(binary.Span, $"Operator {binary.OperatorKind} requires numeric operands, got {left.Type}.");
				return left;
			}

			var result = Allocate(left.Type);
			GuardCheckedArithmetic(op.Value, left.ValueId, right.ValueId, left.Type, binary.Span);
			Emit(CyberLowInstruction.Binary(op.Value, result, left.ValueId, right.ValueId));
			return new ExpressionValue(result, left.Type);
		}

		private bool TryCompileUserBinaryOperator(
			BinaryExpressionSyntax binary,
			ExpressionValue left,
			out ExpressionValue result) {
			result = ExpressionValue.Void;
			if (left.ObjectType is null) return false;

			var operatorText = binary.OperatorKind switch {
				SyntaxKind.PlusToken => "+",
				SyntaxKind.MinusToken => "-",
				SyntaxKind.StarToken => "*",
				SyntaxKind.SlashToken => "/",
				SyntaxKind.PercentToken => "%",
				SyntaxKind.AmpersandToken => "&",
				SyntaxKind.PipeToken => "|",
				SyntaxKind.CaretToken => "^",
				SyntaxKind.EqualsEqualsToken => "==",
				SyntaxKind.BangEqualsToken => "!=",
				SyntaxKind.LessToken => "<",
				SyntaxKind.LessEqualsToken => "<=",
				SyntaxKind.GreaterToken => ">",
				SyntaxKind.GreaterEqualsToken => ">=",
				SyntaxKind.LessLessToken => "<<",
				SyntaxKind.GreaterGreaterToken => ">>",
				_ => null
			};
			if (operatorText is null) return false;

			var functionName = OperatorFunctionName(operatorText, 1);
			if (functionName is null) return false;
			var candidates = _compilation.FindInstanceMethods(left.ObjectType, functionName);
			if (candidates.Count == 0) return false;

			var displayName = $"{left.ObjectType.Key}.oper {operatorText}";
			var selected = ResolveFunctionOverload(displayName, candidates, new[] { binary.Right }, binary.Span);
			if (selected is null) {
				result = left;
				return true;
			}

			result = InvokeFunction(selected, new[] { binary.Right }, binary.Span, left);
			if (binary.OperatorKind is SyntaxKind.EqualsEqualsToken or SyntaxKind.BangEqualsToken
				or SyntaxKind.LessToken or SyntaxKind.LessEqualsToken or SyntaxKind.GreaterToken or SyntaxKind.GreaterEqualsToken) {
				if (result.Type != CyberLowType.Bool)
					Error(binary.Span, $"Comparison operator '{displayName}' must return bool, got '{result.TypeKey ?? result.Type.ToString()}'.");
			}
			return true;
		}

		private static bool IsInterpolatedStringToken(string tokenText) {
			var trimmed = tokenText.AsSpan().TrimStart();
			return trimmed.StartsWith("$\"".AsSpan(), StringComparison.Ordinal)
				|| trimmed.StartsWith("$@\"".AsSpan(), StringComparison.Ordinal)
				|| trimmed.StartsWith("@$\"".AsSpan(), StringComparison.Ordinal);
		}

		private ExpressionValue CompileStringConcatStack(ExpressionValue left, ExpressionValue right, TextSpan span) {
			return CompileStringConcatManyStack([left, right], span);
		}

		private ExpressionValue CompileBoundStringConcat(string functionName, ExpressionValue left, ExpressionValue right, TextSpan span) {
			var candidates = _compilation.FindFunctions(functionName)
				.Where(candidate => candidate.Declaration.Parameters.Count == 2)
				.Where(candidate => candidate.ParameterSemanticTypes.Length == 2
					&& candidate.ParameterSemanticTypes[0].Key == "string"
					&& candidate.ParameterSemanticTypes[1].Key == "string")
				.ToArray();
			if (candidates.Length != 1) {
				Error(span, candidates.Length == 0
					? $"String concat binding '{functionName}' must resolve to fn(string,string) -> string."
					: $"String concat binding '{functionName}' is ambiguous; provide exactly one fn(string,string) overload.");
				return left;
			}
			var dummyLeft = new LiteralExpressionSyntax(null, "<bound-string-left>", span);
			var dummyRight = new LiteralExpressionSyntax(null, "<bound-string-right>", span);
			var value = InvokeFunction(candidates[0], [dummyLeft, dummyRight], span, receiver: null, precompiledArguments: [left, right]);
			return value with { TypeKey = "string" };
		}

		private ExpressionValue CompileStringConcatManyStack(IReadOnlyList<ExpressionValue> parts, TextSpan span) {
			if (parts.Count == 0)
				return CompileStringLiteral(string.Empty, span);
			if (parts.Count == 1)
				return parts[0];

			if (_compilation._project.Language.Strings != CyberStringSugarMode.Standard) {
				var concat = _compilation._project.Language.StringConcat;
				if (string.IsNullOrWhiteSpace(concat)) {
					Error(span, "Interpolated/runtime string composition requires language.strings.concat for a non-standard string binding.");
					return parts[0];
				}
				var current = parts[0];
				for (var i = 1; i < parts.Count; i++)
					current = CompileBoundStringConcat(concat!, current, parts[i], span);
				return current;
			}
			if (parts.Any(part => !string.Equals(part.TypeKey, "string", StringComparison.Ordinal))) {
				Error(span, "String builder requires string-only parts.");
				return parts[0];
			}

			var codeUnitBytes = _compilation._project.StringDefinition.Mode switch {
				CyberStringMode.Ascii or CyberStringMode.Utf8 => 1UL,
				CyberStringMode.Utf16 => 2UL,
				CyberStringMode.Utf32 => 4UL,
				_ => 0UL
			};
			if (codeUnitBytes == 0) {
				Error(span, "Interpolated/concatenated strings require a standard String ABI.");
				return parts[0];
			}

			var dataValues = new ExpressionValue[parts.Count];
			var lengths = new ExpressionValue[parts.Count];
			var byteLengths = new ExpressionValue[parts.Count];
			for (var i = 0; i < parts.Count; i++) {
				dataValues[i] = LoadAt(parts[i].ValueId, 0, CyberLowType.Ptr, "ptr");
				lengths[i] = LoadAt(parts[i].ValueId, _compilation.ProjectStringLengthOffset, CyberLowType.Usize, "usize");
				byteLengths[i] = lengths[i];
			}

			var totalLength = Allocate(CyberLowType.Usize);
			Emit(CyberLowInstruction.Move(totalLength, lengths[0].ValueId));
			for (var i = 1; i < lengths.Length; i++) {
				var sum = Allocate(CyberLowType.Usize);
				Emit(CyberLowInstruction.Binary(CyberLowOp.Add, sum, totalLength, lengths[i].ValueId));
				Emit(CyberLowInstruction.Move(totalLength, sum));
			}

			if (codeUnitBytes != 1) {
				var unit = EmitConstant(CyberLowValue.Usize(codeUnitBytes));
				for (var i = 0; i < byteLengths.Length; i++) {
					var bytes = Allocate(CyberLowType.Usize);
					Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, bytes, lengths[i].ValueId, unit.ValueId));
					byteLengths[i] = new ExpressionValue(bytes, CyberLowType.Usize, "usize");
				}
			}

			var totalBytes = totalLength;
			if (codeUnitBytes != 1) {
				var unit = EmitConstant(CyberLowValue.Usize(codeUnitBytes));
				totalBytes = Allocate(CyberLowType.Usize);
				Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, totalBytes, totalLength, unit.ValueId));
			}

			var data = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.StackAlloc(data, totalBytes));
			var offset = EmitConstant(CyberLowValue.Usize(0));
			var runningOffset = Allocate(CyberLowType.Usize);
			Emit(CyberLowInstruction.Move(runningOffset, offset.ValueId));
			for (var i = 0; i < parts.Count; i++) {
				var destination = data;
				if (i != 0) {
					destination = Allocate(CyberLowType.Ptr);
					Emit(CyberLowInstruction.PtrAdd(destination, data, runningOffset));
				}
				Emit(CyberLowInstruction.MemCopy(destination, dataValues[i].ValueId, byteLengths[i].ValueId));
				if (i + 1 < parts.Count) {
					var nextOffset = Allocate(CyberLowType.Usize);
					Emit(CyberLowInstruction.Binary(CyberLowOp.Add, nextOffset, runningOffset, byteLengths[i].ValueId));
					Emit(CyberLowInstruction.Move(runningOffset, nextOffset));
				}
			}

			var objectSize = EmitConstant(CyberLowValue.Usize((ulong)_compilation.ProjectStringDescriptorSize));
			var resultObject = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.StackAlloc(resultObject, objectSize.ValueId));
			StoreAt(resultObject, 0, new ExpressionValue(data, CyberLowType.Ptr, "ptr"));
			StoreAt(resultObject, _compilation.ProjectStringLengthOffset, new ExpressionValue(totalLength, CyberLowType.Usize, "usize"));
			StoreAt(resultObject, _compilation.ProjectStringCapacityOffset, new ExpressionValue(totalLength, CyberLowType.Usize, "usize"));
			return new ExpressionValue(resultObject, CyberLowType.Ptr, "string", BorrowsLocalStorage: true);
		}

		private ExpressionValue CompileLogical(BinaryExpressionSyntax binary) {
			var left = CompileExpression(binary.Left, CyberLowType.Bool);
			RequireSameType(binary.Left.Span, CyberLowType.Bool, left.Type);
			var result = Allocate(CyberLowType.Bool);
			var branch = Emit(CyberLowInstruction.Branch(left.ValueId, 0, 0));

			if (binary.OperatorKind == SyntaxKind.AmpersandAmpersandToken) {
				var truePc = _code.Count;
				var right = CompileExpression(binary.Right, CyberLowType.Bool);
				RequireSameType(binary.Right.Span, CyberLowType.Bool, right.Type);
				Emit(CyberLowInstruction.Move(result, right.ValueId));
				var jump = Emit(CyberLowInstruction.Jump(0));
				var falsePc = _code.Count;
				var falseValue = EmitConstant(CyberLowValue.Bool(false));
				Emit(CyberLowInstruction.Move(result, falseValue.ValueId));
				var join = EmitJoinPoint();
				Patch(branch, CyberLowInstruction.Branch(left.ValueId, truePc, falsePc));
				Patch(jump, CyberLowInstruction.Jump(join));
			}
			else {
				var truePc = _code.Count;
				var trueValue = EmitConstant(CyberLowValue.Bool(true));
				Emit(CyberLowInstruction.Move(result, trueValue.ValueId));
				var jump = Emit(CyberLowInstruction.Jump(0));
				var falsePc = _code.Count;
				var right = CompileExpression(binary.Right, CyberLowType.Bool);
				RequireSameType(binary.Right.Span, CyberLowType.Bool, right.Type);
				Emit(CyberLowInstruction.Move(result, right.ValueId));
				var join = EmitJoinPoint();
				Patch(branch, CyberLowInstruction.Branch(left.ValueId, truePc, falsePc));
				Patch(jump, CyberLowInstruction.Jump(join));
			}

			return new ExpressionValue(result, CyberLowType.Bool);
		}

		private ExpressionValue CompileNew(NewExpressionSyntax expression) {
			if (expression.Type is ArrayTypeSyntax array && array.Length is not null)
				return CompileNewArray(expression, array);

			var semantic = _compilation.ResolveSemanticType(_symbol.FilePath, expression.Type, allowVoid: false, _symbol.TypeSubstitutions);
			if (semantic?.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAggregate) {
				if (expression.Arguments.Count != 0)
					Error(expression.Span, $"C ABI aggregate '{cAggregate.Key}' is zero-initialized and does not accept constructor arguments.");
				_compilation.BuildCAbiTypeLayout(cAggregate);
				var sizeValue = EmitConstant(CyberLowValue.Usize((ulong)cAggregate.Size));
				var pointer = Allocate(CyberLowType.Ptr);
				Emit(CyberLowInstruction.StackAlloc(pointer, sizeValue.ValueId));
				var zero = EmitConstant(CyberLowValue.I32(0));
				Emit(CyberLowInstruction.MemSet(pointer, zero.ValueId, sizeValue.ValueId));
				var cAbiResult = new ExpressionValue(pointer, CyberLowType.Ptr, cAggregate.Key, CAbiType: cAggregate);
				ApplyCAbiObjectInitializers(expression, cAbiResult, cAggregate);
				return cAbiResult;
			}


			if (semantic?.ObjectType is null) {
				Error(expression.Span, "new requires a runtime array or a concrete non-generic class/ref class/ref struct type; [Layout(.C)] struct/union is also supported by the native ABI path.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var objectType = semantic.ObjectType;
			if (objectType.IsManaged && _compilation._project.Target.IsNative) {
				Error(expression.Span, $"Managed class '{objectType.Key}' requires the Lumine managed runtime. Native system projects should use an ordinary manually-owned class until a native GC ABI is implemented.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}
			if (objectType.IsInterface) {
				Error(expression.Span, $"Interface '{objectType.Key}' cannot be instantiated.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}
			if (objectType.IsAbstract) {
				Error(expression.Span, $"Abstract class '{objectType.Key}' cannot be instantiated.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var size = EmitConstant(CyberLowValue.Usize((ulong)Math.Max(1, objectType.Size)));
			var objectPointer = Allocate(CyberLowType.Ptr);
			if (objectType.IsRefStruct)
				Emit(CyberLowInstruction.StackAlloc(objectPointer, size.ValueId));
			else if (objectType.IsManaged)
				Emit(CyberLowInstruction.ManagedAlloc(objectPointer, size.ValueId));
			else
				Emit(CyberLowInstruction.Alloc(objectPointer, size.ValueId));
			var result = new ExpressionValue(objectPointer, CyberLowType.Ptr, objectType.Key, ObjectType: objectType, BorrowsLocalStorage: objectType.IsRefStruct);

			if (objectType.HasObjectHeader)
				StoreAt(objectPointer, 0, EmitConstant(CyberLowValue.U64(objectType.TypeId)));
			foreach (var field in objectType.Fields)
				StoreAt(objectPointer, field.Offset, EmitConstant(Zero(field.Type.LowType)));

			if (_compilation._constructorsByType.TryGetValue(objectType.Key, out var constructors) && constructors.Count != 0) {
				var constructor = ResolveFunctionOverload($"{objectType.Key}.new", constructors, expression.Arguments, expression.Span);
				if (constructor is not null) {
					Action? releaseFailedConstruction = null;
					if (!objectType.IsRefStruct && !objectType.IsManaged)
						releaseFailedConstruction = () => Emit(CyberLowInstruction.Free(objectPointer));
					InvokeFunction(constructor, expression.Arguments, expression.Span, result, beforeErrorRoute: releaseFailedConstruction);
				}
			}

			ApplyObjectInitializers(expression, result, objectType);
			return result;
		}

		private void ApplyCAbiObjectInitializers(NewExpressionSyntax expression, ExpressionValue result, CAbiTypeSymbol aggregate) {
			if (expression.Initializers.Count == 0) return;
			var assigned = new HashSet<string>(StringComparer.Ordinal);
			foreach (var initializer in expression.Initializers) {
				if (!assigned.Add(initializer.Name)) {
					Error(initializer.Span, $"C ABI member '{aggregate.Key}.{initializer.Name}' is initialized more than once.");
					continue;
				}

				var field = aggregate.FindField(initializer.Name);
				if (field is null) {
					Error(initializer.Span, $"C ABI type '{aggregate.Key}' has no field named '{initializer.Name}'.");
					continue;
				}
				if (field.InlineArrayLength > 0) {
					Error(initializer.Span,
						$"Inline C array field '{aggregate.Key}.{field.Name}' cannot be assigned as one object initializer value yet; initialize its elements explicitly.");
					continue;
				}

				var address = PointerAt(result.ValueId, field.Offset);
				if (field.Type.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } nested) {
					var value = CompileExpression(initializer.Value, field.Type.LowType, field.Type.Union, field.Type.Key, field.Type);
					if (value.CAbiType is null || !string.Equals(value.CAbiType.Key, nested.Key, StringComparison.Ordinal)) {
						Error(initializer.Value.Span,
							$"Type mismatch: initializer for '{aggregate.Key}.{field.Name}' expects C ABI aggregate '{nested.Key}'.");
						continue;
					}
					_compilation.BuildCAbiTypeLayout(nested);
					var bytes = EmitConstant(CyberLowValue.Usize((ulong)field.Size));
					Emit(CyberLowInstruction.MemCopy(address, value.ValueId, bytes.ValueId));
					continue;
				}

				var scalar = CompileExpression(initializer.Value, field.Type.LowType, field.Type.Union, field.Type.Key, field.Type);
				RequireCompatible(initializer.Value.Span, field.Type, scalar);
				Emit(CyberLowInstruction.Store(address, scalar.ValueId));
			}
		}

		private void ApplyObjectInitializers(NewExpressionSyntax expression, ExpressionValue result, ObjectTypeSymbol objectType) {
			if (expression.Initializers.Count == 0) return;
			var assigned = new HashSet<string>(StringComparer.Ordinal);
			foreach (var initializer in expression.Initializers) {
				if (!assigned.Add(initializer.Name)) {
					Error(initializer.Span, $"Member '{objectType.Key}.{initializer.Name}' is initialized more than once.");
					continue;
				}

				var field = objectType.FindField(initializer.Name);
				if (field is null) {
					var setter = _compilation.FindPropertySetter(objectType, initializer.Name);
					if (setter is null) {
						Error(initializer.Span, $"Object type '{objectType.Key}' has no writable field/property named '{initializer.Name}'.");
						continue;
					}
					var setterType = setter.ParameterSemanticTypes[0];
					var setterValue = CompileExpression(initializer.Value, setterType.LowType, setterType.Union, setterType.Key, setterType);
					RequireCompatible(initializer.Value.Span, setterType, setterValue);
					InvokePropertyAccessor(result, setter, new[] { initializer.Value }, initializer.Span, new[] { setterValue });
					continue;
				}
				if (!field.Mutable) {
					var kind = field.IsProperty ? "Auto-property" : "Field";
					Error(initializer.Span, $"{kind} '{field.DeclaringType}.{field.Name}' is read-only and cannot be assigned by an object initializer.");
					continue;
				}

				var value = CompileExpression(initializer.Value, field.Type.LowType, field.Type.Union, field.Type.Key, field.Type);
				RequireCompatible(initializer.Value.Span, field.Type, value);
				if (value.OwnedByUsing) {
					Error(initializer.Value.Span, $"Member '{field.DeclaringType}.{field.Name}' cannot capture a resource owned by using.");
					continue;
				}
				if (value.BorrowsLocalStorage) {
					Error(initializer.Value.Span, $"Member '{field.DeclaringType}.{field.Name}' cannot capture a checked reference to local storage.");
					continue;
				}
				StoreAt(result.ValueId, field.Offset, value);
			}
		}

		private ExpressionValue CompileNewArray(NewExpressionSyntax expression, ArrayTypeSyntax array) {
			if (expression.Arguments.Count != 0)
				Error(expression.Span, "Array allocation does not accept constructor arguments.");
			if (expression.Initializers.Count != 0)
				Error(expression.Span, "Array allocation does not accept object member initializers; initialize array elements explicitly.");

			var element = _compilation.ResolveSemanticType(_symbol.FilePath, array.ElementType, allowVoid: false, _symbol.TypeSubstitutions);
			if (element is null) return EmitConstant(CyberLowValue.Ptr(0));
			if (_compilation._project.Language.Arrays == CyberArraySugarMode.Custom) {
				var typeName = _compilation._project.Language.ArrayType;
				if (string.IsNullOrWhiteSpace(typeName)) {
					Error(expression.Span, "Custom T[] sugar requires language.arrays.type.");
					return EmitConstant(CyberLowValue.Ptr(0));
				}
				// Do not pre-evaluate array.Length here: constructor lowering must observe the
				// source expression exactly once, including side effects.
				var boundType = new NamedTypeSyntax(typeName!, [array.ElementType], array.Span);
				var syntheticNew = new NewExpressionSyntax(boundType, [array.Length!], [], expression.Span);
				var value = CompileNew(syntheticNew);
				return value with { TypeKey = $"{element.Key}[]", ElementType = element };
			}
			var lengthRaw = CompileExpression(array.Length!, CyberLowType.Usize);
			if (!IsInteger(lengthRaw.Type)) {
				Error(array.Length!.Span, $"Array length must be an integer, got {lengthRaw.Type}.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}
			var length = ConvertCountToUsize(lengthRaw, array.Length!.Span, "Array length");
			return AllocatePointerArray(element, length, expression.Span, stack: false, zeroInitialize: true);
		}

		private ExpressionValue CompileArrayLiteral(ArrayLiteralExpressionSyntax literal, ResolvedType? expectedSemanticType) {
			ResolvedType? element = null;
			if (expectedSemanticType?.ElementType is { } contextualElement
				&& expectedSemanticType.Key.EndsWith("[]", StringComparison.Ordinal)) {
				element = contextualElement;
			}
			else if (literal.Elements.Count != 0) {
				element = InferArrayLiteralSemanticType(literal)?.ElementType;
			}

			if (element is null) {
				Error(literal.Span, literal.Elements.Count == 0
					? "Empty array literal '[]' requires a contextual T[] type."
					: "Cannot infer one element type for this array literal; add an explicit T[] type or casts.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			if (_compilation._project.Language.Arrays == CyberArraySugarMode.Custom) {
				var typeName = _compilation._project.Language.ArrayType;
				if (string.IsNullOrWhiteSpace(typeName)) {
					Error(literal.Span, "Custom array literal sugar requires language.arrays.type.");
					return EmitConstant(CyberLowValue.Ptr(0));
				}
				var countLiteral = new LiteralExpressionSyntax((ulong)literal.Elements.Count, literal.Elements.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "usize", literal.Span);
				var elementParser = new Parser(element.Key);
				var elementSyntax = elementParser.ParseTypeFragment();
				if (elementParser.Diagnostics.Count != 0) {
					Error(literal.Span, "Cannot reconstruct the inferred element type for custom array literal binding: " + string.Join("; ", elementParser.Diagnostics.Select(d => d.Message)));
					return EmitConstant(CyberLowValue.Ptr(0));
				}
				var boundType = new NamedTypeSyntax(typeName!, [elementSyntax], literal.Span);
				var syntheticNew = new NewExpressionSyntax(boundType, [countLiteral], [], literal.Span);
				var arrayObject = CompileNew(syntheticNew);
				if (arrayObject.ObjectType is null) {
					Error(literal.Span, $"Custom array type '{typeName}' must be an object/value type with oper [] returning T&.");
					return arrayObject;
				}
				var indexer = _compilation.FindInstanceMethod(arrayObject.ObjectType, "$op_index");
				if (indexer is null) {
					Error(literal.Span, $"Custom array type '{arrayObject.ObjectType.Key}' must define oper [](index) -> T& so array literals can initialize elements.");
					return arrayObject;
				}
				for (var i = 0; i < literal.Elements.Count; i++) {
					var indexSyntax = new LiteralExpressionSyntax((ulong)i, i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "usize", literal.Elements[i].Span);
					var reference = InvokeFunction(indexer, [indexSyntax], literal.Elements[i].Span, arrayObject);
					if (!reference.IsReference || reference.ElementType is null) {
						Error(literal.Elements[i].Span, $"Custom array indexer '{arrayObject.ObjectType.Key}.oper []' must return T&.");
						continue;
					}
					var value = CompileExpression(literal.Elements[i], element.LowType, element.Union, element.Key, element);
					RequireCompatible(literal.Elements[i].Span, element, value);
					StoreElementAtAddress(reference.ValueId, element, value);
				}
				return arrayObject with { TypeKey = $"{element.Key}[]", ElementType = element };
			}

			var length = EmitConstant(CyberLowValue.Usize((ulong)literal.Elements.Count));
			var array = AllocatePointerArray(element, length, literal.Span, stack: true, zeroInitialize: true);
			var data = array;
			var strideBytes = Math.Max(1, _compilation.SemanticStorageSize(element));
			for (var i = 0; i < literal.Elements.Count; i++) {
				var value = CompileExpression(literal.Elements[i], element.LowType, element.Union, element.Key, element);
				RequireCompatible(literal.Elements[i].Span, element, value);
				if (value.OwnedByUsing)
					Error(literal.Elements[i].Span, "A resource owned by using cannot escape into array storage.");
				if (value.BorrowsLocalStorage)
					Error(literal.Elements[i].Span, "A checked reference to local storage cannot escape into array storage.");

				var address = data.ValueId;
				if (i != 0) {
					var offset = EmitConstant(CyberLowValue.Usize(checked((ulong)i * (ulong)strideBytes)));
					address = Allocate(CyberLowType.Ptr);
					Emit(CyberLowInstruction.PtrAdd(address, data.ValueId, offset.ValueId));
				}
				StoreElementAtAddress(address, element, value);
			}
			return array;
		}

		private ExpressionValue AllocatePointerArray(ResolvedType element, ExpressionValue length, TextSpan span, bool stack, bool zeroInitialize) {
			var strideBytes = Math.Max(1, _compilation.SemanticStorageSize(element));
			var maxCount = _compilation.MaximumUsizeValue / (ulong)strideBytes;
			var maxCountValue = EmitConstant(CyberLowValue.Usize(maxCount));
			var sizeSafe = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLe, sizeSafe, length.ValueId, maxCountValue.ValueId));
			EmitTrapUnless(sizeSafe, "Pointer-array allocation size overflows usize.");

			var stride = EmitConstant(CyberLowValue.Usize((ulong)strideBytes));
			var bytes = Allocate(CyberLowType.Usize);
			Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, bytes, length.ValueId, stride.ValueId));
			var zeroSize = EmitConstant(CyberLowValue.Usize(0));
			var oneByte = EmitConstant(CyberLowValue.Usize(1));
			var empty = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, empty, bytes, zeroSize.ValueId));
			var physicalBytes = Allocate(CyberLowType.Usize);
			var branch = Emit(CyberLowInstruction.Branch(empty, 0, 0));
			var emptyPc = _code.Count;
			Emit(CyberLowInstruction.Move(physicalBytes, oneByte.ValueId));
			var joinJump = Emit(CyberLowInstruction.Jump(0));
			var nonEmptyPc = _code.Count;
			Emit(CyberLowInstruction.Move(physicalBytes, bytes));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(empty, emptyPc, nonEmptyPc));
			Patch(joinJump, CyberLowInstruction.Jump(join));

			var pointer = Allocate(CyberLowType.Ptr);
			Emit(stack ? CyberLowInstruction.StackAlloc(pointer, physicalBytes) : CyberLowInstruction.Alloc(pointer, physicalBytes));
			if (zeroInitialize) {
				var zero = EmitConstant(CyberLowValue.I32(0));
				Emit(CyberLowInstruction.MemSet(pointer, zero.ValueId, bytes));
			}
			return new ExpressionValue(pointer, CyberLowType.Ptr, $"{element.Key}[]", ElementType: element, BorrowsLocalStorage: stack);
		}

		private void StoreElementAtAddress(int address, ResolvedType element, ExpressionValue value) {
			if (element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } aggregate) {
				_compilation.BuildCAbiTypeLayout(aggregate);
				var bytes = EmitConstant(CyberLowValue.Usize((ulong)aggregate.Size));
				Emit(CyberLowInstruction.MemCopy(address, value.ValueId, bytes.ValueId));
				return;
			}
			Emit(CyberLowInstruction.Store(address, value.ValueId));
		}

		private ExpressionValue CompileIndex(IndexExpressionSyntax index) {
			var pointer = CompileIndexAddress(index, out var element, forWrite: false, out _, out var readonlyTarget);
			if (element is null) return EmitConstant(CyberLowValue.I32(0));
			if (element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAggregate)
				return new ExpressionValue(pointer, CyberLowType.Ptr, cAggregate.Key,
					IsReadonlyReference: readonlyTarget, CAbiType: cAggregate);
			var value = Allocate(element.LowType);
			Emit(CyberLowInstruction.Load(value, pointer));
			return FromResolvedType(value, element);
		}

		private int CompileIndexAddress(IndexExpressionSyntax index, out ResolvedType? element, bool forWrite) =>
			CompileIndexAddress(index, out element, forWrite, out _, out _);

		private int CompileIndexAddress(IndexExpressionSyntax index, out ResolvedType? element,
			bool forWrite, out bool borrowsLocalStorage) =>
			CompileIndexAddress(index, out element, forWrite, out borrowsLocalStorage, out _);

		private int CompileIndexAddress(IndexExpressionSyntax index, out ResolvedType? element,
			bool forWrite, out bool borrowsLocalStorage, out bool readonlyTarget) {
			element = null;
			borrowsLocalStorage = false;
			readonlyTarget = false;
			if (index.Arguments.Count != 1) {
				Error(index.Span, $"Indexing expects exactly one index, got {index.Arguments.Count}.");
				return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
			}
			var target = CompileExpression(index.Target);
			borrowsLocalStorage = target.BorrowsLocalStorage;
			readonlyTarget = target.IsReadonlyReference;
			if (forWrite && target.IsReadonlyReference)
				Error(index.Span, "Cannot write through an immutable global or readonly aggregate array.");
			if (target.ObjectType is not null) {
				var indexer = _compilation.FindInstanceMethod(target.ObjectType, "$op_index");
				if (indexer is not null) {
					var reference = InvokeFunction(indexer, index.Arguments, index.Span, target);
					if (!reference.IsReference || reference.ElementType is null) {
						Error(index.Span, $"Indexer '{target.ObjectType.Key}.oper []' must return T& or readonly T& so indexing has addressable storage semantics.");
						return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
					}
					if (forWrite && reference.IsReadonlyReference) {
						Error(index.Span, $"Indexer '{target.ObjectType.Key}.oper []' returns readonly storage and cannot be assigned through.");
						return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
					}
					element = reference.ElementType;
					borrowsLocalStorage = reference.BorrowsLocalStorage;
					return reference.ValueId;
				}
			}

			if (target.Type == CyberLowType.Ptr && target.ElementType is not null && TryGetInlineArrayLength(target.TypeKey, out var inlineLength)) {
				element = target.ElementType;
				var rawInlineIndex = CompileExpression(index.Arguments[0]);
				if (!IsInteger(rawInlineIndex.Type)) {
					Error(index.Arguments[0].Span, $"Inline C array index must be an integer, got {rawInlineIndex.Type}.");
					return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
				}
				var inlineIndex = ConvertToUsize(rawInlineIndex);
				var inlineLengthValue = EmitConstant(CyberLowValue.Usize((ulong)inlineLength));
				EmitBoundsCheck(inlineIndex, inlineLengthValue, index.Arguments[0].Span);
				var strideBytes = element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cElement
					? cElement.Size
					: _compilation.CAbiScalarSize(element.LowType);
				var inlineStride = EmitConstant(CyberLowValue.Usize((ulong)strideBytes));
				var inlineOffset = Allocate(CyberLowType.Usize);
				Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, inlineOffset, inlineIndex.ValueId, inlineStride.ValueId));
				var inlineAddress = Allocate(CyberLowType.Ptr);
				Emit(CyberLowInstruction.PtrAdd(inlineAddress, target.ValueId, inlineOffset));
				return inlineAddress;
			}
			if (_compilation._project.Language.UsesPointerArrays
				&& target.Type == CyberLowType.Ptr && target.ElementType is not null
				&& IsIndexableCollectionKey(target.TypeKey)) {
				element = target.ElementType;
				var rawPointerIndex = CompileExpression(index.Arguments[0]);
				if (!IsInteger(rawPointerIndex.Type)) {
					Error(index.Arguments[0].Span, $"Array index must be an integer, got {rawPointerIndex.Type}.");
					return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
				}
				var pointerIndex = ConvertToUsize(rawPointerIndex);
				var strideBytes = Math.Max(1, _compilation.SemanticStorageSize(element));
				var pointerArrayStride = EmitConstant(CyberLowValue.Usize((ulong)strideBytes));
				var pointerArrayOffset = Allocate(CyberLowType.Usize);
				Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, pointerArrayOffset, pointerIndex.ValueId, pointerArrayStride.ValueId));
				var pointerArrayAddress = Allocate(CyberLowType.Ptr);
				Emit(CyberLowInstruction.PtrAdd(pointerArrayAddress, target.ValueId, pointerArrayOffset));
				borrowsLocalStorage = target.BorrowsLocalStorage;
				return pointerArrayAddress;
			}

			// Raw T* indexing is a language/ABI primitive, analogous to C/C++. No stdlib
			// library type is named here: source-defined views can implement their own indexer on top of this.
			if (target.Type == CyberLowType.Ptr && target.ElementType is not null
				&& target.FunctionPointer is null && target.TypeKey?.EndsWith('*') == true) {
				if (_unsafeDepth == 0) {
					Error(index.Span, "Indexing a raw pointer requires an explicit unsafe { ... } scope.");
					element = target.ElementType;
					return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
				}
				element = target.ElementType;
				var rawPointerIndex = CompileExpression(index.Arguments[0]);
				if (!IsInteger(rawPointerIndex.Type)) {
					Error(index.Arguments[0].Span, $"Pointer index must be an integer, got {rawPointerIndex.Type}.");
					return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
				}
				var pointerIndex = ConvertToUsize(rawPointerIndex);
				var strideBytes = element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cElement
					? cElement.Size
					: _compilation.SemanticStorageSize(element);
				var pointerStride = EmitConstant(CyberLowValue.Usize((ulong)Math.Max(1, strideBytes)));
				var pointerOffset = Allocate(CyberLowType.Usize);
				Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, pointerOffset, pointerIndex.ValueId, pointerStride.ValueId));
				var pointerAddress = Allocate(CyberLowType.Ptr);
				Emit(CyberLowInstruction.PtrAdd(pointerAddress, target.ValueId, pointerOffset));
				// A raw pointer may point to caller/heap/native storage. Merely indexing it does
				// not create a borrow of the current function's stack frame.
				borrowsLocalStorage = target.BorrowsLocalStorage;
				return pointerAddress;
			}

			Error(index.Target.Span, $"Type '{target.TypeKey ?? target.Type.ToString()}' is not indexable. Standard T[] must resolve to the source-owned Array<T>; freestanding pointer arrays use raw pointer indexing.");
			return EmitConstant(CyberLowValue.Ptr(0)).ValueId;
		}

		private ExpressionValue CompileMemberAccess(MemberAccessExpressionSyntax member, UnionSpecialization? expectedUnion, string? expectedTypeKey, ResolvedType? expectedSemanticType = null) {
			// Module aliases are compile-time namespaces, never runtime objects.
			// Handle nested expressions (e.g. os.Api.GetVersion) before emitting the
			// left-hand side, which otherwise generates a spurious unknown-name error.
			var qualified = GetStaticCallableName(member);
			if (qualified is not null && _compilation.TryResolveAliasedName(_symbol.FilePath, qualified, out var scoped, out var aliasOwner, out var aliasError)) {
				if (aliasError is not null) {
					Error(member.Span, aliasError);
					return EmitConstant(CyberLowValue.I32(0));
				}
				if (_compilation.TryGetRuntimeGlobal(scoped, _symbol.FilePath, out var aliasGlobal, aliasOwner))
					return CompileRuntimeGlobalValue(aliasGlobal);
				if (_compilation.FindFunctions(scoped).Count != 0)
					return CompileFunctionReference(scoped, member.Span, expectedSemanticType);
				var lastDot = scoped.LastIndexOf('.');
				if (lastDot > 0 && _compilation.TryGetStaticConstant(scoped[..lastDot], scoped[(lastDot + 1)..], out var constant))
					return CompileConstantSymbol(constant, member.Span);
				if (lastDot > 0)
					return CompileEnumMember(new MemberAccessExpressionSyntax(
						new NameExpressionSyntax(scoped[..lastDot], member.Target.Span),
						scoped[(lastDot + 1)..], false, member.Span), expectedUnion, expectedTypeKey);
				Error(member.Span, $"Module member '{qualified}' is a type or namespace, not a runtime value.");
				return EmitConstant(CyberLowValue.I32(0));
			}
			// A bare unresolved name on the left of '.' is eligible for static const/enum lookup.
			if (member.Target is NameExpressionSyntax ownerName
				&& FindLocal(ownerName.Name) is null
				&& !_compilation.TryGetRuntimeGlobal(ownerName.Name, _symbol.FilePath, out _)) {
				var callableName = $"{ownerName.Name}.{member.Member}";
				if (_compilation.FindFunctions(callableName).Count != 0)
					return CompileFunctionReference(callableName, member.Span, expectedSemanticType);
				if (_compilation.TryGetRuntimeGlobal(callableName, _symbol.FilePath, out var staticGlobal))
					return CompileRuntimeGlobalValue(staticGlobal);
				if (_compilation.TryGetStaticConstant(ownerName.Name, member.Member, out var staticConstant))
					return CompileConstantSymbol(staticConstant, member.Span);
				return CompileEnumMember(member, expectedUnion, expectedTypeKey);
			}

			var target = CompileExpression(member.Target);
			if ((member.Member is "length" or "Length") && TryGetInlineArrayLength(target.TypeKey, out var inlineArrayLength))
				return EmitConstant(CyberLowValue.Usize((ulong)inlineArrayLength));
			if (IsIndexableCollectionKey(target.TypeKey) && (member.Member is "length" or "Length")) {
				if (_compilation._project.Language.UsesPointerArrays) {
					Error(member.Span, "Pointer-backed T[] has no hidden Length. Pass the element count explicitly or bind arrays to a source-owned type that exposes Length.");
					return EmitConstant(CyberLowValue.Usize(0));
				}
				// Source-owned array sugar falls through to the source-defined Length property below.
			}


			if (target.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAggregate) {
				if (member.NullConditional) {
					Error(member.Span, "Null-conditional access is not valid for an address-backed C ABI aggregate.");
					return EmitConstant(CyberLowValue.I32(0));
				}
				var field = cAggregate.FindField(member.Member);
				if (field is null) {
					Error(member.Span, $"C ABI type '{cAggregate.Key}' has no field named '{member.Member}'.");
					return EmitConstant(CyberLowValue.I32(0));
				}
				var address = PointerAt(target.ValueId, field.Offset);
				if (field.InlineArrayLength > 0)
					return new ExpressionValue(address, CyberLowType.Ptr, $"{field.Type.ElementType?.Key ?? field.Type.Key}[{field.InlineArrayLength}]",
						ElementType: field.Type.ElementType, IsReadonlyReference: target.IsReadonlyReference);
				if (field.Type.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } nested)
					return new ExpressionValue(address, CyberLowType.Ptr, nested.Key,
						IsReadonlyReference: target.IsReadonlyReference, CAbiType: nested);
				return LoadAt(target.ValueId, field.Offset, field.Type.LowType, field.Type.Key, field.Type.Union, field.Type);
			}

			if (target.ObjectType is not null) {
				if (member.NullConditional) {
					Error(member.Span, "Null-conditional object member access requires Optional/value lifting and is not enabled in Cyber 1; use an explicit null check for now.");
					return EmitConstant(CyberLowValue.I32(0));
				}
				if (target.IsNullable)
					EmitNonNullCheck(target, member.Span, $"Member access '{target.ObjectType.Key}.{member.Member}' used a null receiver.");

				var field = target.ObjectType.FindField(member.Member);
				if (field is not null) {
					if (!field.Readable) {
						Error(member.Span, $"Auto-property '{field.DeclaringType}.{field.Name}' has no getter and cannot be read.");
						return EmitConstant(CyberLowValue.I32(0));
					}
					return LoadAt(target.ValueId, field.Offset, field.Type.LowType, field.Type.Key, field.Type.Union, field.Type);
				}

				var getter = _compilation.FindPropertyGetter(target.ObjectType, member.Member);
				if (getter is not null)
					return InvokePropertyAccessor(target, getter, Array.Empty<ExpressionSyntax>(), member.Span);

				if (_compilation.FindPropertySetter(target.ObjectType, member.Member) is not null) {
					Error(member.Span, $"Property '{target.ObjectType.Key}.{member.Member}' is write-only and cannot be read.");
					return EmitConstant(CyberLowValue.I32(0));
				}

				if (_compilation.FindInstanceMethod(target.ObjectType, member.Member) is not null) {
					Error(member.Span, $"Method '{target.ObjectType.Key}.{member.Member}' is not a first-class value yet; invoke it with '(...)'.");
					return EmitConstant(CyberLowValue.Ptr(0));
				}

				Error(member.Span, $"Object type '{target.ObjectType.Key}' has no field, property, or method named '{member.Member}'.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			return CompileEnumMember(member, expectedUnion, expectedTypeKey);
		}

		private static bool IsIndexableCollectionKey(string? key) =>
			key?.EndsWith("[]", StringComparison.Ordinal) == true;

		private static bool TryGetInlineArrayLength(string? key, out int length) {
			length = 0;
			if (string.IsNullOrEmpty(key) || !key.EndsWith(']')) return false;
			var open = key.LastIndexOf('[');
			if (open < 0 || open + 2 > key.Length) return false;
			return int.TryParse(key.AsSpan(open + 1, key.Length - open - 2), out length) && length > 0;
		}

		private ExpressionValue ConvertToUsize(ExpressionValue value) {
			if (value.Type == CyberLowType.Usize) return value;
			var converted = Allocate(CyberLowType.Usize);
			Emit(CyberLowInstruction.Convert(converted, value.ValueId));
			return new ExpressionValue(converted, CyberLowType.Usize, "usize");
		}

		private ExpressionValue ConvertCountToUsize(ExpressionValue value, TextSpan span, string description) {
			if (IsSignedInteger(value.Type)) {
				var zero = EmitConstant(Zero(value.Type));
				var nonNegative = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpGe, nonNegative, value.ValueId, zero.ValueId));
				EmitTrapUnless(nonNegative, description + " cannot be negative.");
			}

			// On 32-bit targets an i64/u64 count can be positive yet still overflow usize.
			// Guard before Convert so truncation can never turn a huge allocation into a
			// small one and bypass the byte-size overflow check that follows.
			var (_, sourceMax) = IntegerRange(value.Type);
			var (_, usizeMax) = IntegerRange(CyberLowType.Usize);
			if (sourceMax > usizeMax) {
				var max = EmitConstant(IntegerConstant(value.Type, usizeMax));
				var inRange = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLe, inRange, value.ValueId, max.ValueId));
				EmitTrapUnless(inRange, description + " exceeds usize on this target.");
			}
			return ConvertToUsize(value);
		}

		private void EmitNonNullCheck(ExpressionValue value, TextSpan span, string message) {
			var zero = EmitConstant(CyberLowValue.Ptr(0));
			var nonNull = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpNe, nonNull, value.ValueId, zero.ValueId));
			var branch = Emit(CyberLowInstruction.Branch(nonNull, 0, 0));
			var okPc = _code.Count;
			var skipTrap = Emit(CyberLowInstruction.Jump(0));
			var trapPc = _code.Count;
			Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(message)));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(nonNull, okPc, trapPc));
			Patch(skipTrap, CyberLowInstruction.Jump(join));
		}

		private void EmitBoundsCheck(ExpressionValue index, ExpressionValue length, TextSpan span) {
			var inBounds = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLt, inBounds, index.ValueId, length.ValueId));
			var branch = Emit(CyberLowInstruction.Branch(inBounds, 0, 0));
			var okPc = _code.Count;
			var skipTrap = Emit(CyberLowInstruction.Jump(0));
			var trapPc = _code.Count;
			Emit(CyberLowInstruction.Trap(_compilation.AddTrapString("Collection index out of range.")));
			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(inBounds, okPc, trapPc));
			Patch(skipTrap, CyberLowInstruction.Jump(join));
		}

		private ExpressionValue CompileEnumMember(
			MemberAccessExpressionSyntax member,
			UnionSpecialization? expectedUnion,
			string? expectedTypeKey) {
			if (member.NullConditional || member.Target is not NameExpressionSyntax owner) {
				Error(member.Span, "Instance member access is not lowered by this compiler stage yet.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			if (_compilation._cAbiTypesByName.TryGetValue(owner.Name, out var cEnum) && cEnum.Kind == CAbiTypeKind.Enum) {
				_compilation.BuildCAbiTypeLayout(cEnum);
				if (_compilation.TryGetCAbiEnumConstant(cEnum, member.Member, out var cValue)) {
					var constant = EmitConstant(cValue);
					return new ExpressionValue(constant.ValueId, cValue.Type, cEnum.Key, CAbiType: cEnum);
				}
				Error(member.Span, $"C ABI enum '{cEnum.Key}' has no variant '{member.Member}'.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			if (_compilation._typesByName.TryGetValue(owner.Name, out var scalarEnum)
				&& CyberLowCompilation.IsScalarEnumTemplate(scalarEnum)) {
				if (_compilation.TryGetScalarEnumConstant(scalarEnum, member.Member, member.Span, out var scalarType, out var scalarValue)) {
					var constant = EmitConstant(scalarValue);
					return new ExpressionValue(constant.ValueId, scalarType.LowType, scalarType.Key);
				}
				Error(member.Span, $"Scalar enum '{owner.Name}' has no variant '{member.Member}'.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			var union = expectedUnion is not null
				&& string.Equals(expectedUnion.Template.Declaration.Name, owner.Name, StringComparison.Ordinal)
					? expectedUnion
					: _compilation.TryResolveNonGenericUnion(_symbol.FilePath, owner.Name, member.Span);
			if (union is null || union.FindVariant(member.Member) is null) {
				Error(member.Span, $"'{owner.Name}.{member.Member}' is not a known non-generic enum variant in this expression context.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			return CompileUnionVariantConstruction(member.Member, Array.Empty<ExpressionSyntax>(), member.Span, union, expectedTypeKey ?? union.Key);
		}

		private ExpressionValue CompileContextualVariant(
			ContextualNameExpressionSyntax contextual,
			UnionSpecialization? expectedUnion,
			string? expectedTypeKey) {
			if (expectedUnion is null
				&& expectedTypeKey is not null
				&& _compilation._typesByName.TryGetValue(expectedTypeKey, out var scalarEnum)
				&& CyberLowCompilation.IsScalarEnumTemplate(scalarEnum)) {
				if (_compilation.TryGetScalarEnumConstant(scalarEnum, contextual.Name, contextual.Span, out var scalarType, out var scalarValue)) {
					var constant = EmitConstant(scalarValue);
					return new ExpressionValue(constant.ValueId, scalarType.LowType, scalarType.Key);
				}
				Error(contextual.Span, $"Scalar enum '{expectedTypeKey}' has no variant '{contextual.Name}'.");
				return EmitConstant(CyberLowValue.I32(0));
			}

			return CompileUnionVariantConstruction(
				contextual.Name,
				Array.Empty<ExpressionSyntax>(),
				contextual.Span,
				expectedUnion,
				expectedTypeKey);
		}

		private ExpressionValue CompileUnionVariantConstruction(
			string variantName,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan span,
			UnionSpecialization? expectedUnion,
			string? expectedTypeKey) {
			if (expectedUnion is null) {
				expectedUnion = _compilation.InferUnionByVariant(_symbol.FilePath, variantName, span);
				expectedTypeKey ??= expectedUnion?.Key;
				if (expectedUnion is null) {
					Error(span, $"Contextual enum variant '.{variantName}' requires an unambiguous enum or an explicit target type, for example `var r: Result<i32, Error> = .{variantName}(...);`.");
					return EmitConstant(CyberLowValue.Ptr(0));
				}
			}

			var variant = expectedUnion.FindVariant(variantName);
			if (variant is null) {
				Error(span, $"Union '{expectedUnion.Key}' has no variant '{variantName}'.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			if (arguments.Count != variant.Fields.Length) {
				Error(span, $"Variant '{variantName}' expects {variant.Fields.Length} payload field(s), got {arguments.Count}.");
				return EmitConstant(CyberLowValue.Ptr(0));
			}

			var size = EmitConstant(CyberLowValue.Usize((ulong)expectedUnion.StorageSize));
			var storage = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.Alloc(storage, size.ValueId));

			var tag = EmitConstant(CyberLowValue.U32(variant.Tag));
			StoreAt(storage, 0, tag);

			for (var i = 0; i < arguments.Count; i++) {
				var field = variant.Fields[i];
				var value = CompileExpression(arguments[i], field.Type.LowType, field.Type.Union, field.Type.Key);
				RequireCompatible(arguments[i].Span, field.Type, value);
				StoreAt(storage, UnionPayloadOffset(i), value);
			}

			return new ExpressionValue(storage, CyberLowType.Ptr, expectedTypeKey ?? expectedUnion.Key, expectedUnion);
		}

		private ExpressionValue CreateEffectResult(bool success, ExpressionValue successValue, ExpressionValue? error) {
			const int boxSize = 32;
			var size = EmitConstant(CyberLowValue.Usize(boxSize));
			var box = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.Alloc(box, size.ValueId));

			var status = EmitConstant(CyberLowValue.U32(success ? 0u : 1u));
			StoreAt(box, 0, status);

			if (success) {
				if (successValue.Type != CyberLowType.Void)
					StoreAt(box, 8, successValue);
			}
			else if (error is not null) {
				StoreAt(box, 16, error.Value);
				var typeId = _compilation.GetErrorTypeId(error.Value.SemanticType);
				var typeIdValue = EmitConstant(CyberLowValue.U64((ulong)typeId));
				StoreAt(box, 24, typeIdValue);
			}

			return new ExpressionValue(box, CyberLowType.Ptr, "__cyber_effect_result");
		}

		private ExpressionValue HandleEffectResult(ExpressionValue box, FunctionSymbol function, TextSpan span, Action? beforeErrorRoute = null) {
			var status = LoadAt(box.ValueId, 0, CyberLowType.U32, "u32");
			var zero = EmitConstant(CyberLowValue.U32(0));
			var isSuccess = Allocate(CyberLowType.Bool);
			Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, isSuccess, status.ValueId, zero.ValueId));
			var statusBranch = Emit(CyberLowInstruction.Branch(isSuccess, 0, 0));

			var errorPc = _code.Count;
			var typeId = LoadAt(box.ValueId, 24, CyberLowType.U64, "u64");

			foreach (var context in _tries) {
				if (!context.CatchesEnabled) continue;
				foreach (var target in context.Catches) {
					var expectedId = EmitConstant(CyberLowValue.U64(_compilation.GetErrorTypeId(target.Type)));
					var matches = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, matches, typeId.ValueId, expectedId.ValueId));
					var matchBranch = Emit(CyberLowInstruction.Branch(matches, 0, 0));

					var matchPc = _code.Count;
					var error = LoadAt(box.ValueId, 16, target.Type.LowType, target.Type.Key, target.Type.Union);
					Emit(CyberLowInstruction.Move(target.ErrorValueId, error.ValueId));
					beforeErrorRoute?.Invoke();
					Emit(CyberLowInstruction.Free(box.ValueId));
					EmitFinalizersBefore(context);
					target.Jumps.Add(Emit(CyberLowInstruction.Jump(0)));

					var nextPc = _code.Count;
					Patch(matchBranch, CyberLowInstruction.Branch(matches, matchPc, nextPc));
				}
			}

			if (_inFinally) {
				Error(span, $"Unhandled error from call to '{function.Name}' escapes a finally block. Handle it inside a nested try/catch.");
				beforeErrorRoute?.Invoke();
				EmitConstructorRollback(span);
				Emit(CyberLowInstruction.Free(box.ValueId));
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(
					$"Unhandled error from call to '{function.Name}' escaped finally.")));
			}
			else if (_symbol.MayThrow) {
				if (_symbol.DeclaredErrorType is not null) {
					var expectedId = EmitConstant(CyberLowValue.U64(_compilation.GetErrorTypeId(_symbol.DeclaredErrorType)));
					var compatible = Allocate(CyberLowType.Bool);
					Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, compatible, typeId.ValueId, expectedId.ValueId));
					var propagateBranch = Emit(CyberLowInstruction.Branch(compatible, 0, 0));

					var propagatePc = _code.Count;
					beforeErrorRoute?.Invoke();
					EmitConstructorRollback(span);
					EmitActiveFinalizers();
					Emit(CyberLowInstruction.Return(box.ValueId));
					_sawReturn = true;

					var incompatiblePc = _code.Count;
					beforeErrorRoute?.Invoke();
					EmitConstructorRollback(span);
					EmitActiveFinalizers();
					Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(
						$"Function '{_symbol.Name}' received an error outside its declared throws {_symbol.DeclaredErrorType.Key} effect.")));
					Patch(propagateBranch, CyberLowInstruction.Branch(compatible, propagatePc, incompatiblePc));
				}
				else {
					beforeErrorRoute?.Invoke();
					EmitConstructorRollback(span);
					EmitActiveFinalizers();
					Emit(CyberLowInstruction.Return(box.ValueId));
					_sawReturn = true;
				}
			}
			else {
				// The dispatch above is emitted as ordinary runtime branches because the
				// Low IR deliberately has no exception-specific instruction.  For a
				// closed error effect, however, the compiler can prove that every
				// possible error type is covered by an active typed catch.  In that case
				// the fallthrough path is only an ABI-corruption/invariant guard and must
				// not be reported as a source-level "unhandled error".
				var fullyHandled = IsEffectFullyHandledByActiveCatches(function);
				if (!fullyHandled)
					Error(span, $"Unhandled error from call to '{function.Name}'. Add try/catch or declare throws/throwable.");
				beforeErrorRoute?.Invoke();
				EmitConstructorRollback(span);
				EmitActiveFinalizers();
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(
					fullyHandled
						? $"Error effect ABI mismatch while dispatching '{function.Name}' to an active catch."
						: $"Unhandled error from call to '{function.Name}'.")));
			}

			var successPc = _code.Count;
			Patch(statusBranch, CyberLowInstruction.Branch(isSuccess, successPc, errorPc));

			if (function.ReturnType == CyberLowType.Void) {
				Emit(CyberLowInstruction.Free(box.ValueId));
				return ExpressionValue.Void;
			}

			var result = LoadAt(
				box.ValueId,
				8,
				function.LogicalReturnType.LowType,
				function.LogicalReturnType.Key,
				function.LogicalReturnType.Union,
				function.LogicalReturnType);
			Emit(CyberLowInstruction.Free(box.ValueId));
			return result;
		}

		private ExpressionValue LoadAt(
			int basePointer,
			int byteOffset,
			CyberLowType type,
			string typeKey,
			UnionSpecialization? union = null,
			ResolvedType? semanticType = null) {
			var pointer = PointerAt(basePointer, byteOffset);
			var value = Allocate(type);
			Emit(CyberLowInstruction.Load(value, pointer));
			return semanticType is null
				? new ExpressionValue(value, type, typeKey, union)
				: new ExpressionValue(value, type, typeKey, union, semanticType.AwaitedType, semanticType.ElementType, semanticType.TupleElements, semanticType.IsReference, semanticType.IsReadonlyReference, semanticType.IsNullable, semanticType.ObjectType, CAbiType: semanticType.CAbiType, FunctionPointer: semanticType.FunctionPointer);
		}

		private void StoreAt(int basePointer, int byteOffset, ExpressionValue value) {
			var pointer = PointerAt(basePointer, byteOffset);
			Emit(CyberLowInstruction.Store(pointer, value.ValueId));
		}

		private int PointerAt(int basePointer, int byteOffset) {
			if (byteOffset == 0) return basePointer;
			var offset = EmitConstant(CyberLowValue.Usize((ulong)byteOffset));
			var pointer = Allocate(CyberLowType.Ptr);
			Emit(CyberLowInstruction.PtrAdd(pointer, basePointer, offset.ValueId));
			return pointer;
		}

		private static int UnionPayloadOffset(int index) => checked(8 + (index * 8));

		private ExpressionValue CompileAssignment(AssignmentExpressionSyntax assignment) {
			if (assignment.Target is IndexExpressionSyntax index) {
				// Compile the receiver and the index exactly once. Re-compiling the index
				// expression for the read and the write would invoke side-effecting indexers
				// (and expressions such as array[nextIndex()]) twice.
				var address = CompileIndexAddress(index, out var element, forWrite: true);
				if (element is null) return CompileExpression(assignment.Value);

				if (assignment.OperatorKind == SyntaxKind.EqualsToken) {
					var value = CompileExpression(assignment.Value, element.LowType, element.Union, element.Key, element);
					RequireCompatible(assignment.Value.Span, element, value);
					if (value.OwnedByUsing)
						Error(assignment.Value.Span, "A resource owned by using cannot escape into array/span storage.");
					if (value.BorrowsLocalStorage)
						Error(assignment.Value.Span, "A checked reference to local storage cannot escape into array/span storage.");
					StoreElementAtAddress(address, element, value);
					return value;
				}

				var operation = assignment.OperatorKind switch {
					SyntaxKind.PlusEqualsToken => CyberLowOp.Add,
					SyntaxKind.MinusEqualsToken => CyberLowOp.Sub,
					SyntaxKind.StarEqualsToken => CyberLowOp.Mul,
					SyntaxKind.SlashEqualsToken => CyberLowOp.Div,
					SyntaxKind.PercentEqualsToken => CyberLowOp.Rem,
					SyntaxKind.AmpersandEqualsToken => CyberLowOp.BitAnd,
					SyntaxKind.PipeEqualsToken => CyberLowOp.BitOr,
					SyntaxKind.CaretEqualsToken => CyberLowOp.BitXor,
					SyntaxKind.LessLessEqualsToken => CyberLowOp.Shl,
					SyntaxKind.GreaterGreaterEqualsToken => CyberLowOp.Shr,
					_ => (CyberLowOp?)null
				};
				if (operation is null) {
					Error(assignment.Span, $"Assignment operator {assignment.OperatorKind} is not supported for indexed storage.");
					return CompileExpression(assignment.Value);
				}
				if (element.Union is not null || element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union }) {
					Error(assignment.Span, "Compound indexed assignment requires a scalar numeric element, not a union or C ABI aggregate.");
					return CompileExpression(assignment.Value);
				}
				var requiresInteger = operation is CyberLowOp.BitAnd or CyberLowOp.BitOr or CyberLowOp.BitXor or CyberLowOp.Shl or CyberLowOp.Shr;
				if (requiresInteger ? !IsInteger(element.LowType) : !IsNumeric(element.LowType)) {
					Error(assignment.Span, $"Assignment operator {assignment.OperatorKind} requires {(requiresInteger ? "integer" : "numeric")} indexed elements, got '{element.Key}'.");
					return CompileExpression(assignment.Value);
				}

				// Read the original value before evaluating the RHS, as with all ordinary
				// compound assignments. A single address is used for both Load and Store.
				var previous = Allocate(element.LowType);
				Emit(CyberLowInstruction.Load(previous, address));
				var indexedRhs = CompileExpression(assignment.Value, element.LowType, element.Union, element.Key, element);
				RequireCompatible(assignment.Value.Span, element, indexedRhs);
				var updated = Allocate(element.LowType);
				GuardCheckedArithmetic(operation.Value, previous, indexedRhs.ValueId, element.LowType, assignment.Span);
				Emit(CyberLowInstruction.Binary(operation.Value, updated, previous, indexedRhs.ValueId));
				Emit(CyberLowInstruction.Store(address, updated));
				return FromResolvedType(updated, element);
			}

			if (assignment.Target is MemberAccessExpressionSyntax member) {
				if (member.NullConditional) {
					Error(member.Span, "Assignment through '?.' is not allowed.");
					return CompileExpression(assignment.Value);
				}
				// Static/module globals (Counter.Value and importAlias.value) are
				// addressable slots, not fields on a runtime `Counter` object.
				// Resolve before compiling the member receiver to avoid Unknown name.
				var qualifiedGlobalName = GetStaticCallableName(member);
				var hasLocalReceiver = member.Target is NameExpressionSyntax receiverName
					&& FindLocal(receiverName.Name) is not null;
				if (qualifiedGlobalName is not null && !hasLocalReceiver) {
					string? globalOwner = null;
					if (_compilation.TryResolveAliasedName(_symbol.FilePath, qualifiedGlobalName,
						out var resolvedGlobalName, out globalOwner, out var aliasError)) {
						if (aliasError is not null) {
							Error(member.Span, aliasError);
							return CompileExpression(assignment.Value);
						}
						qualifiedGlobalName = resolvedGlobalName;
					}
					if (_compilation.TryGetRuntimeGlobal(qualifiedGlobalName, _symbol.FilePath, out var staticGlobal, globalOwner))
						return AssignRuntimeGlobal(staticGlobal, assignment);
				}
				var receiver = CompileExpression(member.Target);
				if (receiver.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAggregate) {
					if (receiver.IsReadonlyReference)
						Error(assignment.Span, "Cannot mutate fields of an immutable C aggregate global.");
					var cField = cAggregate.FindField(member.Member);
					if (cField is null) {
						Error(member.Span, $"C ABI type '{cAggregate.Key}' has no field named '{member.Member}'.");
						return CompileExpression(assignment.Value);
					}
					if (assignment.OperatorKind != SyntaxKind.EqualsToken) {
						Error(assignment.Span, "Compound assignment to C ABI fields is not lowered yet; use an explicit assignment.");
						return CompileExpression(assignment.Value);
					}
					if (cField.InlineArrayLength > 0 || cField.Type.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union }) {
						Error(assignment.Span, $"C ABI aggregate/inline-array field '{cAggregate.Key}.{cField.Name}' must be initialized through its fields/elements, not assigned as a scalar.");
						return CompileExpression(assignment.Value);
					}
					var cValue = CompileExpression(assignment.Value, cField.Type.LowType, cField.Type.Union, cField.Type.Key, cField.Type);
					RequireCompatible(assignment.Value.Span, cField.Type, cValue);
					var cAddress = PointerAt(receiver.ValueId, cField.Offset);
					Emit(CyberLowInstruction.Store(cAddress, cValue.ValueId));
					return cValue;
				}
				if (receiver.ObjectType is null) {
					Error(member.Span, "Member assignment requires an object or [Layout(.C)] aggregate receiver.");
					return CompileExpression(assignment.Value);
				}
				if (receiver.IsNullable)
					EmitNonNullCheck(receiver, member.Span, $"Field assignment '{receiver.ObjectType.Key}.{member.Member}' used a null receiver.");
				var field = receiver.ObjectType.FindField(member.Member);
				if (field is null) {
					var setter = _compilation.FindPropertySetter(receiver.ObjectType, member.Member);
					if (setter is null) {
						if (_compilation.FindPropertyGetter(receiver.ObjectType, member.Member) is not null)
							Error(member.Span, $"Property '{receiver.ObjectType.Key}.{member.Member}' is read-only.");
						else
							Error(member.Span, $"Object type '{receiver.ObjectType.Key}' has no field/property named '{member.Member}'.");
						return CompileExpression(assignment.Value);
					}

					var propertyType = setter.ParameterSemanticTypes[0];
					ExpressionValue propertyValue;
					if (assignment.OperatorKind == SyntaxKind.EqualsToken) {
						propertyValue = CompileExpression(assignment.Value, propertyType.LowType, propertyType.Union, propertyType.Key, propertyType);
						RequireCompatible(assignment.Value.Span, propertyType, propertyValue);
					}
					else {
						var getter = _compilation.FindPropertyGetter(receiver.ObjectType, member.Member);
						if (getter is null) {
							Error(assignment.Span, $"Compound assignment requires readable property '{receiver.ObjectType.Key}.{member.Member}'.");
							return CompileExpression(assignment.Value);
						}
						var leftValue = InvokePropertyAccessor(receiver, getter, Array.Empty<ExpressionSyntax>(), member.Span);
						var rightValue = CompileExpression(assignment.Value, propertyType.LowType, propertyType.Union, propertyType.Key, propertyType);
						RequireCompatible(assignment.Value.Span, propertyType, rightValue);
						var propertyOp = assignment.OperatorKind switch {
							SyntaxKind.PlusEqualsToken => CyberLowOp.Add,
							SyntaxKind.MinusEqualsToken => CyberLowOp.Sub,
							SyntaxKind.StarEqualsToken => CyberLowOp.Mul,
							SyntaxKind.SlashEqualsToken => CyberLowOp.Div,
							SyntaxKind.PercentEqualsToken => CyberLowOp.Rem,
							SyntaxKind.AmpersandEqualsToken => CyberLowOp.BitAnd,
							SyntaxKind.PipeEqualsToken => CyberLowOp.BitOr,
							SyntaxKind.CaretEqualsToken => CyberLowOp.BitXor,
							SyntaxKind.LessLessEqualsToken => CyberLowOp.Shl,
							SyntaxKind.GreaterGreaterEqualsToken => CyberLowOp.Shr,
							_ => (CyberLowOp?)null
						};
						if (propertyOp is null) {
							Error(assignment.Span, $"Assignment operator {assignment.OperatorKind} is not lowered for computed properties.");
							return leftValue;
						}
						var computed = Allocate(propertyType.LowType);
						GuardCheckedArithmetic(propertyOp.Value, leftValue.ValueId, rightValue.ValueId, propertyType.LowType, assignment.Span);
						Emit(CyberLowInstruction.Binary(propertyOp.Value, computed, leftValue.ValueId, rightValue.ValueId));
						propertyValue = new ExpressionValue(
							computed, propertyType.LowType, propertyType.Key, propertyType.Union, propertyType.AwaitedType,
							propertyType.ElementType, propertyType.TupleElements, propertyType.IsReference, propertyType.IsReadonlyReference,
							propertyType.IsNullable, propertyType.ObjectType);
					}

					if (propertyValue.OwnedByUsing)
						Error(assignment.Value.Span, $"Property '{receiver.ObjectType.Key}.{member.Member}' cannot capture a resource owned by using.");
					if (propertyValue.BorrowsLocalStorage)
						Error(assignment.Value.Span, $"Property '{receiver.ObjectType.Key}.{member.Member}' cannot capture a checked reference to local storage.");
					InvokePropertyAccessor(receiver, setter, new[] { assignment.Value }, assignment.Span, new[] { propertyValue });
					return propertyValue;
				}
				if (!field.Mutable && !_symbol.IsConstructor)
					Error(member.Span, $"{(field.IsProperty ? "Auto-property" : "Field")} '{field.DeclaringType}.{field.Name}' is readonly outside its constructor.");

				var address = PointerAt(receiver.ValueId, field.Offset);
				if (assignment.OperatorKind == SyntaxKind.EqualsToken) {
					var value = CompileExpression(assignment.Value, field.Type.LowType, field.Type.Union, field.Type.Key, field.Type);
					RequireCompatible(assignment.Value.Span, field.Type, value);
					if (value.OwnedByUsing)
						Error(assignment.Value.Span, $"Field '{field.DeclaringType}.{field.Name}' cannot capture a resource owned by using.");
					if (value.BorrowsLocalStorage)
						Error(assignment.Value.Span, $"Field '{field.DeclaringType}.{field.Name}' cannot capture a checked reference to local storage.");
					Emit(CyberLowInstruction.Store(address, value.ValueId));
					return value;
				}

				if (field.Type.Union is not null) {
					Error(assignment.Span, "Compound assignment is not defined for union enum fields.");
					return LoadAt(receiver.ValueId, field.Offset, field.Type.LowType, field.Type.Key, field.Type.Union, field.Type);
				}
				var lhsField = LoadAt(receiver.ValueId, field.Offset, field.Type.LowType, field.Type.Key, field.Type.Union, field.Type);
				var rhsField = CompileExpression(assignment.Value, field.Type.LowType, field.Type.Union, field.Type.Key, field.Type);
				RequireCompatible(assignment.Value.Span, field.Type, rhsField);
				var fieldOp = assignment.OperatorKind switch {
					SyntaxKind.PlusEqualsToken => CyberLowOp.Add,
					SyntaxKind.MinusEqualsToken => CyberLowOp.Sub,
					SyntaxKind.StarEqualsToken => CyberLowOp.Mul,
					SyntaxKind.SlashEqualsToken => CyberLowOp.Div,
					SyntaxKind.PercentEqualsToken => CyberLowOp.Rem,
					SyntaxKind.AmpersandEqualsToken => CyberLowOp.BitAnd,
					SyntaxKind.PipeEqualsToken => CyberLowOp.BitOr,
					SyntaxKind.CaretEqualsToken => CyberLowOp.BitXor,
					SyntaxKind.LessLessEqualsToken => CyberLowOp.Shl,
					SyntaxKind.GreaterGreaterEqualsToken => CyberLowOp.Shr,
					_ => (CyberLowOp?)null
				};
				if (fieldOp is null) {
					Error(assignment.Span, $"Assignment operator {assignment.OperatorKind} is not lowered for fields.");
					return lhsField;
				}
				var resultField = Allocate(field.Type.LowType);
				GuardCheckedArithmetic(fieldOp.Value, lhsField.ValueId, rhsField.ValueId, field.Type.LowType, assignment.Span);
				Emit(CyberLowInstruction.Binary(fieldOp.Value, resultField, lhsField.ValueId, rhsField.ValueId));
				Emit(CyberLowInstruction.Store(address, resultField));
				return FromResolvedType(resultField, field.Type);
			}

			if (assignment.Target is NameExpressionSyntax globalName
				&& FindLocal(globalName.Name) is null
				&& _compilation.TryGetRuntimeGlobal(globalName.Name, _symbol.FilePath, out var globalSymbol))
				return AssignRuntimeGlobal(globalSymbol, assignment);

			if (assignment.Target is not NameExpressionSyntax name) {
				Error(assignment.Span, "Assignment currently supports local names, object fields, and collection indexers in this compiler stage.");
				return CompileExpression(assignment.Value);
			}

			var local = FindLocal(name.Name);
			if (local is null) {
				if (_compilation.TryGetModuleConstant(name.Name, out _))
					Error(name.Span, $"Compile-time constant '{name.Name}' is immutable and cannot be assigned.");
				else
					Error(name.Span, UnknownLocalMessage(name.Name));
				return CompileExpression(assignment.Value);
			}
			if (!local.Mutable || local.ReadonlyAlias)
				Error(assignment.Span, $"Local/reference '{name.Name}' is readonly.");
			if (local.OwnedByUsing)
				Error(assignment.Span, $"Local '{name.Name}' is owned by using and cannot be reassigned; deterministic cleanup owns its original resource for the full scope.");

			if (assignment.OperatorKind == SyntaxKind.EqualsToken) {
				var value = CompileExpression(assignment.Value, local.Type, local.Union, local.TypeKey, local.SemanticType);
				RequireCompatible(assignment.Span, local.SemanticType, value);
				if (value.OwnedByUsing)
					Error(assignment.Value.Span, "A resource owned by using cannot be copied into another local because that would create an independently deletable alias.");
				if (local.IsIndirect)
					Emit(CyberLowInstruction.Store(local.AddressId, value.ValueId));
				else
					Emit(CyberLowInstruction.Move(local.ValueId, value.ValueId));
				local.DefinitelyAssigned = true;
				local.Moved = false;
				local.BorrowsLocalStorage = value.BorrowsLocalStorage;
				_flowNonNull.Remove(name.Name);
				_flowIntegerRanges.Remove(name.Name);
				SetIntegerRangeFromExpression(name.Name, local.Type, assignment.Value);
				if (local.SemanticType.IsNullable && value.TypeKey != "null" && !value.IsNullable)
					_flowNonNull.Add(name.Name);
				return local.IsIndirect
					? LoadAt(local.AddressId, 0, local.Type, local.TypeKey, local.Union, local.SemanticType)
					: new ExpressionValue(local.ValueId, local.Type, local.TypeKey, local.Union, local.SemanticType.AwaitedType, local.SemanticType.ElementType, local.SemanticType.TupleElements, local.SemanticType.IsReference, local.SemanticType.IsReadonlyReference, local.SemanticType.IsNullable, local.SemanticType.ObjectType, local.BorrowsLocalStorage);
			}

			if (local.Union is not null) {
				Error(assignment.Span, "Compound assignment is not defined for union enum values.");
				return new ExpressionValue(local.ValueId, local.Type, local.TypeKey, local.Union, local.SemanticType.AwaitedType, local.SemanticType.ElementType, local.SemanticType.TupleElements);
			}

			var lhs = local.IsIndirect ? LoadAt(local.AddressId, 0, local.Type, local.TypeKey, local.Union) : new ExpressionValue(local.ValueId, local.Type, local.TypeKey, local.Union);
			var rhs = CompileExpression(assignment.Value, local.Type);
			RequireSameType(assignment.Span, local.Type, rhs.Type);
			var op = assignment.OperatorKind switch {
				SyntaxKind.PlusEqualsToken => CyberLowOp.Add,
				SyntaxKind.MinusEqualsToken => CyberLowOp.Sub,
				SyntaxKind.StarEqualsToken => CyberLowOp.Mul,
				SyntaxKind.SlashEqualsToken => CyberLowOp.Div,
				SyntaxKind.PercentEqualsToken => CyberLowOp.Rem,
				SyntaxKind.AmpersandEqualsToken => CyberLowOp.BitAnd,
				SyntaxKind.PipeEqualsToken => CyberLowOp.BitOr,
				SyntaxKind.CaretEqualsToken => CyberLowOp.BitXor,
				SyntaxKind.LessLessEqualsToken => CyberLowOp.Shl,
				SyntaxKind.GreaterGreaterEqualsToken => CyberLowOp.Shr,
				_ => (CyberLowOp?)null
			};
			if (op is null) {
				Error(assignment.Span, $"Assignment operator {assignment.OperatorKind} is not lowered.");
				return new ExpressionValue(local.ValueId, local.Type, local.TypeKey);
			}

			var result = Allocate(local.Type);
			GuardCheckedArithmetic(op.Value, lhs.ValueId, rhs.ValueId, local.Type, assignment.Span);
			Emit(CyberLowInstruction.Binary(op.Value, result, lhs.ValueId, rhs.ValueId));
			if (local.IsIndirect) Emit(CyberLowInstruction.Store(local.AddressId, result));
			else Emit(CyberLowInstruction.Move(local.ValueId, result));
			local.DefinitelyAssigned = true;
			_flowIntegerRanges.Remove(name.Name);
			return local.IsIndirect ? LoadAt(local.AddressId, 0, local.Type, local.TypeKey, local.Union) : new ExpressionValue(local.ValueId, local.Type, local.TypeKey);
		}

		private ExpressionValue CompileCall(
			CallExpressionSyntax call,
			UnionSpecialization? expectedUnion = null,
			string? expectedTypeKey = null,
			ResolvedType? expectedSemanticType = null) {
			if (TryCompileNativeMemoryIntrinsicCall(call, out var memoryBuiltin))
				return memoryBuiltin;
			if (TryCompileCAbiTypeQuery(call, out var cAbiQuery))
				return cAbiQuery;
			if (TryCompileFfiBuiltinCall(call, out var ffiBuiltin))
				return ffiBuiltin;

			if (call.Target is ContextualNameExpressionSyntax contextual)
				return CompileUnionVariantConstruction(contextual.Name, call.Arguments, call.Span, expectedUnion, expectedTypeKey);

			if (call.Target is MemberAccessExpressionSyntax member
				&& !member.NullConditional
				&& member.Target is NameExpressionSyntax owner) {
				var union = expectedUnion is not null
					&& string.Equals(expectedUnion.Template.Declaration.Name, owner.Name, StringComparison.Ordinal)
						? expectedUnion
						: _compilation.TryResolveNonGenericUnion(_symbol.FilePath, owner.Name, call.Span);
				if (union is not null && union.FindVariant(member.Member) is not null)
					return CompileUnionVariantConstruction(member.Member, call.Arguments, call.Span, union, expectedTypeKey ?? union.Key);
			}

			if (call.Target is MemberAccessExpressionSyntax objectMember && !objectMember.NullConditional
				&& !_compilation.IsModuleAliasReference(_symbol.FilePath, GetStaticCallableName(call.Target))) {
				var mayBeInstance = objectMember.Target is not NameExpressionSyntax targetName || FindLocal(targetName.Name) is not null;
				if (mayBeInstance) {
					var receiver = CompileExpression(objectMember.Target);
					if (receiver.ObjectType is not null) {
						// A field whose semantic type is fn*(...) is a callable value, not an
						// instance method. Resolve it before method dispatch. This is required
						// by Vulkan/OpenGL-style dispatch tables and ordinary callback objects.
						var field = receiver.ObjectType.FindField(objectMember.Member);
						if (field?.Type.FunctionPointer is { } fieldSignature) {
							var pointerValue = LoadAt(receiver.ValueId, field.Offset, field.Type.LowType, field.Type.Key, field.Type.Union, field.Type);
							return CompileIndirectFunctionPointerCall(call, pointerValue, fieldSignature, $"function pointer member '{objectMember.Member}'");
						}
						return CompileObjectMethodCall(receiver, objectMember, call.Arguments, call.Span, call.TypeArguments);
					}
				}
			}

			if (call.Target is NameExpressionSyntax indirectName) {
				var indirectLocal = FindLocal(indirectName.Name);
				if (indirectLocal?.SemanticType.FunctionPointer is { } signature) {
					var target = CompileName(new NameExpressionSyntax(indirectLocal.Name, call.Target.Span));
					return CompileIndirectFunctionPointerCall(call, target, signature, $"function pointer '{indirectLocal.Name}'");
				}
			}

			// Resolve language/runtime member builtins before probing C ABI function-pointer fields.
			// The probe below compiles the member access itself; doing that first would emit a
			// spurious enum/static-member diagnostic for valid collection calls such as
			// values.asSpan(), values.iter(), iterator.hasNext() and iterator.next().
			if (TryCompileRuntimeBuiltinCall(call, expectedSemanticType, out var runtimeBuiltin))
				return runtimeBuiltin;

			// Function pointers stored in C ABI dispatch-table fields are callable directly:
			//     device.vkQueueSubmit(queue, ...);
			// This is essential for generated Vulkan per-instance/per-device dispatch tables.
			if (call.Target is MemberAccessExpressionSyntax pointerMember && !pointerMember.NullConditional
				&& !_compilation.IsModuleAliasReference(_symbol.FilePath, GetStaticCallableName(call.Target))) {
				var mayBeValueMember = pointerMember.Target is not NameExpressionSyntax pointerOwner
					|| FindLocal(pointerOwner.Name) is not null;
				if (mayBeValueMember) {
					var pointerValue = CompileExpression(call.Target);
					if (pointerValue.FunctionPointer is { } memberSignature)
						return CompileIndirectFunctionPointerCall(call, pointerValue, memberSignature, $"function pointer member '{pointerMember.Member}'");
				}
			}

			var callableName = GetStaticCallableName(call.Target);
			string? callableOwner = null;
			if (callableName is not null
				&& _compilation.TryResolveAliasedName(_symbol.FilePath, callableName, out var scopedCallable, out callableOwner, out var aliasError)) {
				if (aliasError is not null) {
					Error(call.Target.Span, aliasError);
					return EmitConstant(CyberLowValue.I32(0));
				}
				callableName = scopedCallable;
			}
			if (callableName is null) {
				Error(call.Span, "Function calls currently support project/static functions and contextual union variants such as .Ok(value).");
				return EmitConstant(CyberLowValue.I32(0));
			}

			var throughStaticAlias = TryCanonicalizeStaticAlias(ref callableName, callableOwner, call.Target.Span);

			var explicitTypeArguments = ResolveExplicitGenericTypeArguments(call.TypeArguments, call.Span);
			if (call.TypeArguments is not null && explicitTypeArguments is null)
				return EmitConstant(CyberLowValue.I32(0));

			// Scoped Cyber implementations take precedence over unrelated host-import
			// overload tables. The host ABI still retains its existing lookup path.
			var hasScopedCyberBody = callableOwner is not null
				&& _compilation.FindFunctions(callableName).Any(candidate => CyberPath.Comparer.Equals(candidate.FilePath, callableOwner));
			if (!hasScopedCyberBody && _compilation._hostFunctionOverloadsByName.TryGetValue(callableName, out var hostOverloads)) {
				if (explicitTypeArguments is not null) {
					Error(call.Span, $"Imported function '{callableName}' is not generic.");
					return EmitConstant(CyberLowValue.I32(0));
				}
				var hostFunction = ResolveHostOverload(callableName, hostOverloads, call.Arguments, call.Span);
				if (hostFunction is not null)
					return CompileHostCall(call, hostFunction);
				return EmitConstant(CyberLowValue.I32(0));
			}

			var availableFunctions = _compilation.FindFunctions(callableName);
			if (throughStaticAlias)
				availableFunctions = availableFunctions.Where(candidate => candidate.ReceiverType is null).ToArray();
			if (callableOwner is not null)
				availableFunctions = availableFunctions.Where(candidate => CyberPath.Comparer.Equals(candidate.FilePath, callableOwner)
					&& CyberLowCompilation.IsVisibleThroughModuleAlias(candidate.Declaration.Modifiers)).ToArray();
			else if (availableFunctions.Count > 1) {
				// An unqualified call from within a module prefers declarations
				// from that very module. Other modules remain accessible via aliases.
				var localFunctions = availableFunctions.Where(candidate => CyberPath.Comparer.Equals(candidate.FilePath, _symbol.FilePath)).ToArray();
				if (localFunctions.Length != 0) availableFunctions = localFunctions;
			}
			_compilation._genericFunctionsByName.TryGetValue(callableName, out var allGenericTemplates);
			var genericTemplates = allGenericTemplates is null
				? Array.Empty<GenericFunctionTemplate>()
				: (callableOwner is null ? allGenericTemplates.ToArray() : allGenericTemplates.Where(template => CyberPath.Comparer.Equals(template.FilePath, callableOwner)
					&& CyberLowCompilation.IsVisibleThroughModuleAlias(template.Declaration.Modifiers)).ToArray());
			if (throughStaticAlias)
				genericTemplates = genericTemplates.Where(template => template.ReceiverType is null).ToArray();
			if (callableOwner is null && genericTemplates.Length > 1) {
				var localTemplates = genericTemplates.Where(template => CyberPath.Comparer.Equals(template.FilePath, _symbol.FilePath)).ToArray();
				if (localTemplates.Length != 0) genericTemplates = localTemplates;
			}
			var hasGenericOverloads = genericTemplates.Length != 0;
			// Indexed values have a concrete type once their normal lvalue/rvalue
			// lowering completes. For eligible value-only calls, bind arguments once
			// in source order instead of relying solely on the syntax-only estimator.
			ExpressionValue[]? precompiledArguments = explicitTypeArguments is null && !hasGenericOverloads
				? BindIndexedOverloadArguments(availableFunctions, call.Arguments)
				: null;
			var function = explicitTypeArguments is null
				? ResolveFunctionOverload(callableName, availableFunctions, call.Arguments, call.Span,
					reportNoMatch: !hasGenericOverloads, boundArguments: precompiledArguments)
				: null;
			if (function is null && hasGenericOverloads) {
				var arityMatches = genericTemplates.Where(template =>
					template.ReceiverType is null
					&& template.Declaration.Parameters.Count == call.Arguments.Count
					&& (explicitTypeArguments is null || template.Declaration.TypeParameters.Count == explicitTypeArguments.Length)).ToArray();
				if (arityMatches.Length != 0) {
					if (explicitTypeArguments is not null) {
						var selected = ResolveExplicitGenericOverload(callableName, arityMatches, call.Arguments, call.Span, explicitTypeArguments);
						if (selected is not null)
							function = _compilation.InstantiateGenericFunction(selected.Value.Template, selected.Value.ParameterTypes, call.Span, explicitTypeArguments);
					}
					else {
						precompiledArguments = call.Arguments.Select(argument => CompileExpression(argument)).ToArray();
						var argumentTypes = precompiledArguments.Select(argument => argument.SemanticType).ToArray();
						var selectedTemplate = ResolveGenericOverload(callableName, arityMatches, argumentTypes, call.Span);
						if (selectedTemplate is not null)
							function = _compilation.InstantiateGenericFunction(selectedTemplate, argumentTypes, call.Span);
					}
				}
			}
			if (function is null) {
				if (explicitTypeArguments is not null && !hasGenericOverloads)
					Error(call.Span, $"Function '{callableName}' is not generic.");
				else if (availableFunctions.Count == 0 && !hasGenericOverloads)
					Error(call.Target.Span, UnknownFunctionMessage(callableName));
				return EmitConstant(CyberLowValue.I32(0));
			}

			return InvokeFunction(function, call.Arguments, call.Span, receiver: null, precompiledArguments);
		}

		private FunctionSymbol? ResolveFunctionOverload(
			string name,
			IReadOnlyList<FunctionSymbol> candidates,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan span,
			bool reportNoMatch = true,
			ExpressionValue[]? boundArguments = null) {
			if (candidates.Count == 0) return null;
			var ranked = candidates
				.Where(candidate => candidate.Declaration.Parameters.Count == arguments.Count)
				.Select(candidate => (Candidate: candidate, Score: ScoreOverload(arguments, candidate.ParameterSemanticTypes, candidate.ParameterPassingModes, boundArguments)))
				.Where(item => item.Score < int.MaxValue)
				.OrderBy(item => item.Score)
				.ThenBy(item => item.Candidate.Name, StringComparer.Ordinal)
				.ToArray();

			if (ranked.Length == 0) {
				if (reportNoMatch) {
					var available = string.Join(", ", candidates.Select(DescribeOverload));
					var actualTypes = boundArguments is null ? string.Empty :
						$" Bound argument types: ({string.Join(", ", boundArguments.Select(value => value.SemanticType.Key))}).";
					Error(span, $"No overload of '{name}' matches the supplied arguments. Available: {available}.{actualTypes}");
				}
				return null;
			}
			if (ranked.Length > 1 && ranked[0].Score == ranked[1].Score) {
				var best = ranked.Where(item => item.Score == ranked[0].Score).Select(item => DescribeOverload(item.Candidate));
				var argumentTypes = string.Join(", ", arguments.Select((argument, i) =>
					boundArguments is not null ? boundArguments[i].SemanticType.Key :
					TryInferOverloadExpressionType(argument)?.Key ?? $"unknown:{argument.GetType().Name}"));
				Error(span, $"Call to '{name}' is ambiguous between: {string.Join(", ", best)}. Use an explicit cast or a suffixed numeric literal to select an overload. Argument types: ({argumentTypes}).");
				return null;
			}
			return ranked[0].Candidate;
		}

		private ResolvedType[]? ResolveExplicitGenericTypeArguments(IReadOnlyList<TypeSyntax>? syntax, TextSpan span) {
			if (syntax is null) return null;
			var result = new ResolvedType[syntax.Count];
			for (var i = 0; i < syntax.Count; i++) {
				var resolved = _compilation.ResolveSemanticType(_symbol.FilePath, syntax[i], allowVoid: false, _symbol.TypeSubstitutions);
				if (resolved is null) {
					Error(span, $"Cannot resolve explicit generic type argument #{i + 1}.");
					return null;
				}
				result[i] = resolved;
			}
			return result;
		}

		private (GenericFunctionTemplate Template, ResolvedType[] ParameterTypes)? ResolveExplicitGenericOverload(
			string name,
			IReadOnlyList<GenericFunctionTemplate> candidates,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan span,
			ResolvedType[] explicitTypeArguments) {
			var ranked = new List<(GenericFunctionTemplate Template, ResolvedType[] ParameterTypes, int Score)>();
			foreach (var candidate in candidates) {
				if (candidate.Declaration.TypeParameters.Count != explicitTypeArguments.Length
					|| candidate.Declaration.Parameters.Count != arguments.Count)
					continue;

				var substitutions = new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
				for (var i = 0; i < candidate.Declaration.TypeParameters.Count; i++)
					substitutions[candidate.Declaration.TypeParameters[i]] = explicitTypeArguments[i];

				var parameterTypes = new ResolvedType[candidate.Declaration.Parameters.Count];
				var valid = true;
				for (var i = 0; i < parameterTypes.Length; i++) {
					var resolved = _compilation.ResolveSemanticType(candidate.FilePath, candidate.Declaration.Parameters[i].Type, allowVoid: false, substitutions);
					if (resolved is null) { valid = false; break; }
					parameterTypes[i] = resolved;
				}
				if (!valid) continue;

				var passingModes = candidate.Declaration.Parameters.Select(parameter => parameter.PassingMode).ToArray();
				var score = ScoreOverload(arguments, parameterTypes, passingModes);
				if (score != int.MaxValue) ranked.Add((candidate, parameterTypes, score));
			}

			if (ranked.Count == 0) {
				Error(span, $"No generic overload of '{name}' matches the supplied explicit type arguments and values.");
				return null;
			}

			var ordered = ranked.OrderBy(item => item.Score)
				.ThenBy(item => _compilation.GenericDeclarationShape(item.Template.FilePath, item.Template.Declaration), StringComparer.Ordinal)
				.ToArray();
			if (ordered.Length > 1 && ordered[0].Score == ordered[1].Score) {
				var best = ordered.Where(item => item.Score == ordered[0].Score)
					.Select(item => name + _compilation.GenericDeclarationShape(item.Template.FilePath, item.Template.Declaration));
				Error(span, $"Generic call to '{name}' is ambiguous between: {string.Join(", ", best)}.");
				return null;
			}

			return (ordered[0].Template, ordered[0].ParameterTypes);
		}

		private GenericFunctionTemplate? ResolveGenericOverload(
			string name,
			IReadOnlyList<GenericFunctionTemplate> candidates,
			ResolvedType[] argumentTypes,
			TextSpan span,
			IReadOnlyList<ResolvedType>? explicitTypeArguments = null) {
			var ranked = new List<(GenericFunctionTemplate Candidate, int Score)>();
			foreach (var candidate in candidates) {
				var typeParameters = new HashSet<string>(candidate.Declaration.TypeParameters, StringComparer.Ordinal);
				var score = 0;
				var viable = candidate.Declaration.Parameters.Count == argumentTypes.Length
					&& (explicitTypeArguments is null || candidate.Declaration.TypeParameters.Count == explicitTypeArguments.Count);
				Dictionary<string, ResolvedType>? explicitSubstitutions = null;
				if (viable && explicitTypeArguments is not null) {
					explicitSubstitutions = new Dictionary<string, ResolvedType>(StringComparer.Ordinal);
					for (var i = 0; i < candidate.Declaration.TypeParameters.Count; i++)
						explicitSubstitutions[candidate.Declaration.TypeParameters[i]] = explicitTypeArguments[i];
				}
				for (var i = 0; viable && i < argumentTypes.Length; i++) {
					int part;
					if (explicitSubstitutions is null) {
						part = ScoreGenericParameter(candidate.Declaration.Parameters[i].Type, argumentTypes[i], typeParameters);
					}
					else {
						var concrete = _compilation.ResolveSemanticType(candidate.FilePath, candidate.Declaration.Parameters[i].Type, allowVoid: false, explicitSubstitutions);
						part = concrete is null ? int.MaxValue : ScoreTypeCompatibility(argumentTypes[i], concrete);
					}
					if (part == int.MaxValue) viable = false;
					else score = checked(score + part);
				}
				if (viable) ranked.Add((candidate, score));
			}

			if (ranked.Count == 0) {
				Error(span, $"No generic overload of '{name}' matches the supplied argument types.");
				return null;
			}
			var ordered = ranked.OrderBy(item => item.Score)
				.ThenBy(item => _compilation.GenericDeclarationShape(item.Candidate.FilePath, item.Candidate.Declaration), StringComparer.Ordinal)
				.ToArray();
			if (ordered.Length > 1 && ordered[0].Score == ordered[1].Score) {
				var best = ordered.Where(item => item.Score == ordered[0].Score)
					.Select(item => name + _compilation.GenericDeclarationShape(item.Candidate.FilePath, item.Candidate.Declaration));
				Error(span, $"Generic call to '{name}' is ambiguous between: {string.Join(", ", best)}.");
				return null;
			}
			return ordered[0].Candidate;
		}

		private int ScoreGenericParameter(TypeSyntax syntax, ResolvedType actual, IReadOnlySet<string> typeParameters) {
			if (syntax is NamedTypeSyntax { TypeArguments.Count: 0 } named && typeParameters.Contains(named.Name))
				return 5; // generic catch-all loses to a concrete parameter type

			if (syntax is NamedTypeSyntax { Name: "Task", TypeArguments.Count: 1 } task && actual.AwaitedType is not null)
				return ScoreGenericParameter(task.TypeArguments[0], actual.AwaitedType, typeParameters);

			if (syntax is PointerTypeSyntax pointer && actual.LowType == CyberLowType.Ptr && actual.ElementType is not null)
				return ScoreGenericParameter(pointer.ElementType, actual.ElementType, typeParameters);

			if (syntax is ReferenceTypeSyntax reference && actual.IsReference && actual.ElementType is not null)
				return ScoreGenericParameter(reference.ElementType, actual.ElementType, typeParameters);

			if (syntax is NullableTypeSyntax nullable) {
				if (!actual.IsNullable) return int.MaxValue;
				var nonNullableKey = actual.Key.EndsWith('?') ? actual.Key[..^1] : actual.Key;
				var stripped = actual with { Key = nonNullableKey, IsNullable = false };
				return ScoreGenericParameter(nullable.ElementType, stripped, typeParameters);
			}

			var concrete = _compilation.ResolveSemanticType(_symbol.FilePath, syntax, allowVoid: false, _symbol.TypeSubstitutions);
			if (concrete is null) return int.MaxValue;
			return ScoreTypeCompatibility(actual, concrete);
		}

		private HostFunctionSymbol? ResolveHostOverload(
			string name,
			IReadOnlyList<HostFunctionSymbol> candidates,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan span) {
			var ranked = candidates
				.Where(candidate => candidate.ParameterTypes.Length == arguments.Count)
				.Select(candidate => (Candidate: candidate, Score: ScoreOverload(arguments, candidate.ParameterTypes, candidate.ParameterPassingModes)))
				.Where(item => item.Score < int.MaxValue)
				.OrderBy(item => item.Score)
				.ThenBy(item => item.Candidate.ImportIndex)
				.ToArray();
			if (ranked.Length == 0) {
				Error(span, $"No imported overload of '{name}' matches the supplied arguments.");
				return null;
			}
			if (ranked.Length > 1 && ranked[0].Score == ranked[1].Score) {
				Error(span, $"Imported overload call '{name}' is ambiguous. Add an explicit cast at the call site.");
				return null;
			}
			return ranked[0].Candidate;
		}

		private int ScoreOverload(
			IReadOnlyList<ExpressionSyntax> arguments,
			ResolvedType[] parameterTypes,
			SyntaxKind?[] passingModes,
			ExpressionValue[]? boundArguments = null) {
			if (arguments.Count != parameterTypes.Length) return int.MaxValue;
			var total = 0;
			for (var i = 0; i < arguments.Count; i++) {
				// Keep literal ranking (including contextually typed literals) intact.
				// Indexed arguments are ranked by their actual value type. Other
				// arguments retain the existing contextual and mode rules.
				var score = boundArguments is not null && passingModes[i] is null
					&& UnwrapOverloadParentheses(arguments[i]) is IndexExpressionSyntax
					? ScoreTypeCompatibility(boundArguments[i].SemanticType, parameterTypes[i])
					: ScoreOverloadArgument(arguments[i], parameterTypes[i], passingModes[i]);
				if (score == int.MaxValue) return int.MaxValue;
				total = checked(total + score);
			}
			return total;
		}

		private int ScoreOverloadArgument(ExpressionSyntax argument, ResolvedType expected, SyntaxKind? requiredMode) {
			var explicitMode = argument is PassingArgumentExpressionSyntax passing ? passing.PassingMode : (SyntaxKind?)null;
			var expression = argument is PassingArgumentExpressionSyntax wrapped ? wrapped.Expression : argument;
			if (requiredMode is null) expression = UnwrapOverloadParentheses(expression);
			if (explicitMode != requiredMode)
				return int.MaxValue;

			if (requiredMode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword) {
				if (expression is not NameExpressionSyntax name || FindLocal(name.Name) is not { } local)
					return int.MaxValue;
				return string.Equals(local.SemanticType.Key, expected.Key, StringComparison.Ordinal) ? 0 : int.MaxValue;
			}

			if (expected.FunctionPointer is not null) {
				var functionExpression = expression is UnaryExpressionSyntax { OperatorKind: SyntaxKind.AmpersandToken } addressOf
					? addressOf.Operand
					: expression;
				var callableName = GetStaticCallableName(functionExpression);
				if (callableName is not null) {
					var functions = _compilation.FindFunctions(callableName);
					if (functions.Count != 0)
						return functions.Any(candidate => RawFunctionPointerRestriction(candidate) is null
							&& FunctionMatchesPointerSignature(candidate, expected.FunctionPointer)) ? 0 : int.MaxValue;
				}
			}

			if (expression is CStringLiteralExpressionSyntax)
				return IsCStringPointerType(expected) ? 0 : int.MaxValue;

			if (expression is LiteralExpressionSyntax literal) {
				if (literal.Value is null)
					return expected.LowType == CyberLowType.Ptr && expected.IsNullable ? 1 : int.MaxValue;
				if (literal.Value is bool)
					return expected.LowType == CyberLowType.Bool ? 0 : int.MaxValue;
				if (literal.Value is string) {
					// A source string literal naturally has the project-level `string` type.
					// Generic encoded String<...> overloads stay viable, but lose to the exact
					// language string overload. This prevents string/string8 alias ambiguity.
					if (expected.LowType == CyberLowType.Ptr && expected.Key == "string") return 0;
					if (expected.LowType == CyberLowType.Ptr && expected.Key.StartsWith("String<", StringComparison.Ordinal)) return 1;
					return IsCStringPointerType(expected) && !IsInterpolatedStringToken(literal.Text)
						? 2
						: int.MaxValue;
				}
				if (literal.Value is char)
					return expected.LowType is CyberLowType.U32 or CyberLowType.U8 or CyberLowType.U16 ? 1 : int.MaxValue;
				if (literal.Value is ulong or double) {
					if (!IsNumeric(expected.LowType)) return int.MaxValue;
					var suffixType = NumericSuffixType(literal.Text);
					if (suffixType is not null)
						return suffixType == expected.LowType ? 0 : int.MaxValue;
					if (literal.Value is double && expected.LowType is not (CyberLowType.F32 or CyberLowType.F64))
						return int.MaxValue;
					if (literal.Value is ulong integer && !IntegerLiteralFits(integer, expected.LowType))
						return int.MaxValue;
					var natural = literal.Value is double ? CyberLowType.F64 : CyberLowType.I32;
					if (natural == expected.LowType) return 0;
					return 2 + NumericConversionDistance(natural, expected.LowType);
				}
			}

			var actual = TryInferOverloadExpressionType(expression);
			if (actual is null) return 20; // keep complex expressions viable, but prefer statically-known matches
			return ScoreTypeCompatibility(actual, expected);
		}

		private ResolvedType? TryInferOverloadExpressionType(ExpressionSyntax expression) {
			return expression switch {
				InterpolatedStringExpressionSyntax => new ResolvedType(CyberLowType.Ptr, "string"),
				CStringLiteralExpressionSyntax => new ResolvedType(CyberLowType.Ptr, "char8*", ElementType: new ResolvedType(CyberLowType.U8, "char8")),
				LiteralExpressionSyntax literal => InferLiteralSemanticType(literal),
				ArrayLiteralExpressionSyntax array => InferArrayLiteralSemanticType(array),
				OverflowModeExpressionSyntax overflowMode => TryInferOverloadExpressionType(overflowMode.Expression),
				ParenthesizedExpressionSyntax parenthesized => TryInferOverloadExpressionType(parenthesized.Expression),
				PassingArgumentExpressionSyntax passing => TryInferOverloadExpressionType(passing.Expression),
				NameExpressionSyntax name => FindLocal(name.Name)?.SemanticType
					?? (_compilation.TryGetRuntimeGlobal(name.Name, _symbol.FilePath, out var global) ? global.Type : null),
				CastExpressionSyntax cast => _compilation.ResolveSemanticType(_symbol.FilePath, cast.TargetType, allowVoid: false, _symbol.TypeSubstitutions),
				NewExpressionSyntax @new => _compilation.ResolveSemanticType(_symbol.FilePath, @new.Type, allowVoid: false, _symbol.TypeSubstitutions),
				IndexExpressionSyntax index => TryInferIndexElementType(index),
				MemberAccessExpressionSyntax member => TryInferOverloadMemberType(member),
				BinaryExpressionSyntax binary => TryInferOverloadBinaryType(binary),
				ConditionalExpressionSyntax conditional => TryInferOverloadConditionalType(conditional),
				CallExpressionSyntax call => TryInferCallResultType(call),
				_ => null
			};
		}

		// Mirror CompileIndexAddress's type selection without emitting the receiver,
		// index expression, or indexer call during overload ranking.
		private ResolvedType? TryInferIndexElementType(IndexExpressionSyntax index) {
			if (index.Arguments.Count != 1) return null;
			var target = TryInferOverloadExpressionType(index.Target);
			if (target is null) return null;
			if (target.ObjectType is not null) {
				var indexer = _compilation.FindInstanceMethod(target.ObjectType, "$op_index");
				if (indexer is not null) {
					var result = indexer.CallReturnType;
					return result.IsReference ? result.ElementType : null;
				}
			}
			if (target.LowType != CyberLowType.Ptr || target.ElementType is null) return null;
			if (TryGetInlineArrayLength(target.Key, out _)
				|| (_compilation._project.Language.UsesPointerArrays && IsIndexableCollectionKey(target.Key))
				|| (target.FunctionPointer is null && target.Key.EndsWith('*')))
				return target.ElementType;
			return null;
		}

		private ResolvedType? InferLiteralSemanticType(LiteralExpressionSyntax literal) {
			if (literal.Value is null) return new ResolvedType(CyberLowType.Ptr, "null", IsNullable: true);
			if (literal.Value is bool) return new ResolvedType(CyberLowType.Bool, "bool");
			if (literal.Value is string) {
				if (_compilation._project.Language.UsesZeroTerminatedStrings)
					return new ResolvedType(CyberLowType.Ptr, "string", ElementType: new ResolvedType(CyberLowType.U8, "char8"));
				return new ResolvedType(CyberLowType.Ptr, "string");
			}
			if (literal.Value is uint && literal.Text.StartsWith('\''))
				return new ResolvedType(CyberLowType.U32, "char");
			if (literal.Value is double) {
				var low = NumericSuffixType(literal.Text) ?? CyberLowType.F64;
				return new ResolvedType(low, low.ToString().ToLowerInvariant());
			}
			if (literal.Value is ulong integer) {
				var low = NumericSuffixType(literal.Text) ?? DefaultIntegerLiteralType(integer);
				return new ResolvedType(low, low.ToString().ToLowerInvariant());
			}
			return null;
		}

		private ResolvedType? InferArrayLiteralSemanticType(ArrayLiteralExpressionSyntax array) {
			if (array.Elements.Count == 0) return null;
			var element = TryInferOverloadExpressionType(array.Elements[0]);
			if (element is null || element.LowType == CyberLowType.Void) return null;
			for (var i = 1; i < array.Elements.Count; i++) {
				var next = TryInferOverloadExpressionType(array.Elements[i]);
				if (next is null) return null;
				if (!string.Equals(next.Key, element.Key, StringComparison.Ordinal)) {
					if (!IsNumeric(next.LowType) || !IsNumeric(element.LowType)) return null;
					var promoted = PromoteNumericLiteralArrayType(element.LowType, next.LowType);
					element = new ResolvedType(promoted, promoted.ToString().ToLowerInvariant());
				}
			}
			return new ResolvedType(CyberLowType.Ptr, $"{element.Key}[]", ElementType: element);
		}

		private CyberLowType PromoteNumericLiteralArrayType(CyberLowType left, CyberLowType right) {
			if (left == right) return left;
			if (left == CyberLowType.F64 || right == CyberLowType.F64) return CyberLowType.F64;
			if (left == CyberLowType.F32 || right == CyberLowType.F32) return CyberLowType.F32;
			if (NumericBitWidth(left) > NumericBitWidth(right)) return left;
			if (NumericBitWidth(right) > NumericBitWidth(left)) return right;
			// Equal-width mixed signed/unsigned literal arrays prefer the unsigned domain;
			// element compilation still rejects a negative literal that cannot fit it.
			return IsUnsignedInteger(left) || IsUnsignedInteger(right) ? UnsignedEquivalent(left) : left;
		}

		private static CyberLowType UnsignedEquivalent(CyberLowType type) => type switch {
			CyberLowType.I8 => CyberLowType.U8,
			CyberLowType.I16 => CyberLowType.U16,
			CyberLowType.I32 => CyberLowType.U32,
			CyberLowType.I64 => CyberLowType.U64,
			CyberLowType.Isize => CyberLowType.Usize,
			_ => type
		};

		private ResolvedType? TryInferCallResultType(CallExpressionSyntax call) {
			// Overload ranking must inspect the declared result type of a nested call
			// without emitting it once per candidate. Qualified static calls need the
			// same treatment as unqualified calls: ByteSwap(ReadUInt16(...)) must
			// select ByteSwap(u16), not report an artificial three-way ambiguity.
			if (call.Target is NameExpressionSyntax name) {
				var candidates = _compilation.FindFunctions(name.Name);
				if (candidates.Count > 1) {
					var local = candidates.Where(candidate => CyberPath.Comparer.Equals(candidate.FilePath, _symbol.FilePath)).ToArray();
					if (local.Length != 0) candidates = local;
				}
				return InferUnambiguousCallReturnType(candidates, call.Arguments);
			}

			if (call.Target is MemberAccessExpressionSyntax member && !member.NullConditional) {
				// Instance methods take precedence, just as they do during normal
				// call lowering. A local object must never be mistaken for a type.
				var receiverType = TryInferOverloadExpressionType(member.Target)?.ObjectType;
				if (receiverType is not null)
					return InferUnambiguousCallReturnType(
						_compilation.FindInstanceMethods(receiverType, member.Member), call.Arguments);

				var callableName = GetStaticCallableName(call.Target);
				if (callableName is null) return null;
				string? ownerPath = null;
				if (_compilation.TryResolveAliasedName(_symbol.FilePath, callableName,
					out var resolved, out ownerPath, out var aliasError)) {
					if (aliasError is not null) return null;
					callableName = resolved;
				}

				var throughStaticAlias = TryCanonicalizeStaticAlias(ref callableName, ownerPath, call.Target.Span);
				var staticCandidates = _compilation.FindFunctions(callableName);
				if (throughStaticAlias)
					staticCandidates = staticCandidates.Where(candidate => candidate.ReceiverType is null).ToArray();
				if (ownerPath is not null)
					staticCandidates = staticCandidates.Where(candidate =>
						CyberPath.Comparer.Equals(candidate.FilePath, ownerPath)
						&& CyberLowCompilation.IsVisibleThroughModuleAlias(candidate.Declaration.Modifiers)).ToArray();
				else if (staticCandidates.Count > 1) {
					var local = staticCandidates.Where(candidate => CyberPath.Comparer.Equals(candidate.FilePath, _symbol.FilePath)).ToArray();
					if (local.Length != 0) staticCandidates = local;
				}
				return InferUnambiguousCallReturnType(staticCandidates, call.Arguments);
			}

			return null;
		}

		private ResolvedType? InferUnambiguousCallReturnType(
			IReadOnlyList<FunctionSymbol> candidates,
			IReadOnlyList<ExpressionSyntax> arguments) {
			var matchingArity = candidates.Where(candidate =>
				candidate.Declaration.Parameters.Count == arguments.Count).ToArray();
			if (matchingArity.Length == 1) return matchingArity[0].CallReturnType;
			if (matchingArity.Length < 2) return null;
			var ranked = matchingArity
				.Select(candidate => (Candidate: candidate, Score: ScoreOverload(arguments,
					candidate.ParameterSemanticTypes, candidate.ParameterPassingModes)))
				.Where(item => item.Score < int.MaxValue)
				.OrderBy(item => item.Score)
				.ToArray();
			return ranked.Length == 1 || ranked.Length > 1 && ranked[0].Score < ranked[1].Score
				? ranked[0].Candidate.CallReturnType
				: null;
		}

		private static int ScoreTypeCompatibility(ResolvedType actual, ResolvedType expected) {
			if (string.Equals(actual.Key, expected.Key, StringComparison.Ordinal)) return 0;
			if (actual.FunctionPointer is not null || expected.FunctionPointer is not null)
				return actual.FunctionPointer is not null && expected.FunctionPointer is not null
					&& FunctionPointerSignaturesEqual(actual.FunctionPointer, expected.FunctionPointer) ? 0 : int.MaxValue;
			if (actual.ObjectType is not null && expected.ObjectType is not null) {
				var compatible = expected.ObjectType.IsInterface
					? actual.ObjectType.Implements(expected.ObjectType)
					: actual.ObjectType.IsSameOrDerivedFrom(expected.ObjectType);
				return compatible && (!actual.IsNullable || expected.IsNullable) ? 1 : int.MaxValue;
			}
			if (actual.LowType == expected.LowType)
				return 2;
			// Non-literal numeric values do not receive an implicit conversion here.
			// The existing Cyber type checker requires an explicit `as` cast; only an
			// unsuffixed numeric literal may be contextually typed by an overload.
			if (IsNumeric(actual.LowType) && IsNumeric(expected.LowType))
				return int.MaxValue;
			if (actual.LowType == CyberLowType.Ptr && expected.LowType == CyberLowType.Ptr)
				return 8;
			return int.MaxValue;
		}

		private bool IntegerLiteralFits(ulong value, CyberLowType target) => target switch {
			CyberLowType.I8 => value <= (ulong)sbyte.MaxValue,
			CyberLowType.I16 => value <= (ulong)short.MaxValue,
			CyberLowType.I32 => value <= int.MaxValue,
			CyberLowType.I64 => value <= long.MaxValue,
			CyberLowType.U8 => value <= byte.MaxValue,
			CyberLowType.U16 => value <= ushort.MaxValue,
			CyberLowType.U32 => value <= uint.MaxValue,
			CyberLowType.U64 => true,
			CyberLowType.Isize => _compilation.TargetPointerSizeBytes() == 4 ? value <= int.MaxValue : value <= long.MaxValue,
			CyberLowType.Usize => value <= _compilation.MaximumUsizeValue,
			_ => true
		};

		private int NumericConversionDistance(CyberLowType source, CyberLowType target) {
			if (source == target) return 0;
			var sourceFloat = source is CyberLowType.F32 or CyberLowType.F64;
			var targetFloat = target is CyberLowType.F32 or CyberLowType.F64;
			if (sourceFloat != targetFloat) return 8;
			return Math.Abs(NumericBitWidth(source) - NumericBitWidth(target)) / 8 + 1;
		}

		private static string DescribeOverload(FunctionSymbol function) =>
			function.SourceName + FormatOverloadSignature(function.ParameterSemanticTypes, function.ParameterPassingModes);

		private bool TryCompileFfiBuiltinCall(CallExpressionSyntax call, out ExpressionValue result) {
			result = default;
			if (call.Target is not NameExpressionSyntax builtin || builtin.Name is not ("cstr" or "cptr" or "dataPtr" or "stringLength" or "stringCodeUnitBytes" or "stackalloc" or "heapAlloc" or "heapFree" or "trap"))
				return false;

			if (builtin.Name == "trap") {
				if (call.Arguments.Count != 1 || call.Arguments[0] is not LiteralExpressionSyntax { Value: string message } || call.TypeArguments is { Count: > 0 }) {
					Error(call.Span, "trap(\"message\") expects exactly one compile-time string literal.");
					result = ExpressionValue.Void;
					return true;
				}
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString(message)));
				result = ExpressionValue.Void;
				return true;
			}

			if (builtin.Name == "stringCodeUnitBytes") {
				if (call.Arguments.Count != 0 || call.TypeArguments is { Count: > 0 }) {
					Error(call.Span, "stringCodeUnitBytes() takes no arguments or type arguments.");
					result = EmitConstant(CyberLowValue.Usize(0));
					return true;
				}
				var bytes = _compilation._project.Language.UsesZeroTerminatedStrings
					? 1UL
					: _compilation._project.StringDefinition.Mode switch {
						CyberStringMode.Ascii or CyberStringMode.Utf8 => 1UL,
						CyberStringMode.Utf16 => 2UL,
						CyberStringMode.Utf32 => 4UL,
						_ => 0UL
					};
				result = EmitConstant(CyberLowValue.Usize(bytes));
				return true;
			}


			if (!_compilation._project.Sandbox.AllowUnsafeMemory && _compilation.IsUserProjectSource(_symbol.FilePath)) {
				Error(call.Span, $"{builtin.Name}(...) exposes a raw native pointer and is unavailable in sandbox profile '{_compilation._project.Sandbox.Profile}'. Use a typed SDK/string API instead.");
				result = EmitConstant(CyberLowValue.Ptr(0));
				return true;
			}

			if (builtin.Name == "heapAlloc") {
				if (call.TypeArguments is not { Count: 1 } || call.Arguments.Count != 1) {
					Error(call.Span, "heapAlloc<T>(count) expects one type argument and one integer count.");
					result = EmitConstant(CyberLowValue.Ptr(0));
					return true;
				}
				var element = _compilation.ResolveSemanticType(_symbol.FilePath, call.TypeArguments[0], allowVoid: false, _symbol.TypeSubstitutions);
				if (element is null) { result = EmitConstant(CyberLowValue.Ptr(0)); return true; }
				var rawCount = CompileExpression(call.Arguments[0], CyberLowType.Usize);
				if (!IsInteger(rawCount.Type)) {
					Error(call.Arguments[0].Span, "heapAlloc count must be an integer.");
					result = EmitConstant(CyberLowValue.Ptr(0));
					return true;
				}
				var count = ConvertCountToUsize(rawCount, call.Arguments[0].Span, "heapAlloc count");
				result = AllocatePointerArray(element, count, call.Span, stack: false, zeroInitialize: false) with { TypeKey = element.Key + "*" };
				return true;
			}

			if (builtin.Name == "heapFree") {
				if (call.TypeArguments is { Count: > 0 } || call.Arguments.Count != 1) {
					Error(call.Span, "heapFree(pointer) expects exactly one raw pointer argument.");
					result = ExpressionValue.Void;
					return true;
				}
				var pointer = CompileExpression(call.Arguments[0]);
				if (pointer.Type != CyberLowType.Ptr || pointer.BorrowsLocalStorage)
					Error(call.Arguments[0].Span, "heapFree requires a heap/raw pointer that does not borrow local stack storage.");
				else
					Emit(CyberLowInstruction.Free(pointer.ValueId));
				result = ExpressionValue.Void;
				return true;
			}

			if (builtin.Name == "stackalloc") {
				if (call.TypeArguments is not { Count: 1 } || call.Arguments.Count != 1) {
					Error(call.Span, "stackalloc<T>(count) expects one type argument and one integer count.");
					result = EmitConstant(CyberLowValue.Ptr(0));
					return true;
				}
				var element = _compilation.ResolveSemanticType(_symbol.FilePath, call.TypeArguments[0], allowVoid: false, _symbol.TypeSubstitutions);
				if (element is null) {
					result = EmitConstant(CyberLowValue.Ptr(0));
					return true;
				}
				var rawCount = CompileExpression(call.Arguments[0], CyberLowType.Usize);
				if (!IsInteger(rawCount.Type)) {
					Error(call.Arguments[0].Span, "stackalloc count must be an integer.");
					result = EmitConstant(CyberLowValue.Ptr(0));
					return true;
				}
				var count = ConvertCountToUsize(rawCount, call.Arguments[0].Span, "stackalloc count");
				var strideBytes = Math.Max(1, _compilation.SemanticStorageSize(element));
				var maxCount = EmitConstant(CyberLowValue.Usize(_compilation.MaximumUsizeValue / (ulong)strideBytes));
				var sizeSafe = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpLe, sizeSafe, count.ValueId, maxCount.ValueId));
				EmitTrapUnless(sizeSafe, "stackalloc byte size overflows usize.");
				var stride = EmitConstant(CyberLowValue.Usize((ulong)strideBytes));
				var bytes = Allocate(CyberLowType.Usize);
				Emit(CyberLowInstruction.Binary(CyberLowOp.Mul, bytes, count.ValueId, stride.ValueId));
				var pointer = Allocate(CyberLowType.Ptr);
				Emit(CyberLowInstruction.StackAlloc(pointer, bytes));
				result = new ExpressionValue(pointer, CyberLowType.Ptr, element.Key + "*", ElementType: element, BorrowsLocalStorage: true);
				return true;
			}

			if (builtin.Name is "dataPtr" or "stringLength") {
				if (call.Arguments.Count != 1 || call.TypeArguments is { Count: > 0 }) {
					Error(call.Span, $"{builtin.Name}(string) expects exactly one string argument.");
					result = builtin.Name == "dataPtr" ? EmitConstant(CyberLowValue.Ptr(0)) : EmitConstant(CyberLowValue.Usize(0));
					return true;
				}
				var value = CompileExpression(call.Arguments[0], CyberLowType.Ptr, expectedTypeKey: "string");
				if (!string.Equals(value.TypeKey, "string", StringComparison.Ordinal) && !(value.TypeKey?.StartsWith("String<", StringComparison.Ordinal) ?? false))
					Error(call.Arguments[0].Span, $"{builtin.Name} expects the configured Cyber string type.");
				if (_compilation._project.Language.UsesZeroTerminatedStrings) {
					if (builtin.Name == "dataPtr")
						result = new ExpressionValue(value.ValueId, CyberLowType.Ptr, "char8*", ElementType: new ResolvedType(CyberLowType.U8, "char8"), BorrowsLocalStorage: value.BorrowsLocalStorage);
					else {
						Error(call.Span, "stringLength is not intrinsic for zero-terminated strings. Bind/call your own strlen-equivalent so the compiler remains independent of the string library.");
						result = EmitConstant(CyberLowValue.Usize(0));
					}
					return true;
				}
				if (builtin.Name == "dataPtr") {
					var ptr = Allocate(CyberLowType.Ptr);
					Emit(CyberLowInstruction.Load(ptr, value.ValueId));
					result = new ExpressionValue(ptr, CyberLowType.Ptr, "void*");
				}
				else {
					result = LoadAt(value.ValueId, _compilation.ProjectStringLengthOffset, CyberLowType.Usize, "usize");
				}
				return true;
			}

			if (builtin.Name == "cptr") {
				if (call.Arguments.Count != 1) {
					Error(call.Span, "cptr(value) expects exactly one argument.");
					result = EmitConstant(CyberLowValue.Ptr(0));
					return true;
				}

				// For `in/ref char8` preserve the address itself. For UTF-8 String values
				// expose the first ABI field (data pointer) without allocating/converting.
				if (call.Arguments[0] is NameExpressionSyntax name && FindLocal(name.Name) is { } local && local.SemanticType.IsReference) {
					var element = local.SemanticType.ElementType;
					if (element is not null && element.Key is "char8" or "u8" or "i8") {
						result = new ExpressionValue(local.AddressId, CyberLowType.Ptr, "char8*", ElementType: new ResolvedType(CyberLowType.U8, "char8"));
						return true;
					}
					if (element is not null && IsUtf8StringType(element.Key)) {
						var objectPtr = Allocate(CyberLowType.Ptr);
						Emit(CyberLowInstruction.Load(objectPtr, local.AddressId));
						var dataPtr = Allocate(CyberLowType.Ptr);
						Emit(CyberLowInstruction.Load(dataPtr, objectPtr));
						result = new ExpressionValue(dataPtr, CyberLowType.Ptr, "char8*", ElementType: new ResolvedType(CyberLowType.U8, "char8"));
						return true;
					}
				}

				var value = CompileExpression(call.Arguments[0]);
				if (IsUtf8StringType(value.TypeKey ?? string.Empty)) {
					var dataPtr = Allocate(CyberLowType.Ptr);
					Emit(CyberLowInstruction.Load(dataPtr, value.ValueId));
					result = new ExpressionValue(dataPtr, CyberLowType.Ptr, "char8*", ElementType: new ResolvedType(CyberLowType.U8, "char8"));
					return true;
				}
				Error(call.Arguments[0].Span, "cptr supports in/ref char8 and UTF-8 String<u8, ...> values. It intentionally performs no encoding conversion.");
				result = EmitConstant(CyberLowValue.Ptr(0));
				return true;
			}

			if (call.Arguments.Count != 1 || call.Arguments[0] is not LiteralExpressionSyntax { Value: string text }) {
				Error(call.Span, "cstr(\"...\") expects exactly one compile-time string literal.");
				result = EmitConstant(CyberLowValue.Ptr(0));
				return true;
			}

			Warning(call.Span, "cstr(\"...\") is deprecated. Use c\"...\" for an explicit C string literal, or pass a plain \"...\" directly when the destination type is char8*.");
			result = CompileCStringLiteral(text, call.Span);
			return true;
		}

		private static bool IsUtf8StringType(string key) =>
			key.StartsWith("String<u8,", StringComparison.Ordinal) || key == "string8";

		private bool TryCompileCAbiTypeQuery(CallExpressionSyntax call, out ExpressionValue result) {
			result = default;
			if (!CyberLowCompilation.IsLayoutQuery(call)) return false;
			var query = _compilation.EvaluateLayoutQuery(_symbol.FilePath, call, _symbol.TypeSubstitutions);
			result = EmitConstant(query?.Scalar ?? CyberLowValue.Usize(0));
			return true;
		}

		private ExpressionValue CompileIndirectFunctionPointerCall(
			CallExpressionSyntax call,
			ExpressionValue target,
			FunctionPointerSignature signature,
			string description) {
			if (call.TypeArguments is { Count: > 0 }) {
				Error(call.Span, $"{description} is a concrete native function pointer and cannot accept generic type arguments.");
				return signature.ReturnType.LowType == CyberLowType.Void
					? ExpressionValue.Void
					: EmitConstant(Zero(signature.ReturnType.LowType));
			}

			if (call.Arguments.Count != signature.Parameters.Count) {
				Error(call.Span, $"{description} expects {signature.Parameters.Count} argument(s), got {call.Arguments.Count}.");
				return signature.ReturnType.LowType == CyberLowType.Void
					? ExpressionValue.Void
					: EmitConstant(Zero(signature.ReturnType.LowType));
			}

			if (target.Type != CyberLowType.Ptr) {
				Error(call.Target.Span, $"{description} does not contain a raw callable address.");
				return signature.ReturnType.LowType == CyberLowType.Void
					? ExpressionValue.Void
					: EmitConstant(Zero(signature.ReturnType.LowType));
			}

			var firstArg = _valueTypes.Count;
			foreach (var parameter in signature.Parameters)
				Allocate(parameter.LowType);

			for (var i = 0; i < signature.Parameters.Count; i++) {
				var expected = signature.Parameters[i];
				var argument = CompileExpression(call.Arguments[i], expected.LowType, expected.Union, expected.Key, expected);
				RequireCompatible(call.Arguments[i].Span, expected, argument);
				Emit(CyberLowInstruction.Move(firstArg + i, argument.ValueId));
			}

			if (signature.ReturnType.LowType == CyberLowType.Void) {
				Emit(CyberLowInstruction.CallIndirect(-1, target.ValueId, firstArg, signature.Parameters.Count));
				return ExpressionValue.Void;
			}

			var destination = Allocate(signature.ReturnType.LowType);
			Emit(CyberLowInstruction.CallIndirect(destination, target.ValueId, firstArg, signature.Parameters.Count));
			var result = signature.ReturnType;
			return new ExpressionValue(
				destination, result.LowType, result.Key, result.Union, result.AwaitedType, result.ElementType, result.TupleElements,
				result.IsReference, result.IsReadonlyReference, result.IsNullable, result.ObjectType, CAbiType: result.CAbiType, FunctionPointer: result.FunctionPointer);
		}

		private ExpressionValue CompileObjectMethodCall(
			ExpressionValue receiver,
			MemberAccessExpressionSyntax member,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan callSpan,
			IReadOnlyList<TypeSyntax>? typeArguments = null) {
			var staticType = receiver.ObjectType!;
			if (receiver.IsNullable)
				EmitNonNullCheck(receiver, member.Span, $"Method call '{staticType.Key}.{member.Member}' used a null receiver.");

			var name = $"{staticType.Key}.{member.Member}";
			var explicitTypeArguments = ResolveExplicitGenericTypeArguments(typeArguments, callSpan);
			if (typeArguments is not null && explicitTypeArguments is null)
				return EmitConstant(CyberLowValue.I32(0));

			FunctionSymbol? method = null;
			ExpressionValue[]? precompiledArguments = null;
			var methods = _compilation.FindInstanceMethods(staticType, member.Member);
			var genericMethods = _compilation.FindGenericInstanceMethods(staticType, member.Member);

			if (explicitTypeArguments is null && methods.Count != 0)
				method = ResolveFunctionOverload(name, methods, arguments, callSpan, reportNoMatch: genericMethods.Count == 0);

			if (method is null && genericMethods.Count != 0) {
				var arityMatches = genericMethods.Where(template =>
					template.Declaration.Parameters.Count == arguments.Count
					&& (explicitTypeArguments is null || template.Declaration.TypeParameters.Count == explicitTypeArguments.Length)).ToArray();
				if (arityMatches.Length != 0) {
					if (explicitTypeArguments is not null) {
						var selected = ResolveExplicitGenericOverload(name, arityMatches, arguments, callSpan, explicitTypeArguments);
						if (selected is not null)
							method = _compilation.InstantiateGenericFunction(selected.Value.Template, selected.Value.ParameterTypes, callSpan, explicitTypeArguments);
					}
					else {
						precompiledArguments = arguments.Select(argument => CompileExpression(argument)).ToArray();
						var argumentTypes = precompiledArguments.Select(argument => argument.SemanticType).ToArray();
						var selected = ResolveGenericOverload(name, arityMatches, argumentTypes, callSpan);
						if (selected is not null)
							method = _compilation.InstantiateGenericFunction(selected, argumentTypes, callSpan);
					}
				}
			}

			if (method is null) {
				if (methods.Count == 0 && genericMethods.Count == 0)
					Error(member.Span, $"Object type '{staticType.Key}' has no instance method named '{member.Member}'.");
				else if (explicitTypeArguments is not null && genericMethods.All(template => template.Declaration.TypeParameters.Count != explicitTypeArguments.Length))
					Error(callSpan, $"No generic overload of '{name}' accepts {explicitTypeArguments.Length} type argument(s).");
				return EmitConstant(CyberLowValue.I32(0));
			}

			var virtualDispatch = (method.IsVirtual || method.IsOverride || method.IsAbstract) && !method.IsSealed;
			if (!virtualDispatch)
				return InvokeFunction(method, arguments, callSpan, receiver, precompiledArguments);

			return CompileVirtualObjectCall(receiver, method, arguments, callSpan);
		}

		private ExpressionValue InvokePropertyAccessor(
			ExpressionValue receiver,
			FunctionSymbol accessor,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan callSpan,
			ExpressionValue[]? precompiledArguments = null) {
			var virtualDispatch = (accessor.IsVirtual || accessor.IsOverride || accessor.IsAbstract) && !accessor.IsSealed;
			if (!virtualDispatch)
				return InvokeFunction(accessor, arguments, callSpan, receiver, precompiledArguments);

			var firstArg = PrepareFunctionArguments(accessor, arguments, callSpan, receiver, precompiledArguments);
			if (firstArg < 0)
				return accessor.ReturnType == CyberLowType.Void ? ExpressionValue.Void : EmitConstant(Zero(accessor.ReturnType));
			return CompileVirtualObjectCallPrepared(receiver, accessor, firstArg, callSpan);
		}

		private ExpressionValue CompileVirtualObjectCall(
			ExpressionValue receiver,
			FunctionSymbol staticMethod,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan callSpan) {
			var firstArg = PrepareFunctionArguments(staticMethod, arguments, callSpan, receiver);
			if (firstArg < 0)
				return staticMethod.ReturnType == CyberLowType.Void ? ExpressionValue.Void : EmitConstant(Zero(staticMethod.ReturnType));
			return CompileVirtualObjectCallPrepared(receiver, staticMethod, firstArg, callSpan);
		}

		private ExpressionValue CompileVirtualObjectCallPrepared(
			ExpressionValue receiver,
			FunctionSymbol staticMethod,
			int firstArg,
			TextSpan callSpan) {
			var staticType = staticMethod.ReceiverType!;
			var candidates = _compilation._objectTypesByName.Values
				.Where(type => !type.IsInterface && !type.IsAbstract && (staticType.IsInterface ? type.Implements(staticType) : type.IsSameOrDerivedFrom(staticType)))
				.OrderBy(type => type.TypeId)
				.Select(type => (Type: type, Method: _compilation.FindInstanceMethod(type, staticMethod.Declaration.Name, staticMethod)))
				.Where(candidate => candidate.Method is not null && !candidate.Method.IsAbstract)
				.Select(candidate => (candidate.Type, Method: candidate.Method!))
				.ToArray();

			if (candidates.Length == 0) {
				Error(callSpan, $"Virtual method '{staticMethod.Name}' has no concrete implementation in the current closed-world module.");
				return staticMethod.ReturnType == CyberLowType.Void ? ExpressionValue.Void : EmitConstant(Zero(staticMethod.ReturnType));
			}

			if (candidates.Length == 1)
				return EmitPreparedFunctionCall(candidates[0].Method, firstArg, callSpan);

			var dynamicTypeId = LoadAt(receiver.ValueId, 0, CyberLowType.U64, "u64");
			var logicalReturn = staticMethod.CallReturnType;
			var resultId = logicalReturn.LowType == CyberLowType.Void ? -1 : Allocate(logicalReturn.LowType);
			var joinJumps = new List<int>();

			foreach (var candidate in candidates) {
				var candidateId = EmitConstant(CyberLowValue.U64(candidate.Type.TypeId));
				var matches = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpEq, matches, dynamicTypeId.ValueId, candidateId.ValueId));
				var branch = Emit(CyberLowInstruction.Branch(matches, 0, 0));
				var callPc = _code.Count;

				var value = EmitPreparedFunctionCall(candidate.Method, firstArg, callSpan);
				if (resultId >= 0 && value.Type != CyberLowType.Void)
					Emit(CyberLowInstruction.Move(resultId, value.ValueId));
				joinJumps.Add(Emit(CyberLowInstruction.Jump(0)));

				var nextPc = _code.Count;
				Patch(branch, CyberLowInstruction.Branch(matches, callPc, nextPc));
			}

			Emit(CyberLowInstruction.Trap(_compilation.AddTrapString($"Invalid dynamic type id while dispatching '{staticMethod.Name}'.")));
			var joinPc = EmitJoinPoint();
			foreach (var jump in joinJumps)
				Patch(jump, CyberLowInstruction.Jump(joinPc));

			if (resultId < 0)
				return ExpressionValue.Void;
			return FromResolvedType(resultId, logicalReturn);
		}

		private ExpressionValue InvokeFunction(
			FunctionSymbol function,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan callSpan,
			ExpressionValue? receiver = null,
			ExpressionValue[]? precompiledArguments = null,
			Action? beforeErrorRoute = null) {
			var firstArg = PrepareFunctionArguments(function, arguments, callSpan, receiver, precompiledArguments);
			if (firstArg < 0)
				return function.ReturnType == CyberLowType.Void ? ExpressionValue.Void : EmitConstant(Zero(function.ReturnType));
			return EmitPreparedFunctionCall(function, firstArg, callSpan, beforeErrorRoute);
		}

		private int PrepareFunctionArguments(
			FunctionSymbol function,
			IReadOnlyList<ExpressionSyntax> arguments,
			TextSpan callSpan,
			ExpressionValue? receiver = null,
			ExpressionValue[]? precompiledArguments = null) {
			if (arguments.Count != function.Declaration.Parameters.Count) {
				Error(callSpan, $"Function '{function.Name}' expects {function.Declaration.Parameters.Count} argument(s), got {arguments.Count}.");
				return -1;
			}

			if ((function.ReceiverType is null) != (receiver is null)) {
				Error(callSpan, function.ReceiverType is null
					? $"Static function '{function.Name}' cannot receive an object receiver."
					: $"Instance method '{function.Name}' requires a receiver.");
				return -1;
			}

			var firstArg = _valueTypes.Count;
			for (var i = 0; i < function.ParameterTypes.Length; i++)
				Allocate(function.ParameterTypes[i]);

			if (receiver is not null && function.ReceiverType is not null) {
				var expectedReceiver = new ResolvedType(CyberLowType.Ptr, function.ReceiverType.Key, ObjectType: function.ReceiverType);
				RequireCompatible(callSpan, expectedReceiver, receiver.Value);
				if (receiver.Value.IsNullable)
					EmitNonNullCheck(receiver.Value, callSpan, $"Instance method '{function.Name}' cannot be invoked on null.");
				Emit(CyberLowInstruction.Move(firstArg, receiver.Value.ValueId));
			}

			var physicalOffset = function.ReceiverParameterOffset;
			for (var i = 0; i < arguments.Count; i++) {
				var expected = function.ParameterSemanticTypes[i];
				var mode = function.ParameterPassingModes[i];
				var sourceArgument = arguments[i];
				var explicitMode = sourceArgument is PassingArgumentExpressionSyntax passing ? passing.PassingMode : (SyntaxKind?)null;
				var expression = sourceArgument is PassingArgumentExpressionSyntax wrapped ? wrapped.Expression : sourceArgument;
				var destination = firstArg + physicalOffset + i;

				if (mode is SyntaxKind.InKeyword or SyntaxKind.RefKeyword or SyntaxKind.OutKeyword) {
					if (explicitMode != mode) {
						Error(sourceArgument.Span, $"Parameter {i + 1} of '{function.Name}' requires '{ModeText(mode)}' at the call site.");
						continue;
					}
					if (expression is not NameExpressionSyntax name) {
						Error(expression.Span, $"'{ModeText(mode)}' argument must be a local variable so its storage can be borrowed.");
						continue;
					}
					var local = FindLocal(name.Name);
					if (local is null) {
						Error(name.Span, UnknownLocalMessage(name.Name));
						continue;
					}
					if (local.OwnedByUsing && mode is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword)
						Error(expression.Span, $"Local '{name.Name}' is owned by using and cannot be passed by {ModeText(mode)} because the callee could replace the resource before automatic cleanup.");
					if (!string.Equals(local.SemanticType.Key, expected.Key, StringComparison.Ordinal))
						Error(expression.Span, $"Borrowed argument type mismatch: expected {expected.Key}, got {local.SemanticType.Key}.");
					if (mode is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword) {
						if (!local.Mutable || local.ReadonlyAlias)
							Error(expression.Span, $"'{ModeText(mode)}' requires a mutable local; '{name.Name}' is readonly.");
					}
					if (mode != SyntaxKind.OutKeyword && !local.DefinitelyAssigned)
						Error(expression.Span, $"'{ModeText(mode)}' argument '{name.Name}' must be definitely assigned before the call.");
					var address = GetLocalAddress(local, expression.Span);
					Emit(CyberLowInstruction.Move(destination, address));
					if (mode is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword) {
						_flowIntegerRanges.Remove(name.Name);
						_flowNonNull.Remove(name.Name);
					}
					if (mode == SyntaxKind.OutKeyword) local.DefinitelyAssigned = true;
					continue;
				}

				if (mode == SyntaxKind.MoveKeyword) {
					if (explicitMode != SyntaxKind.MoveKeyword)
						Error(sourceArgument.Span, $"Parameter {i + 1} of '{function.Name}' takes ownership; use 'move' at the call site.");
					if (expression is not NameExpressionSyntax)
						Error(expression.Span, "move arguments currently require a named local.");
					var movedArgument = precompiledArguments is null
						? CompileExpression(expression, expected.LowType, expected.Union, expected.Key, expected)
						: precompiledArguments[i];
					RequireCompatible(expression.Span, expected, movedArgument);
					Emit(CyberLowInstruction.Move(destination, movedArgument.ValueId));
					if (expression is NameExpressionSyntax moveName) {
						var movedLocal = FindLocal(moveName.Name);
						if (movedLocal?.OwnedByUsing == true) {
							Error(expression.Span, $"Local '{moveName.Name}' is owned by using and cannot be moved out of its scope.");
						}
						else if (movedLocal is not null && !IsTriviallyCopyable(movedLocal.SemanticType)) {
							movedLocal.Moved = true;
						}
					}
					continue;
				}

				if (explicitMode is not null)
					Error(sourceArgument.Span, $"Parameter {i + 1} of '{function.Name}' is passed by value; remove '{ModeText(explicitMode)}'.");

				var argument = precompiledArguments is null
					? CompileExpression(expression, expected.LowType, expected.Union, expected.Key, expected)
					: precompiledArguments[i];
				RequireCompatible(expression.Span, expected, argument);
				if (argument.OwnedByUsing && argument.ObjectType is not null)
					Error(expression.Span, "A resource owned by using cannot be passed by value because manual class values alias the same object; use an explicit checked/non-owning parameter instead.");
				Emit(CyberLowInstruction.Move(destination, argument.ValueId));
			}

			return firstArg;
		}

		private ExpressionValue EmitPreparedFunctionCall(FunctionSymbol function, int firstArg, TextSpan callSpan, Action? beforeErrorRoute = null) {
			if (function.MayThrow) {
				if (_symbol.DeclaredErrorType is not null && !_symbol.IsThrowable) {
					foreach (var errorKey in function.KnownErrorTypeKeys) {
						if (HasActiveCatchForKey(errorKey)) continue;
						if (string.Equals(_symbol.DeclaredErrorType.Key, errorKey, StringComparison.Ordinal)) continue;
						Error(callSpan, $"Call to '{function.Name}' may propagate {errorKey}, but '{_symbol.Name}' declares throws {_symbol.DeclaredErrorType.Key}. Catch or convert the error.");
					}
					if (function.HasOpenErrorEffect)
						Error(callSpan, $"Call to open throwable function '{function.Name}' cannot be proven compatible with throws {_symbol.DeclaredErrorType.Key}. Make '{_symbol.Name}' throwable or explicitly close/convert the error set.");
				}

				var box = Allocate(CyberLowType.Ptr);
				Emit(CyberLowInstruction.Call(box, function.Index, firstArg, function.ParameterTypes.Length));
				return HandleEffectResult(new ExpressionValue(box, CyberLowType.Ptr, "__cyber_effect_result"), function, callSpan, beforeErrorRoute);
			}

			if (function.ReturnType == CyberLowType.Void) {
				Emit(CyberLowInstruction.Call(-1, function.Index, firstArg, function.ParameterTypes.Length));
				return ExpressionValue.Void;
			}

			var destination = Allocate(function.ReturnType);
			Emit(CyberLowInstruction.Call(destination, function.Index, firstArg, function.ParameterTypes.Length));
			var type = function.CallReturnType;
			return FromResolvedType(destination, type);
		}

		private bool TryCompileSystemIntegerStaticCall(CallExpressionSyntax call, string? staticName, out ExpressionValue result) {
			result = ExpressionValue.Void;
			if (staticName is null) return false;

			var separator = staticName.LastIndexOf('.');
			if (separator <= 0 || separator + 1 >= staticName.Length) return false;
			var owner = staticName[..separator];
			var member = staticName[(separator + 1)..];
			if (!TryResolveSystemIntegerStaticOwner(owner, out var primitive, out var type))
				return false;

			if (member is "MinValue" or "MaxValue" or "Zero" or "One" or "NegativeOne") {
				if (call.Arguments.Count != 0) return RuntimeArityError(call, staticName, 0, out result);
				if (!TryCreateSystemIntegerConstant(type, member, out var constant)) {
					Error(call.Span, $"{staticName} is not defined for {primitive}.");
					result = EmitConstant(CyberLowValue.I32(0));
					return true;
				}
				var emitted = EmitConstant(constant);
				result = new ExpressionValue(emitted.ValueId, type, primitive);
				return true;
			}

			var isTryParse = member == "TryParse";
			var isParse = member == "Parse";
			if (!isParse && !isTryParse) return false;

			var expectedCount = isTryParse ? 2 : 1;
			if (call.Arguments.Count != expectedCount)
				return RuntimeArityError(call, staticName, expectedCount, out result);

			var text = CompileExpression(call.Arguments[0], CyberLowType.Ptr, expectedTypeKey: "string");
			if (!string.Equals(text.TypeKey, "string", StringComparison.Ordinal))
				Error(call.Arguments[0].Span, $"{staticName} expects a string as its first argument.");

			if (isParse) {
				result = EmitRuntimeHostCall($"cyber.convert.parse_{primitive}", new ResolvedType(type, primitive), text);
				return true;
			}

			if (call.Arguments[1] is not PassingArgumentExpressionSyntax
				{ PassingMode: SyntaxKind.OutKeyword, Expression: NameExpressionSyntax outputName }) {
				Error(call.Arguments[1].Span, $"{staticName} requires an 'out' local as its second argument.");
				result = EmitConstant(CyberLowValue.Bool(false));
				return true;
			}

			var local = FindLocal(outputName.Name);
			if (local is null) {
				Error(outputName.Span, UnknownLocalMessage(outputName.Name));
				result = EmitConstant(CyberLowValue.Bool(false));
				return true;
			}
			if (!local.Mutable || local.ReadonlyAlias)
				Error(outputName.Span, $"'{outputName.Name}' must be mutable to be used as an out argument.");
			if (local.Type != type)
				Error(outputName.Span, $"{staticName} output type mismatch: expected {primitive}, got {local.TypeKey}.");

			var address = GetLocalAddress(local, outputName.Span);
			var output = new ExpressionValue(address, CyberLowType.Ptr, "ptr");
			result = EmitRuntimeHostCall($"cyber.convert.try_parse_{primitive}", new ResolvedType(CyberLowType.Bool, "bool"), text, output);
			local.DefinitelyAssigned = true;
			_flowIntegerRanges.Remove(outputName.Name);
			_flowNonNull.Remove(outputName.Name);
			return true;
		}

		private bool TryCreateSystemIntegerConstant(CyberLowType type, string member, out CyberLowValue value) {
			value = (type, member) switch {
				(CyberLowType.I8, "MinValue") => CyberLowValue.I8(sbyte.MinValue),
				(CyberLowType.I8, "MaxValue") => CyberLowValue.I8(sbyte.MaxValue),
				(CyberLowType.I16, "MinValue") => CyberLowValue.I16(short.MinValue),
				(CyberLowType.I16, "MaxValue") => CyberLowValue.I16(short.MaxValue),
				(CyberLowType.I32, "MinValue") => CyberLowValue.I32(int.MinValue),
				(CyberLowType.I32, "MaxValue") => CyberLowValue.I32(int.MaxValue),
				(CyberLowType.I64, "MinValue") => CyberLowValue.I64(long.MinValue),
				(CyberLowType.I64, "MaxValue") => CyberLowValue.I64(long.MaxValue),
				(CyberLowType.Isize, "MinValue") => CyberLowValue.Isize(_compilation.TargetPointerSizeBytes() == 4 ? int.MinValue : long.MinValue),
				(CyberLowType.Isize, "MaxValue") => CyberLowValue.Isize(_compilation.TargetPointerSizeBytes() == 4 ? int.MaxValue : long.MaxValue),
				(CyberLowType.U8, "MinValue") => CyberLowValue.U8(byte.MinValue),
				(CyberLowType.U8, "MaxValue") => CyberLowValue.U8(byte.MaxValue),
				(CyberLowType.U16, "MinValue") => CyberLowValue.U16(ushort.MinValue),
				(CyberLowType.U16, "MaxValue") => CyberLowValue.U16(ushort.MaxValue),
				(CyberLowType.U32, "MinValue") => CyberLowValue.U32(uint.MinValue),
				(CyberLowType.U32, "MaxValue") => CyberLowValue.U32(uint.MaxValue),
				(CyberLowType.U64, "MinValue") => CyberLowValue.U64(ulong.MinValue),
				(CyberLowType.U64, "MaxValue") => CyberLowValue.U64(ulong.MaxValue),
				(CyberLowType.Usize, "MinValue") => CyberLowValue.Usize(ulong.MinValue),
				(CyberLowType.Usize, "MaxValue") => CyberLowValue.Usize(_compilation.MaximumUsizeValue),
				(CyberLowType.I8, "NegativeOne") => CyberLowValue.I8(-1),
				(CyberLowType.I16, "NegativeOne") => CyberLowValue.I16(-1),
				(CyberLowType.I32, "NegativeOne") => CyberLowValue.I32(-1),
				(CyberLowType.I64, "NegativeOne") => CyberLowValue.I64(-1),
				(CyberLowType.Isize, "NegativeOne") => CyberLowValue.Isize(-1),
				_ when member == "Zero" => type switch {
					CyberLowType.I8 => CyberLowValue.I8(0), CyberLowType.I16 => CyberLowValue.I16(0), CyberLowType.I32 => CyberLowValue.I32(0), CyberLowType.I64 => CyberLowValue.I64(0),
					CyberLowType.U8 => CyberLowValue.U8(0), CyberLowType.U16 => CyberLowValue.U16(0), CyberLowType.U32 => CyberLowValue.U32(0), CyberLowType.U64 => CyberLowValue.U64(0),
					CyberLowType.Isize => CyberLowValue.Isize(0), CyberLowType.Usize => CyberLowValue.Usize(0), _ => default
				},
				_ when member == "One" => type switch {
					CyberLowType.I8 => CyberLowValue.I8(1), CyberLowType.I16 => CyberLowValue.I16(1), CyberLowType.I32 => CyberLowValue.I32(1), CyberLowType.I64 => CyberLowValue.I64(1),
					CyberLowType.U8 => CyberLowValue.U8(1), CyberLowType.U16 => CyberLowValue.U16(1), CyberLowType.U32 => CyberLowValue.U32(1), CyberLowType.U64 => CyberLowValue.U64(1),
					CyberLowType.Isize => CyberLowValue.Isize(1), CyberLowType.Usize => CyberLowValue.Usize(1), _ => default
				},
				_ => default
			};
			return type switch {
				CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or CyberLowType.Isize or CyberLowType.Usize
					=> member != "NegativeOne" || IsSignedInteger(type),
				_ => false
			};
		}

		private bool TryResolveSystemIntegerStaticOwner(string owner, out string primitive, out CyberLowType type) {
			primitive = owner;
			type = owner switch {
				"i8" => CyberLowType.I8,
				"i16" => CyberLowType.I16,
				"i32" => CyberLowType.I32,
				"i64" => CyberLowType.I64,
				"u8" => CyberLowType.U8,
				"u16" => CyberLowType.U16,
				"u32" => CyberLowType.U32,
				"u64" => CyberLowType.U64,
				"isize" => CyberLowType.Isize,
				"usize" => CyberLowType.Usize,
				_ => CyberLowType.Void
			};
			if (type != CyberLowType.Void) return true;

			var userTypeShadowsShortName = !owner.StartsWith("System.", StringComparison.Ordinal)
				&& (_compilation._typesByName.ContainsKey(owner)
					|| _compilation._typeAliasesByName.ContainsKey(owner)
					|| _compilation._delegatesByName.ContainsKey(owner)
					|| _compilation._cAbiTypesByName.ContainsKey(owner));
			var allowShort = !userTypeShadowsShortName && _compilation.CanUseSystemIntegerShortName(_symbol.FilePath, owner);
			if (!CyberSystemIntegerTypes.TryResolve(owner, allowShort, out primitive))
				return false;

			type = primitive switch {
				"i8" => CyberLowType.I8,
				"i16" => CyberLowType.I16,
				"i32" => CyberLowType.I32,
				"i64" => CyberLowType.I64,
				"u8" => CyberLowType.U8,
				"u16" => CyberLowType.U16,
				"u32" => CyberLowType.U32,
				"u64" => CyberLowType.U64,
				"isize" => CyberLowType.Isize,
				"usize" => CyberLowType.Usize,
				_ => CyberLowType.Void
			};
			return type != CyberLowType.Void;
		}

		private bool TryCompilePrimitiveValueCall(
			CallExpressionSyntax call,
			MemberAccessExpressionSyntax member,
			ExpressionValue receiver,
			out ExpressionValue result) {
			result = ExpressionValue.Void;
			var primitive = receiver.TypeKey ?? RuntimeTypeSuffix(receiver.Type);
			var scalar = receiver.Type == CyberLowType.Bool || IsNumeric(receiver.Type);
			if (!scalar || primitive is "char" or "char8" or "char16" or "char32") return false;

			var suffix = RuntimeTypeSuffix(receiver.Type);
			switch (member.Member) {
				case "ToString":
				case "toString":
					if (call.Arguments.Count == 0) {
						result = EmitRuntimeHostCall($"cyber.value.to_string_{suffix}", new ResolvedType(CyberLowType.Ptr, "string"), receiver);
						return true;
					}
					if (call.Arguments.Count == 1) {
						var format = CompileExpression(call.Arguments[0], CyberLowType.Ptr, expectedTypeKey: "string");
						if (!string.Equals(format.TypeKey, "string", StringComparison.Ordinal))
							Error(call.Arguments[0].Span, "ToString(format) expects a string format specifier.");
						result = EmitRuntimeHostCall($"cyber.value.to_string_format_{suffix}", new ResolvedType(CyberLowType.Ptr, "string"), receiver, format);
						return true;
					}
					return RuntimeArityError(call, member.Member, 0, out result);

				case "GetHashCode":
				case "getHashCode":
					if (call.Arguments.Count != 0) return RuntimeArityError(call, member.Member, 0, out result);
					result = EmitRuntimeHostCall($"cyber.value.hash_{suffix}", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;

				case "Equals":
				case "equals":
				case "CompareTo":
				case "compareTo":
				{
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var other = CompileExpression(call.Arguments[0], receiver.Type, expectedTypeKey: primitive, expectedSemanticType: receiver.SemanticType);
					RequireSameType(call.Arguments[0].Span, receiver.Type, other.Type);
					if (member.Member is "Equals" or "equals")
						result = EmitRuntimeHostCall($"cyber.value.equals_{suffix}", new ResolvedType(CyberLowType.Bool, "bool"), receiver, other);
					else
						result = EmitRuntimeHostCall($"cyber.value.compare_{suffix}", new ResolvedType(CyberLowType.I32, "i32"), receiver, other);
					return true;
				}
			}

			return false;
		}

		private bool TryCompileRuntimeBuiltinCall(
			CallExpressionSyntax call,
			ResolvedType? expectedSemanticType,
			out ExpressionValue result) {
			result = ExpressionValue.Void;
			var staticName = GetStaticCallableName(call.Target);

			// An imported module alias is a lexical namespace, not an instance receiver.
			// It must reach CompileCall's owner-aware resolution unchanged; trying to
			// compile its left side (e.g. `math` in `math.Add(1)`) emits a bogus
			// Unknown name diagnostic before overload resolution gets a chance.
			if (_compilation.IsModuleAliasReference(_symbol.FilePath, staticName))
				return false;

			if (TryCompileSystemIntegerStaticCall(call, staticName, out result))
				return true;
			if (staticName is "Task.delay") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				var milliseconds = CompileExpression(call.Arguments[0], CyberLowType.I32);
				RequireSameType(call.Arguments[0].Span, CyberLowType.I32, milliseconds.Type);
				var logical = new ResolvedType(CyberLowType.Void, "void");
				result = EmitRuntimeHostCall("cyber.task.delay", new ResolvedType(CyberLowType.U64, "Task<void>", AwaitedType: logical), milliseconds);
				return true;
			}

			if (staticName is "Task.completed") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				var value = CompileExpression(call.Arguments[0]);
				if (value.Type == CyberLowType.Void) {
					Error(call.Span, "Task.completed(value) requires a non-void value. Use an async void return or Task.delay for Task<void>.");
					result = EmitCompletedTask(ExpressionValue.Void, new ResolvedType(CyberLowType.Void, "void"));
					return true;
				}
				result = EmitCompletedTask(value, value.SemanticType);
				return true;
			}

			if (staticName is "Task.spawn") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				if (!TryResolveSpawnTarget(call.Arguments[0], allowReturnValue: true, out var target)) {
					result = EmitConstant(CyberLowValue.U64(0));
					return true;
				}
				var functionIndex = EmitConstant(CyberLowValue.I32(target!.Index));
				var logical = target.LogicalReturnType;
				result = EmitRuntimeHostCall("cyber.task.spawn0", new ResolvedType(CyberLowType.U64, $"Task<{logical.Key}>", AwaitedType: logical), functionIndex);
				return true;
			}

			if (staticName is "Task.whenAll" or "Task.whenAny") {
				if (call.Arguments.Count != 2) return RuntimeArityError(call, staticName, 2, out result);
				var left = CompileExpression(call.Arguments[0]);
				var right = CompileExpression(call.Arguments[1]);
				if (left.Type != CyberLowType.U64 || left.AwaitedType is null || right.Type != CyberLowType.U64 || right.AwaitedType is null)
					Error(call.Span, $"{staticName} expects two Task<T> values.");
				if (staticName == "Task.whenAll") {
					var logical = new ResolvedType(CyberLowType.Void, "void");
					result = EmitRuntimeHostCall("cyber.task.when_all2", new ResolvedType(CyberLowType.U64, "Task<void>", AwaitedType: logical), left, right);
				}
				else {
					var logical = new ResolvedType(CyberLowType.U64, "u64");
					result = EmitRuntimeHostCall("cyber.task.when_any2", new ResolvedType(CyberLowType.U64, "Task<u64>", AwaitedType: logical), left, right);
				}
				return true;
			}

			if (staticName is "Thread.spawn") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				if (!TryResolveSpawnTarget(call.Arguments[0], allowReturnValue: false, out var target)) {
					result = EmitConstant(CyberLowValue.U64(0));
					return true;
				}
				var functionIndex = EmitConstant(CyberLowValue.I32(target!.Index));
				result = EmitRuntimeHostCall("cyber.thread.spawn0", new ResolvedType(CyberLowType.U64, "Thread"), functionIndex);
				return true;
			}

			if (staticName is "Thread.currentId") {
				if (call.Arguments.Count != 0) return RuntimeArityError(call, staticName, 0, out result);
				result = EmitRuntimeHostCall("cyber.thread.current_id", new ResolvedType(CyberLowType.I32, "i32"));
				return true;
			}

			if (staticName is "Thread.sleep") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				var milliseconds = CompileExpression(call.Arguments[0], CyberLowType.I32);
				RequireSameType(call.Arguments[0].Span, CyberLowType.I32, milliseconds.Type);
				result = EmitRuntimeHostCall("cyber.thread.sleep", new ResolvedType(CyberLowType.Void, "void"), milliseconds);
				return true;
			}

			if (staticName is "Thread.yieldNow") {
				if (call.Arguments.Count != 0) return RuntimeArityError(call, staticName, 0, out result);
				result = EmitRuntimeHostCall("cyber.thread.yield", new ResolvedType(CyberLowType.Void, "void"));
				return true;
			}

			if (staticName is "Channel.create") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				if (expectedSemanticType?.ElementType is null || !expectedSemanticType.Key.StartsWith("Channel<", StringComparison.Ordinal)) {
					Error(call.Span, "Channel.create(capacity) needs an explicit target type, for example: var queue: Channel<i32> = Channel.create(64);");
					result = EmitConstant(CyberLowValue.U64(0));
					return true;
				}
				var capacity = CompileExpression(call.Arguments[0], CyberLowType.I32);
				RequireSameType(call.Arguments[0].Span, CyberLowType.I32, capacity.Type);
				result = EmitRuntimeHostCall("cyber.channel.create", expectedSemanticType, capacity);
				return true;
			}

			if (staticName is "Actor.create") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				if (expectedSemanticType?.ElementType is null || !expectedSemanticType.Key.StartsWith("Actor<", StringComparison.Ordinal)) {
					Error(call.Span, "Actor.create(capacity) needs an explicit target type, for example: var actor: Actor<i32> = Actor.create(64);");
					result = EmitConstant(CyberLowValue.U64(0));
					return true;
				}
				var capacity = CompileExpression(call.Arguments[0], CyberLowType.I32);
				RequireSameType(call.Arguments[0].Span, CyberLowType.I32, capacity.Type);
				result = EmitRuntimeHostCall("cyber.actor.create_mailbox", expectedSemanticType, capacity);
				return true;
			}

			if (staticName is "Memory.alloc") {
				if (call.Arguments.Count != 1) return RuntimeArityError(call, staticName, 1, out result);
				var value = CompileExpression(call.Arguments[0]);
				if (value.Type == CyberLowType.Void) {
					Error(call.Span, "Memory.alloc requires a non-void payload.");
					result = EmitConstant(CyberLowValue.U64(0));
					return true;
				}
				var managed = new ResolvedType(CyberLowType.U64, $"Managed<{value.SemanticType.Key}>", ElementType: value.SemanticType);
				result = EmitRuntimeHostCall("cyber.memory.alloc_" + RuntimeTypeSuffix(value.Type), managed, value);
				return true;
			}

			if (staticName is "Memory.collect") {
				if (call.Arguments.Count != 0) return RuntimeArityError(call, staticName, 0, out result);
				result = EmitRuntimeHostCall("cyber.memory.collect", new ResolvedType(CyberLowType.I32, "i32"));
				return true;
			}

			if (staticName is "Memory.liveCount") {
				if (call.Arguments.Count != 0) return RuntimeArityError(call, staticName, 0, out result);
				result = EmitRuntimeHostCall("cyber.memory.live_count", new ResolvedType(CyberLowType.I64, "i64"));
				return true;
			}

			// Imported/project static functions such as Console.writeLine and Math.sqrt are
			// resolved by the normal static-call path below CompileCall. Do not speculatively
			// compile their owner name as an instance receiver, otherwise a valid type owner
			// produces a spurious "Unknown name 'Console/Math'" diagnostic.
			if (staticName is not null
				&& (_compilation._hostFunctionOverloadsByName.ContainsKey(staticName)
					|| _compilation._functionOverloadsByName.ContainsKey(staticName)
					|| _compilation._genericFunctionsByName.ContainsKey(staticName)))
				return false;

			if (call.Target is not MemberAccessExpressionSyntax { NullConditional: false } member)
				return false;

			// Only lower a member call as an instance operation when its receiver is
			// actually bound to a runtime value. A bare name can be a source-module
			// alias or a type/namespace (even if an alias lookup was unavailable at
			// this point). Speculatively compiling it reports `Unknown name 'a'`
			// before CompileCall resolves `a.Foo(...)` as a static call.
			// All explicit static/runtime builtins above have already been handled.
			if (member.Target is NameExpressionSyntax receiverName
				&& FindLocal(receiverName.Name) is null
				&& !_compilation.TryGetRuntimeGlobal(receiverName.Name, _symbol.FilePath, out _)
				&& !_compilation.TryGetModuleConstant(receiverName.Name, out _))
				return false;

			var receiver = CompileExpression(member.Target);
			var receiverType = receiver.SemanticType;

			if (TryCompilePrimitiveValueCall(call, member, receiver, out result))
				return true;

			if (receiver.AwaitedType is not null) {
				if (member.Member is "status" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.task.status", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "cancel" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.task.cancel", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				if (member.Member is "release" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.task.release", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				return false;
			}

			if (string.Equals(receiver.TypeKey, "TypeInfo", StringComparison.Ordinal)) {
				if (member.Member is "name" or "Name" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_name", new ResolvedType(CyberLowType.Ptr, "string"), receiver);
					return true;
				}
				if (member.Member is "kind" or "Kind" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_kind", new ResolvedType(CyberLowType.Ptr, "string"), receiver);
					return true;
				}
				if (member.Member is "size" or "Size" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_size", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "isManaged" or "IsManaged" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_is_managed", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				if (member.Member is "baseType" or "BaseType" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_base", new ResolvedType(CyberLowType.U64, "TypeInfo"), receiver);
					return true;
				}
				if (member.Member is "memberCount" or "MemberCount" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_member_count", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "member" or "Member") {
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var index = CompileExpression(call.Arguments[0], CyberLowType.I32, expectedTypeKey: "i32");
					result = EmitRuntimeHostCall("cyber.reflect.type_member_at", new ResolvedType(CyberLowType.U64, "MemberInfo"), receiver, index);
					return true;
				}
				if (member.Member is "attributeCount" or "AttributeCount" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.type_attribute_count", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "attribute" or "Attribute") {
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var index = CompileExpression(call.Arguments[0], CyberLowType.I32, expectedTypeKey: "i32");
					result = EmitRuntimeHostCall("cyber.reflect.type_attribute_at", new ResolvedType(CyberLowType.Ptr, "string"), receiver, index);
					return true;
				}
			}

			if (string.Equals(receiver.TypeKey, "MemberInfo", StringComparison.Ordinal)) {
				if (member.Member is "name" or "Name" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.member_name", new ResolvedType(CyberLowType.Ptr, "string"), receiver);
					return true;
				}
				if (member.Member is "kind" or "Kind" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.member_kind", new ResolvedType(CyberLowType.Ptr, "string"), receiver);
					return true;
				}
				if (member.Member is "signature" or "Signature" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.member_signature", new ResolvedType(CyberLowType.Ptr, "string"), receiver);
					return true;
				}
				if (member.Member is "offset" or "Offset" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.member_offset", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "isPublic" or "IsPublic" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.member_is_public", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				if (member.Member is "attributeCount" or "AttributeCount" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.reflect.member_attribute_count", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "attribute" or "Attribute") {
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var index = CompileExpression(call.Arguments[0], CyberLowType.I32, expectedTypeKey: "i32");
					result = EmitRuntimeHostCall("cyber.reflect.member_attribute_at", new ResolvedType(CyberLowType.Ptr, "string"), receiver, index);
					return true;
				}
			}

			if (string.Equals(receiver.TypeKey, "Thread", StringComparison.Ordinal)) {
				if (member.Member is "join" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.thread.join", new ResolvedType(CyberLowType.Void, "void"), receiver);
					return true;
				}
				if (member.Member is "isAlive" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.thread.is_alive", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				if (member.Member is "release" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.thread.release", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				return false;
			}

			if (receiver.ElementType is not null && receiver.TypeKey?.StartsWith("Channel<", StringComparison.Ordinal) == true) {
				var suffix = RuntimeTypeSuffix(receiver.ElementType.LowType);
				if (member.Member is "send" or "trySend") {
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var value = CompileExpression(call.Arguments[0], receiver.ElementType.LowType, receiver.ElementType.Union, receiver.ElementType.Key, receiver.ElementType);
					RequireCompatible(call.Arguments[0].Span, receiver.ElementType, value);
					result = EmitRuntimeHostCall(
						member.Member == "send" ? "cyber.channel.send_" + suffix : "cyber.channel.try_send_" + suffix,
						member.Member == "send" ? new ResolvedType(CyberLowType.Void, "void") : new ResolvedType(CyberLowType.Bool, "bool"),
						receiver, value);
					return true;
				}
				if (member.Member is "receive" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.channel.receive_" + suffix, receiver.ElementType, receiver);
					return true;
				}
				if (member.Member is "close" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.channel.close", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				if (member.Member is "count" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.channel.count", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "release" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.channel.release", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				return false;
			}

			if (receiver.ElementType is not null && receiver.TypeKey?.StartsWith("Actor<", StringComparison.Ordinal) == true) {
				var suffix = RuntimeTypeSuffix(receiver.ElementType.LowType);
				if (member.Member is "tell") {
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var value = CompileExpression(call.Arguments[0], receiver.ElementType.LowType, receiver.ElementType.Union, receiver.ElementType.Key, receiver.ElementType);
					RequireCompatible(call.Arguments[0].Span, receiver.ElementType, value);
					result = EmitRuntimeHostCall("cyber.actor.tell_" + suffix, new ResolvedType(CyberLowType.Void, "void"), receiver, value);
					return true;
				}
				if (member.Member is "receive" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.actor.receive_" + suffix, receiver.ElementType, receiver);
					return true;
				}
				if (member.Member is "stop" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.actor.stop", new ResolvedType(CyberLowType.Void, "void"), receiver);
					return true;
				}
				if (member.Member is "state" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.actor.state", new ResolvedType(CyberLowType.I32, "i32"), receiver);
					return true;
				}
				if (member.Member is "restart" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.actor.restart", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				return false;
			}

			if (receiver.ElementType is not null && receiver.TypeKey?.StartsWith("Managed<", StringComparison.Ordinal) == true) {
				var suffix = RuntimeTypeSuffix(receiver.ElementType.LowType);
				if (member.Member is "get" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.memory.get_" + suffix, receiver.ElementType, receiver);
					return true;
				}
				if (member.Member is "set") {
					if (call.Arguments.Count != 1) return RuntimeArityError(call, member.Member, 1, out result);
					var value = CompileExpression(call.Arguments[0], receiver.ElementType.LowType, receiver.ElementType.Union, receiver.ElementType.Key, receiver.ElementType);
					RequireCompatible(call.Arguments[0].Span, receiver.ElementType, value);
					result = EmitRuntimeHostCall("cyber.memory.set_" + suffix, new ResolvedType(CyberLowType.Void, "void"), receiver, value);
					return true;
				}
				if (member.Member is "retain" or "release" or "pin" or "unpin") {
					if (call.Arguments.Count != 0) return RuntimeArityError(call, member.Member, 0, out result);
					var importName = member.Member switch {
						"retain" => "cyber.memory.retain",
						"release" => "cyber.memory.release",
						"pin" => "cyber.memory.pin",
						_ => "cyber.memory.unpin"
					};
					var returnType = new ResolvedType(CyberLowType.Void, "void");
					result = EmitRuntimeHostCall(importName, returnType, receiver);
					return true;
				}
				if (member.Member is "weak" && call.Arguments.Count == 0) {
					var weak = new ResolvedType(CyberLowType.U64, $"Weak<{receiver.ElementType.Key}>", ElementType: receiver.ElementType);
					result = EmitRuntimeHostCall("cyber.memory.weak_create", weak, receiver);
					return true;
				}
				return false;
			}

			if (receiver.ElementType is not null && receiver.TypeKey?.StartsWith("Weak<", StringComparison.Ordinal) == true) {
				if (member.Member is "upgrade" && call.Arguments.Count == 0) {
					var managed = new ResolvedType(CyberLowType.U64, $"Managed<{receiver.ElementType.Key}>", ElementType: receiver.ElementType);
					result = EmitRuntimeHostCall("cyber.memory.weak_upgrade", managed, receiver);
					return true;
				}
				if (member.Member is "release" && call.Arguments.Count == 0) {
					result = EmitRuntimeHostCall("cyber.memory.weak_release", new ResolvedType(CyberLowType.Bool, "bool"), receiver);
					return true;
				}
				return false;
			}

			return false;
		}

		private bool TryResolveSpawnTarget(ExpressionSyntax expression, bool allowReturnValue, out FunctionSymbol? target) {
			target = null;
			var name = GetStaticCallableName(expression);
			if (name is null) {
				Error(expression.Span, "spawn expects the name of a project function with zero parameters.");
				return false;
			}
			var zeroArg = _compilation.FindFunctions(name).Where(candidate => candidate.Declaration.Parameters.Count == 0).ToArray();
			if (zeroArg.Length == 0) {
				Error(expression.Span, $"Unknown zero-argument spawn target '{name}'.");
				return false;
			}
			if (zeroArg.Length > 1) {
				Error(expression.Span, $"Spawn target '{name}' is ambiguous between multiple zero-argument overloads.");
				return false;
			}
			target = zeroArg[0];
			if (target.MayThrow) {
				Error(expression.Span, $"Spawn target '{name}' cannot currently propagate typed/open errors across a runtime task/thread boundary.");
				return false;
			}
			if (target.IsAsync) {
				Error(expression.Span, $"Spawn target '{name}' must be synchronous. Call the async function directly to obtain Task<T>.");
				return false;
			}
			if (!allowReturnValue && target.LogicalReturnType.LowType != CyberLowType.Void) {
				Error(expression.Span, $"Thread.spawn target '{name}' must return void; use Task.spawn to preserve a result.");
				return false;
			}
			return true;
		}

		private bool RuntimeArityError(CallExpressionSyntax call, string name, int expected, out ExpressionValue result) {
			Error(call.Span, $"Runtime function '{name}' expects {expected} argument(s), got {call.Arguments.Count}.");
			result = EmitConstant(CyberLowValue.I32(0));
			return true;
		}

		private ExpressionValue EmitRuntimeHostCall(string importName, ResolvedType returnType, params ExpressionValue[] arguments) {
			var firstArg = _valueTypes.Count;
			foreach (var argument in arguments)
				Allocate(argument.Type);
			for (var i = 0; i < arguments.Length; i++)
				Emit(CyberLowInstruction.Move(firstArg + i, arguments[i].ValueId));

			var import = _compilation.GetOrAddHostImport(new CyberLowHostImport(
				importName,
				returnType.LowType,
				arguments.Select(argument => argument.Type).ToArray()));

			if (returnType.LowType == CyberLowType.Void) {
				Emit(CyberLowInstruction.CallHost(-1, import, firstArg, arguments.Length));
				return ExpressionValue.Void;
			}

			var destination = Allocate(returnType.LowType);
			Emit(CyberLowInstruction.CallHost(destination, import, firstArg, arguments.Length));
			return FromResolvedType(destination, returnType);
		}

		private ExpressionValue CompileHostCall(CallExpressionSyntax call, HostFunctionSymbol function) {
			if (call.Arguments.Count != function.ParameterTypes.Length) {
				Error(call.Span, $"Runtime import '{function.Name}' expects {function.ParameterTypes.Length} argument(s), got {call.Arguments.Count}.");
				return function.ReturnType.LowType == CyberLowType.Void
					? ExpressionValue.Void
					: EmitConstant(Zero(function.ReturnType.LowType));
			}

			var firstArg = _valueTypes.Count;
			for (var i = 0; i < function.ParameterTypes.Length; i++)
				Allocate(function.ParameterTypes[i].LowType);

			for (var i = 0; i < call.Arguments.Count; i++) {
				var expected = function.ParameterTypes[i];
				var argument = CompileExpression(call.Arguments[i], expected.LowType, expected.Union, expected.Key, expected);
				RequireCompatible(call.Arguments[i].Span, expected, argument);
				Emit(CyberLowInstruction.Move(firstArg + i, argument.ValueId));
			}

			if (function.ReturnType.LowType == CyberLowType.Void) {
				Emit(CyberLowInstruction.CallHost(-1, function.ImportIndex, firstArg, function.ParameterTypes.Length));
				return ExpressionValue.Void;
			}

			var destination = Allocate(function.ReturnType.LowType);
			Emit(CyberLowInstruction.CallHost(destination, function.ImportIndex, firstArg, function.ParameterTypes.Length));
			return FromResolvedType(destination, function.ReturnType);
		}

		private bool HasActiveCatchFor(ResolvedType type) => HasActiveCatchForKey(type.Key);

		private bool IsEffectFullyHandledByActiveCatches(FunctionSymbol function) {
			// `throwable` is an open set.  A collection of typed catches can only prove
			// closure for a finite/known error set; until Cyber gains an explicit catch-all
			// construct an open effect must still propagate or be diagnosed.
			if (function.HasOpenErrorEffect)
				return false;

			var known = function.KnownErrorTypeKeys;
			return known.Count != 0 && known.All(HasActiveCatchForKey);
		}

		private bool HasActiveCatchForKey(string typeKey) {
			foreach (var context in _tries) {
				if (!context.CatchesEnabled) continue;
				if (context.Catches.Any(c => string.Equals(c.Type.Key, typeKey, StringComparison.Ordinal)))
					return true;
			}
			return false;
		}

		private static string? GetStaticCallableName(ExpressionSyntax target) {
			if (target is NameExpressionSyntax name)
				return name.Name;

			if (target is MemberAccessExpressionSyntax member && !member.NullConditional) {
				var owner = GetStaticCallableName(member.Target);
				return owner is null ? null : $"{owner}.{member.Member}";
			}

			return null;
		}

		private ExpressionValue CompileConditional(
			ConditionalExpressionSyntax conditional,
			CyberLowType? expectedType,
			UnionSpecialization? expectedUnion,
			string? expectedTypeKey) {
			var condition = CompileExpression(conditional.Condition, CyberLowType.Bool);
			RequireSameType(conditional.Condition.Span, CyberLowType.Bool, condition.Type);
			var branch = Emit(CyberLowInstruction.Branch(condition.ValueId, 0, 0));

			var truePc = _code.Count;
			var whenTrue = CompileExpression(conditional.WhenTrue, expectedType, expectedUnion, expectedTypeKey);
			if (whenTrue.Type == CyberLowType.Void) {
				Error(conditional.WhenTrue.Span, "Conditional expression branch cannot be void.");
				return whenTrue;
			}
			var result = Allocate(whenTrue.Type);
			Emit(CyberLowInstruction.Move(result, whenTrue.ValueId));
			var jump = Emit(CyberLowInstruction.Jump(0));

			var falsePc = _code.Count;
			var whenFalse = CompileExpression(conditional.WhenFalse, whenTrue.Type, whenTrue.Union, whenTrue.TypeKey);
			RequireCompatible(conditional.WhenFalse.Span, whenTrue.SemanticType, whenFalse);
			Emit(CyberLowInstruction.Move(result, whenFalse.ValueId));

			var join = EmitJoinPoint();
			Patch(branch, CyberLowInstruction.Branch(condition.ValueId, truePc, falsePc));
			Patch(jump, CyberLowInstruction.Jump(join));
			var semantic = whenTrue.SemanticType;
			return new ExpressionValue(
				result, whenTrue.Type, whenTrue.TypeKey, whenTrue.Union,
				semantic.AwaitedType, semantic.ElementType, semantic.TupleElements,
				semantic.IsReference, semantic.IsReadonlyReference, semantic.IsNullable, semantic.ObjectType,
				whenTrue.BorrowsLocalStorage || whenFalse.BorrowsLocalStorage,
				whenTrue.OwnedByUsing || whenFalse.OwnedByUsing);
		}

		private ExpressionValue CompilePostfix(PostfixExpressionSyntax postfix) {
			if (postfix.OperatorKind == SyntaxKind.BangToken) {
				var operand = CompileExpression(postfix.Operand);
				if (operand.Type != CyberLowType.Ptr || !(operand.IsNullable || (operand.TypeKey?.EndsWith('?') ?? false)))
					return operand;

				var zero = EmitConstant(CyberLowValue.Ptr(0));
				var nonNull = Allocate(CyberLowType.Bool);
				Emit(CyberLowInstruction.Binary(CyberLowOp.CmpNe, nonNull, operand.ValueId, zero.ValueId));
				var branch = Emit(CyberLowInstruction.Branch(nonNull, 0, 0));
				var okPc = _code.Count;
				var skipTrap = Emit(CyberLowInstruction.Jump(0));
				var trapPc = _code.Count;
				Emit(CyberLowInstruction.Trap(_compilation.AddTrapString("Null assertion failed.")));
				var join = EmitJoinPoint();
				Patch(branch, CyberLowInstruction.Branch(nonNull, okPc, trapPc));
				Patch(skipTrap, CyberLowInstruction.Jump(join));
				var key = operand.TypeKey?.EndsWith('?') == true ? operand.TypeKey[..^1] : operand.TypeKey;
				return new ExpressionValue(operand.ValueId, operand.Type, key, operand.Union, operand.AwaitedType, operand.ElementType, operand.TupleElements, operand.IsReference, operand.IsReadonlyReference, false, operand.ObjectType, operand.BorrowsLocalStorage);
			}

			if (postfix.Operand is not NameExpressionSyntax name || postfix.OperatorKind is not (SyntaxKind.PlusPlusToken or SyntaxKind.MinusMinusToken)) {
				Error(postfix.Span, $"Postfix operator {postfix.OperatorKind} is not lowered for this expression.");
				return CompileExpression(postfix.Operand);
			}

			var local = FindLocal(name.Name);
			if (local is null) {
				if (_compilation.TryGetModuleConstant(name.Name, out _))
					Error(name.Span, $"Compile-time constant '{name.Name}' is immutable and cannot be modified.");
				else
					Error(name.Span, UnknownLocalMessage(name.Name));
				return EmitConstant(CyberLowValue.I32(0));
			}
			if (!local.Mutable)
				Error(postfix.Span, $"Local '{name.Name}' is immutable.");
			if (!IsInteger(local.Type)) {
				Error(postfix.Span, "++/-- currently require an integer local.");
				return new ExpressionValue(local.ValueId, local.Type);
			}

			var current = local.IsIndirect ? LoadAt(local.AddressId, 0, local.Type, local.TypeKey, local.Union) : new ExpressionValue(local.ValueId, local.Type, local.TypeKey, local.Union);
			var old = Allocate(local.Type);
			Emit(CyberLowInstruction.Move(old, current.ValueId));
			var one = EmitConstant(One(local.Type));
			var updated = Allocate(local.Type);
			GuardCheckedArithmetic(
				postfix.OperatorKind == SyntaxKind.PlusPlusToken ? CyberLowOp.Add : CyberLowOp.Sub,
				current.ValueId, one.ValueId, local.Type, postfix.Span);
			Emit(CyberLowInstruction.Binary(
				postfix.OperatorKind == SyntaxKind.PlusPlusToken ? CyberLowOp.Add : CyberLowOp.Sub,
				updated,
				current.ValueId,
				one.ValueId));
			if (local.IsIndirect) Emit(CyberLowInstruction.Store(local.AddressId, updated));
			else Emit(CyberLowInstruction.Move(local.ValueId, updated));
			local.DefinitelyAssigned = true;
			_flowIntegerRanges.Remove(name.Name);
			return new ExpressionValue(old, local.Type);
		}

		private ExpressionValue EmitConstant(CyberLowValue value) {
			var valueId = Allocate(value.Type);
			Emit(CyberLowInstruction.Const(valueId, _compilation.AddConstant(value)));
			return new ExpressionValue(valueId, value.Type, LowTypeKey(value.Type));
		}

		private void RegisterDebugValue(int valueId, string name, string type, CyberLowDebugValueKind kind, TextSpan span) {
			if (valueId < 0 || string.IsNullOrWhiteSpace(name)) return;
			if (_debugValues.Any(value => value.ValueId == valueId && string.Equals(value.Name, name, StringComparison.Ordinal))) return;
			_debugValues.Add(new CyberLowDebugValue(valueId, name, type, kind, span.Start, span.Length));
		}

		private void MarkSequenceRange(int firstPc, int endPcExclusive, TextSpan span) {
			if (span.Length <= 0) return;
			for (var pc = Math.Max(0, firstPc); pc < endPcExclusive; pc++)
				_sequencePoints.TryAdd(pc, span);
		}

		private int Allocate(CyberLowType type) {
			_valueTypes.Add(type);
			return _valueTypes.Count - 1;
		}

		private int Emit(CyberLowInstruction instruction) {
			_code.Add(instruction);
			return _code.Count - 1;
		}

		private int EmitJoinPoint() {
			var index = _code.Count;
			Emit(new CyberLowInstruction(CyberLowOp.Nop));
			return index;
		}

		private void Patch(int index, CyberLowInstruction instruction) => _code[index] = instruction;

		private LocalSymbol? FindLocal(string name) {
			foreach (var scope in _scopes)
				if (scope.TryGetValue(name, out var local)) return local;
			return null;
		}


		private void ValidateOutParametersAssigned(TextSpan span) {
			for (var i = 0; i < _symbol.Declaration.Parameters.Count; i++) {
				if (_symbol.ParameterPassingModes[i] != SyntaxKind.OutKeyword) continue;
				var parameter = _symbol.Declaration.Parameters[i];
				var local = FindLocal(parameter.Name);
				if (local is not null && !local.DefinitelyAssigned)
					Error(span, $"Out parameter '{parameter.Name}' must be assigned on every normal return path.");
			}
		}



		private static bool IsTriviallyCopyable(ResolvedType type) => type.LowType is
			CyberLowType.Bool or CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or
			CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or CyberLowType.F32 or CyberLowType.F64 or
			CyberLowType.Isize or CyberLowType.Usize;

		private static string ModeText(SyntaxKind? kind) => kind switch {
			SyntaxKind.InKeyword => "in",
			SyntaxKind.RefKeyword => "ref",
			SyntaxKind.OutKeyword => "out",
			SyntaxKind.MoveKeyword => "move",
			_ => "value"
		};

		private void RequireSameType(TextSpan span, CyberLowType expected, CyberLowType actual) {
			if (expected != actual)
				Error(span, $"Type mismatch: expected {expected}, got {actual}.");
		}

		private void RequireCompatible(TextSpan span, ResolvedType expected, ExpressionValue actual) {
			RequireSameType(span, expected.LowType, actual.Type);
			var actualKey = actual.TypeKey ?? actual.SemanticType.Key;
			if (actualKey == "null") {
				if (expected.LowType != CyberLowType.Ptr || !expected.IsNullable)
					Error(span, $"Type mismatch: null is only assignable to nullable reference/pointer types; expected {expected.Key}.");
				return;
			}
			if (expected.IsReference) {
				if (!actual.SemanticType.IsReference || expected.ElementType is null || actual.SemanticType.ElementType is null
					|| !string.Equals(expected.ElementType.Key, actual.SemanticType.ElementType.Key, StringComparison.Ordinal))
					Error(span, $"Type mismatch: expected {expected.Key}, got {actualKey}.");
				return;
			}
			if (expected.FunctionPointer is not null) {
				if (actual.FunctionPointer is null || !FunctionPointerSignaturesEqual(expected.FunctionPointer, actual.FunctionPointer))
					Error(span, $"Type mismatch: expected function pointer '{expected.Key}', got '{actualKey}'.");
				else if (!expected.IsNullable && actual.IsNullable)
					Error(span, $"Type mismatch: nullable function pointer '{actualKey}' cannot be used as non-nullable '{expected.Key}' without a null check/assertion.");
				return;
			}
			if (expected.ObjectType is not null && actual.SemanticType.ObjectType is not null) {
				var actualObject = actual.SemanticType.ObjectType;
				var compatible = expected.ObjectType.IsInterface
					? actualObject.Implements(expected.ObjectType)
					: actualObject.IsSameOrDerivedFrom(expected.ObjectType);
				if (!compatible)
					Error(span, $"Type mismatch: object '{actualObject.Key}' is not assignable to '{expected.ObjectType.Key}'.");
				if (!expected.IsNullable && actual.IsNullable)
					Error(span, $"Type mismatch: nullable '{actualKey}' cannot be used as non-nullable '{expected.Key}' without a null check/assertion.");
				return;
			}
			if (expected.Union is not null || actual.Union is not null) {
				if (!string.Equals(expected.Key, actualKey, StringComparison.Ordinal))
					Error(span, $"Type mismatch: expected {expected.Key}, got {actualKey}.");
			}
			else if (expected.LowType == CyberLowType.Ptr && expected.Key != "ptr" && !expected.IsNullable
					 && actualKey.EndsWith('?')) {
				Error(span, $"Type mismatch: nullable '{actualKey}' cannot be used as non-nullable '{expected.Key}' without a null check/assertion.");
			}
		}

		private static string LowTypeKey(CyberLowType type) => type switch {
			CyberLowType.Void => "void",
			CyberLowType.Bool => "bool",
			CyberLowType.I8 => "i8",
			CyberLowType.I16 => "i16",
			CyberLowType.I32 => "i32",
			CyberLowType.I64 => "i64",
			CyberLowType.U8 => "u8",
			CyberLowType.U16 => "u16",
			CyberLowType.U32 => "u32",
			CyberLowType.U64 => "u64",
			CyberLowType.F32 => "f32",
			CyberLowType.F64 => "f64",
			CyberLowType.Isize => "isize",
			CyberLowType.Usize => "usize",
			CyberLowType.Ptr => "ptr",
			_ => type.ToString()
		};

		private void Error(TextSpan span, string message) => _compilation.Add(_symbol.FilePath, span, message);

		private void Warning(TextSpan span, string message, string? code = null) =>
			_compilation.Add(_symbol.FilePath, span, message, CyberDiagnosticSeverity.Warning, code);

		private static bool IsInteger(CyberLowType? type) => type is
			CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or
			CyberLowType.U8 or CyberLowType.U16 or CyberLowType.U32 or CyberLowType.U64 or
			CyberLowType.Isize or CyberLowType.Usize;

		private static bool IsNumeric(CyberLowType? type) => IsInteger(type) || type is CyberLowType.F32 or CyberLowType.F64;

		private static bool IsSignedNumeric(CyberLowType? type) => type is
			CyberLowType.I8 or CyberLowType.I16 or CyberLowType.I32 or CyberLowType.I64 or CyberLowType.Isize or CyberLowType.F32 or CyberLowType.F64;

		private static CyberLowValue Zero(CyberLowType type) => type switch {
			CyberLowType.Bool => CyberLowValue.Bool(false),
			CyberLowType.I8 => CyberLowValue.I8(0),
			CyberLowType.I16 => CyberLowValue.I16(0),
			CyberLowType.I32 => CyberLowValue.I32(0),
			CyberLowType.I64 => CyberLowValue.I64(0),
			CyberLowType.U8 => CyberLowValue.U8(0),
			CyberLowType.U16 => CyberLowValue.U16(0),
			CyberLowType.U32 => CyberLowValue.U32(0),
			CyberLowType.U64 => CyberLowValue.U64(0),
			CyberLowType.Isize => CyberLowValue.Isize(0),
			CyberLowType.Usize => CyberLowValue.Usize(0),
			CyberLowType.F32 => CyberLowValue.F32(0),
			CyberLowType.F64 => CyberLowValue.F64(0),
			CyberLowType.Ptr => CyberLowValue.Ptr(0),
			_ => CyberLowValue.I32(0)
		};

		private static CyberLowValue One(CyberLowType type) => type switch {
			CyberLowType.I8 => CyberLowValue.I8(1),
			CyberLowType.I16 => CyberLowValue.I16(1),
			CyberLowType.I32 => CyberLowValue.I32(1),
			CyberLowType.I64 => CyberLowValue.I64(1),
			CyberLowType.U8 => CyberLowValue.U8(1),
			CyberLowType.U16 => CyberLowValue.U16(1),
			CyberLowType.U32 => CyberLowValue.U32(1),
			CyberLowType.U64 => CyberLowValue.U64(1),
			CyberLowType.Isize => CyberLowValue.Isize(1),
			CyberLowType.Usize => CyberLowValue.Usize(1),
			_ => throw new InvalidOperationException($"No integer one for {type}.")
		};
	}
}
