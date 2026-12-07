using Cyber.Compiler.Syntax;

namespace Cyber.Compiler;

/// <summary>
/// Unified entry point for the Cyber source frontend currently implemented by Lumine.
/// Semantic binding/lowering to bytecode is the next compiler stage; parsing is complete independently.
/// </summary>
public static class CyberFrontend {
	public static SyntaxTree Parse(string source) => SyntaxTree.Parse(source);
	public static SyntaxTree ParseFile(string path) => SyntaxTree.ParseFile(path);
}
