using System.Collections.Concurrent;
using Cyber.Compiler.Infrastructure;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

/// <summary>
/// Process-local immutable source/syntax cache shared by batch builds, IDE analysis and
/// generator re-entry. Cached syntax is reused only for identical source contents:
/// file size and timestamp alone are not reliable (rapid edits can preserve both).
/// Source overrides deliberately bypass the cache.
/// </summary>
internal static class CyberSourceDocumentCache {
	private sealed record Entry(string Text, SyntaxTree Tree);
	private static readonly ConcurrentDictionary<string, Entry> Entries = new(CyberPath.Comparer);

	public static (string Text, SyntaxTree Tree) Read(string path) {
		var full = CyberPath.Normalize(path);
		// The file must be read even when size and LastWriteTimeUtc have not changed:
		// e.g. two different 41-byte sources written within a filesystem timestamp tick.
		// Only the parse tree is cached, not the contents of the file itself.
		var text = File.ReadAllText(full);
		if (Entries.TryGetValue(full, out var cached)
			&& string.Equals(cached.Text, text, StringComparison.Ordinal))
			return (cached.Text, cached.Tree);

		var tree = CyberFrontend.Parse(text);
		Entries[full] = new Entry(text, tree);
		return (text, tree);
	}

	public static (string Text, SyntaxTree Tree) ParseOverride(string text) {
		text ??= string.Empty;
		return (text, CyberFrontend.Parse(text));
	}
}
