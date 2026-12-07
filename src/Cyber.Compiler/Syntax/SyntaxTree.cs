namespace Cyber.Compiler.Syntax;

public sealed class SyntaxTree {
	private SyntaxTree(string text, IReadOnlyList<SyntaxToken> tokens, CompilationUnitSyntax root) {
		Text = text;
		Source = new SourceText(text);
		Tokens = tokens;
		Root = root;
	}

	public string Text { get; }
	public SourceText Source { get; }
	public IReadOnlyList<SyntaxToken> Tokens { get; }
	public CompilationUnitSyntax Root { get; }
	public IReadOnlyList<Diagnostic> Diagnostics => Root.Diagnostics;

	public static SyntaxTree Parse(string text) {
		var parser = new Parser(text);
		var root = parser.ParseCompilationUnit();
		return new SyntaxTree(text, parser.Tokens, root);
	}

	public SyntaxTree WithRoot(CompilationUnitSyntax root) => new(Text, Tokens, root);

	public static SyntaxTree ParseFile(string path) => Parse(File.ReadAllText(path));
}
