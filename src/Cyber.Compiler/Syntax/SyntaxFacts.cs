namespace Cyber.Compiler.Syntax;

public static class SyntaxFacts {
	public static bool IsKeyword(SyntaxKind kind) => kind is >= SyntaxKind.FnKeyword and <= SyntaxKind.SetKeyword;
}
