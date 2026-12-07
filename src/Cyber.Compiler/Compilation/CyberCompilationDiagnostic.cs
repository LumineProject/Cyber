using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed record CyberCompilationDiagnostic(
	string FilePath,
	TextSpan Span,
	string Message,
	CyberDiagnosticSeverity Severity = CyberDiagnosticSeverity.Error,
	string? Code = null) {
	public override string ToString() =>
		CyberDiagnosticFormatter.Format(this, includeSourceExcerpt: false);
}

public enum CyberDiagnosticSeverity {
	Info,
	Warning,
	Error
}
