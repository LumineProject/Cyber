using Cyber.Compiler.Syntax;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

// Source-module name binding lives in its own compilation layer; native/C ABI
// exports and CYLIB declarations retain their existing identities for now.
public sealed partial class CyberLowCompilation {
	// Import aliases are lexically scoped to their importing file. Symbol ownership is
	// verified against the *direct* imported source/CYLIB, never its transitive deps.
	private readonly Dictionary<string, Dictionary<string,
		HashSet<string>>> _moduleAliasesByFile = new(CyberPath.Comparer);

	// Only declarations visible outside the imported source file may be accessed.
	private static bool IsVisibleThroughModuleAlias(IReadOnlyList<ModifierSyntax> modifiers) =>
		!modifiers.Any(modifier => modifier.Kind is
			SyntaxKind.PrivKeyword or SyntaxKind.ProtKeyword or SyntaxKind.InternKeyword);

	/// <summary>
	/// Resolves an alias-qualified name in its importing file. Returns false for names
	/// without a module alias. Only direct imports are visible (no transitive re-exports).
	/// </summary>
	private bool TryResolveAliasedName(string filePath, string name, out string resolved, out string? error) =>
		TryResolveAliasedName(filePath, name, out resolved, out _, out error);

	// Preserve the *declaring file* across name lookup.  A textual name alone is
	// insufficient when two directly imported modules both export Add(i32).
	private bool TryResolveAliasedName(string filePath, string name, out string resolved, out string? ownerPath,
		out string? error) {
		resolved = name;
		ownerPath = null;
		error = null;
		var dot = name.IndexOf('.');
		if (dot <= 0 || !_moduleAliasesByFile.TryGetValue(filePath, out var aliases)
			|| !aliases.TryGetValue(name[..dot], out var targets))
			return false;

		var alias = name[..dot];
		var tail = name[(dot + 1)..];
		var first = tail.Split('.')[0];
		if (string.IsNullOrEmpty(first)) {
			error = $"Expected a declaration after module alias '{alias}'.";
			return true;
		}

		var owners = _graph.Files.Where(source => targets.Contains(source.Path)
			&& source.SyntaxTree.Root.Members.Any(member => member switch {
				FunctionDeclarationSyntax fn => fn.Name == first && IsVisibleThroughModuleAlias(fn.Modifiers),
				TypeDeclarationSyntax type => type.Name == first && IsVisibleThroughModuleAlias(type.Modifiers),
				TypeAliasDeclarationSyntax type => type.Name == first && IsVisibleThroughModuleAlias(type.Modifiers),
				DelegateDeclarationSyntax type => type.Name == first && IsVisibleThroughModuleAlias(type.Modifiers),
				FieldDeclarationSyntax field => field.Name == first && IsVisibleThroughModuleAlias(field.Modifiers),
				_ => false
			})).ToArray();
		if (owners.Length == 0) {
			error = $"Module alias '{alias}' has no exported declaration '{first}' (imported modules do not re-export their dependencies).";
			return true;
		}
		if (owners.Length > 1) {
			error = $"Module alias '{alias}' is ambiguous: '{first}' occurs in multiple directly imported modules.";
			return true;
		}
		// An explicitly private/protected/internal static method remains inaccessible
		// through an alias even if its containing type is public.
		var secondDot = tail.IndexOf('.');
		if (secondDot > 0) {
			var memberName = tail[(secondDot + 1)..].Split('.')[0];
			var owner = owners[0].SyntaxTree.Root.Members.OfType<TypeDeclarationSyntax>()
				.FirstOrDefault(type => type.Name == first);
			if (owner?.Members.OfType<FieldDeclarationSyntax>().Any(field => field.Name == memberName &&
				!IsVisibleThroughModuleAlias(field.Modifiers)) == true) {
				error = $"Field '{first}.{memberName}' is not visible through module alias '{alias}'.";
				return true;
			}
			if (owner?.Members.OfType<FunctionDeclarationSyntax>().Any(fn => fn.Name == memberName &&
				!IsVisibleThroughModuleAlias(fn.Modifiers)) == true) {
				error = $"Method '{first}.{memberName}' is not visible through module alias '{alias}'.";
				return true;
			}
		}
		resolved = tail;
		ownerPath = owners[0].Path;
		return true;
	}

	private bool IsModuleAliasReference(string filePath, string? name) {
		if (name is null || !_moduleAliasesByFile.TryGetValue(filePath, out var aliases)) return false;
		var dot = name.IndexOf('.');
		return dot > 0 && aliases.ContainsKey(name[..dot]);
	}
}
