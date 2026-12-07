using Cyber.Compiler.Syntax;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

public sealed partial class CyberLowCompilation {
	private sealed partial class FunctionEmitter {
		// A type alias is a transparent type identity, not a second namespace of
		// executable symbols. Closed generic methods are registered under the
		// specialization's ObjectType.Key, never under the alias spelling.
		// Run after lexical module-alias resolution, preserving its visibility
		// checks. Do not treat locals/globals/constants as type receivers.
		private bool TryCanonicalizeStaticAlias(ref string callableName, string? ownerPath, TextSpan span) {
			var dot = callableName.LastIndexOf('.');
			if (dot <= 0) return false;
			var owner = callableName[..dot];
			if (!_compilation._typeAliasesByName.TryGetValue(owner, out var alias)) return false;
			if (ownerPath is not null) {
				if (!CyberPath.Comparer.Equals(ownerPath, alias.FilePath)) return false;
			} else if (FindLocal(owner) is not null
				|| _compilation.TryGetRuntimeGlobal(owner, _symbol.FilePath, out _)
				|| _compilation.TryGetModuleConstant(owner, out _))
				return false;

			var type = _compilation.ResolveSemanticType(alias.FilePath,
				new NamedTypeSyntax(owner, [], span), allowVoid: false);
			if (type?.ObjectType is not { } objectType || type.IsNullable || type.IsReference)
				return false;

			// Do not widen module-alias visibility to transitive declarations.
			// The existing owner-path/member-visibility filter remains authoritative.
			if (ownerPath is not null && !CyberPath.Comparer.Equals(ownerPath, objectType.FilePath))
				return false;
			callableName = objectType.Key + callableName[dot..];
			return true;
		}
	}
}
