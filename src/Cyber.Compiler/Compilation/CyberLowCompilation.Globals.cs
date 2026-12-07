using Cyber.Compiler.Lowering;
using Cyber.Compiler.Syntax;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private readonly List<RuntimeGlobalSymbol> _runtimeGlobals = [];
	// A lexical name may be defined by several directly imported source modules.
	// Runtime indices remain unique and alias resolution selects the declaring file.
	private readonly Dictionary<string, List<RuntimeGlobalSymbol>> _runtimeGlobalsByName = new(StringComparer.Ordinal);

	private sealed record RuntimeGlobalSymbol(
		int Index, string Name, string FilePath, ResolvedType Type,
		CyberLowValue InitialValue, bool Mutable, CyberNativePlacement? NativePlacement,
		int StorageBytes = 0, byte[]? InitialBytes = null, int StorageAlignment = 0);

	private bool TryGetRuntimeGlobal(string name, string requesterPath, out RuntimeGlobalSymbol symbol,
		string? explicitOwnerPath = null) {
		// Static fields may be registered lazily by newly specialized declarations.
		// Do not stop at the first matching source file: names belong to modules.
		if (!_runtimeGlobalsByName.ContainsKey(name)) {
			var separator = name.IndexOf('.');
			if (separator > 0 && separator < name.Length - 1) {
				var typeName = name[..separator];
				var fieldName = name[(separator + 1)..];
				foreach (var source in _graph.Files) {
					foreach (var type in source.SyntaxTree.Root.Members.OfType<TypeDeclarationSyntax>()) {
						if (type.Name != typeName || type.TypeParameters.Count != 0) continue;
						foreach (var field in type.Members.OfType<FieldDeclarationSyntax>()) {
							if (field.Name != fieldName || field.BindingKind == SyntaxKind.ConstKeyword
								|| !HasModifier(field.Modifiers, SyntaxKind.StaticKeyword)) continue;
							if (!_runtimeGlobals.Any(global => global.Name == name &&
								CyberPath.Comparer.Equals(global.FilePath, source.Path)))
								RegisterRuntimeGlobal(source.Path, typeName, field);
						}
					}
				}
			}
		}
		if (_runtimeGlobalsByName.TryGetValue(name, out var candidates)) {
			var owner = explicitOwnerPath ?? requesterPath;
			var local = candidates.FirstOrDefault(global => CyberPath.Comparer.Equals(global.FilePath, owner));
			if (local is not null) {
				symbol = local;
				return true;
			}
			// An explicit module alias never falls back to another module.
			if (explicitOwnerPath is null && candidates.Count == 1) {
				symbol = candidates[0];
				return true;
			}
			if (explicitOwnerPath is null && candidates.Count > 1)
				Add(requesterPath, default,
					$"Ambiguous module global '{name}' is declared in multiple sources. Qualify it with an import alias.");
		}
		symbol = null!;
		return false;
	}

	private void AddRuntimeGlobal(RuntimeGlobalSymbol symbol) {
		_runtimeGlobals.Add(symbol);
		if (!_runtimeGlobalsByName.TryGetValue(symbol.Name, out var candidates))
			_runtimeGlobalsByName[symbol.Name] = candidates = [];
		candidates.Add(symbol);
	}

	private string GetLowGlobalName(RuntimeGlobalSymbol global) {
		if (!_runtimeGlobalsByName.TryGetValue(global.Name, out var matches) || matches.Count < 2)
			return global.Name;
		// Use a project-relative identity so moving the project directory does not
		// change internal names or break deterministic object and assembly output.
		var relativePath = Path.GetRelativePath(_project.ProjectDirectory, global.FilePath)
			.Replace('\\', '/');
		var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(relativePath));
		return "__module_" + Convert.ToHexString(hash)[..16] + "_" + global.Name;
	}

	private void CollectRuntimeGlobals() {
		foreach (var source in _graph.Files) {
			foreach (var member in source.SyntaxTree.Root.Members) {
				if (member is FieldDeclarationSyntax field) {
					if (field.BindingKind == SyntaxKind.ConstKeyword)
						RejectPlacementOnUnbackedStorage(source.Path, field.Attributes);
					else
						RegisterRuntimeGlobal(source.Path, null, field);
				} else if (member is TypeDeclarationSyntax type) {
					if (!HasCLayout(type))
						RejectPlacementOnUnbackedStorage(source.Path, type.Attributes);
					else
						RejectInvalidCAbiPlacement(source.Path, type.Attributes);
					foreach (var fieldMember in type.Members.OfType<FieldDeclarationSyntax>()) {
						if (fieldMember.BindingKind == SyntaxKind.ConstKeyword
							|| !HasModifier(fieldMember.Modifiers, SyntaxKind.StaticKeyword)) {
							// [Align] on C fields is consumed by the C ABI layout pass.
							if (!HasCLayout(type) || fieldMember.BindingKind == SyntaxKind.ConstKeyword)
								RejectPlacementOnUnbackedStorage(source.Path, fieldMember.Attributes);
							else
								RejectInvalidCAbiFieldPlacement(source.Path, fieldMember.Attributes);
							continue;
						}
						if (type.TypeParameters.Count != 0) {
							Add(source.Path, fieldMember.Span,
								"Runtime static fields of generic types require per-specialization storage and are not enabled yet.");
							continue;
						}
						RegisterRuntimeGlobal(source.Path, type.Name, fieldMember);
					}
				}
			}
		}
	}

	// Storage-only aggregates deliberately contain no managed references. GC-aware
	// globals require a separate lifetime/root contract and are rejected here.
	private void RegisterRuntimeGlobal(string path, string? ownerType, FieldDeclarationSyntax declaration) {
		var name = ownerType is null ? declaration.Name : ownerType + "." + declaration.Name;
		if ((_runtimeGlobalsByName.TryGetValue(name, out var existingGlobals)
			&& existingGlobals.Any(global => CyberPath.Comparer.Equals(global.FilePath, path)))
			|| _moduleConstantsByName.ContainsKey(name)
			|| _staticConstantsByQualifiedName.ContainsKey(name)) {
			Add(path, declaration.Span, $"Duplicate module global '{name}'.");
			return;
		}
		if (ownerType is null && (_typesByName.ContainsKey(name)
			|| _typeAliasesByName.ContainsKey(name) || _delegatesByName.ContainsKey(name))) {
			Add(path, declaration.Span, $"Global '{name}' conflicts with an existing type name.");
			return;
		}

		ResolvedType? type = null;
		int storageBytes = 0;
		byte[]? initialBytes = null;
		int naturalAlignment = 1;
		bool aggregateStorage = false;

		if (declaration.Type is ArrayTypeSyntax { Length: not null } fixedArray) {
			if (!TryEvaluatePositiveArrayLength(path, fixedArray.Length!, out var count)) {
				Add(path, fixedArray.Span, $"Global fixed array '{name}' requires a positive compile-time integer length.");
				return;
			}
			var element = ResolveSemanticType(path, fixedArray.ElementType, allowVoid: false);
			if (element is null) return;
			if (element.IsReference || element.IsNullable || element.IsReadonlyReference ||
				element.ObjectType is not null || element.LowType == CyberLowType.Void ||
				element.Union is not null || element.AwaitedType is not null) {
				Add(path, fixedArray.Span, $"Global fixed array '{name}' requires unmanaged scalar or [Layout(.C)] elements.");
				return;
			}
			naturalAlignment = SemanticStorageAlignment(element);
			var elementSize = SemanticStorageSize(element);
			if ((long)elementSize * count > 64L * 1024 * 1024) {
				Add(path, fixedArray.Span, $"Global fixed array '{name}' exceeds the 64 MiB storage limit.");
				return;
			}
			storageBytes = checked(elementSize * count);
			aggregateStorage = true;
			type = new ResolvedType(CyberLowType.Ptr, $"{element.Key}[{count}]", ElementType: element);
			if (declaration.Initializer is not null) {
				if (declaration.Initializer is not ArrayLiteralExpressionSyntax literal ||
					literal.Elements.Count != count) {
					Add(path, declaration.Initializer.Span,
						$"Global array '{name}' requires exactly {count} compile-time elements in an array literal.");
					return;
				}
				if (element.CAbiType is { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union }) {
					Add(path, declaration.Initializer.Span,
						$"Global array '{name}' cannot yet use aggregate element initializers; declare zero-initialized storage.");
					return;
				}
				initialBytes = new byte[storageBytes];
				var endian = Cyber.Compiler.Project.CyberTargetDataModel.Resolve(_project.Target).Endian;
				for (var i = 0; i < count; i++) {
					var item = EvaluateConstantExpression(path, literal.Elements[i], element);
					if (item?.Scalar is not { } scalar || scalar.Type != element.LowType) {
						Add(path, literal.Elements[i].Span,
							$"Global array '{name}' element {i} requires a compile-time '{element.Key}' scalar.");
						return;
					}
					for (var byteIndex = 0; byteIndex < elementSize; byteIndex++) {
						var shift = 8 * (endian == "big" ? elementSize - 1 - byteIndex : byteIndex);
						initialBytes[checked(i * elementSize + byteIndex)] = (byte)(scalar.Bits >> shift);
					}
				}
			}
		} else {
			if (declaration.Type is not null)
				type = ResolveSemanticType(path, declaration.Type, allowVoid: false);
			if (type is { CAbiType: { Kind: CAbiTypeKind.Struct or CAbiTypeKind.Union } cAbi }) {
				BuildCAbiTypeLayout(cAbi);
				if (declaration.Initializer is not null) {
					Add(path, declaration.Initializer.Span,
						$"Global C aggregate '{name}' currently supports zero initialization only; initialize fields at runtime.");
					return;
				}
				naturalAlignment = cAbi.Alignment;
				storageBytes = cAbi.Size;
				aggregateStorage = true;
			} else {
				CompileTimeConstantValue? value = null;
				if (declaration.Initializer is not null)
					value = EvaluateConstantExpression(path, declaration.Initializer, type);
				type ??= value?.Type;
				if (type is null) {
					Add(path, declaration.Span, $"Global '{name}' requires a type or constant initializer.");
					return;
				}
				if (type.IsReference || type.IsNullable || type.IsReadonlyReference
					|| type.ObjectType is not null || type.CAbiType is not null
					|| type.LowType is CyberLowType.Ptr or CyberLowType.Void) {
					Add(path, declaration.Span, $"Global '{name}' requires an unmanaged scalar, fixed array, or [Layout(.C)] aggregate; managed globals need GC-root/lifetime support.");
					return;
				}
				if (declaration.BindingKind == SyntaxKind.LetKeyword && declaration.Initializer is null) {
					Add(path, declaration.Span, $"Immutable global '{name}' requires a constant initializer.");
					return;
				}
				if (declaration.Initializer is not null && (value?.Scalar is null
					|| !ConstantTypesCompatible(type, value.Value.Type))) {
					Add(path, declaration.Span, $"Global '{name}' initializer must be a compatible compile-time scalar expression.");
					return;
				}
				var scalarValue = value?.Scalar ?? (type.LowType switch {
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
					_ => throw new InvalidOperationException("Unexpected scalar type for global.")
				});
				if (scalarValue.Type != type.LowType) {
					Add(path, declaration.Span, $"Global '{name}' initializer has type '{scalarValue.Type}' but storage is '{type.LowType}'; use an explicit cast.");
					return;
				}
				var scalarPlacement = ReadNativePlacement(path, declaration.Attributes, allowThreadLocal: true);
				naturalAlignment = SemanticStorageAlignment(type);
				if (scalarPlacement?.Alignment is > 0 && scalarPlacement.Alignment < naturalAlignment) {
					Add(path, declaration.Span, $"Global '{name}' requires alignment of at least {naturalAlignment} bytes for its {type.Key} storage.");
					return;
				}
				var scalarSymbol = new RuntimeGlobalSymbol(_runtimeGlobals.Count, name, path, type, scalarValue,
					declaration.BindingKind == SyntaxKind.VarKeyword, scalarPlacement);
				AddRuntimeGlobal(scalarSymbol);
				return;
			}
		}

		if (type is null || !aggregateStorage || storageBytes <= 0) {
			Add(path, declaration.Span, $"Global '{name}' has unsupported storage type.");
			return;
		}
		if (declaration.BindingKind == SyntaxKind.LetKeyword && declaration.Initializer is null) {
			Add(path, declaration.Span, $"Immutable global '{name}' requires a constant initializer.");
			return;
		}
		var placement = ReadNativePlacement(path, declaration.Attributes, allowThreadLocal: true);
		if (placement?.Alignment is > 0 && placement.Alignment < naturalAlignment) {
			Add(path, declaration.Span,
				$"Global '{name}' requires alignment of at least {naturalAlignment} bytes for its {type.Key} storage.");
			return;
		}
		// Low IR pointer value is a STORAGE MARKER, not a pointer stored in this global.
		var symbol = new RuntimeGlobalSymbol(_runtimeGlobals.Count, name, path, type,
			CyberLowValue.Ptr(0), declaration.BindingKind == SyntaxKind.VarKeyword,
			placement, storageBytes, initialBytes, Math.Max(naturalAlignment, placement?.Alignment ?? 0));
		AddRuntimeGlobal(symbol);
	}
}
