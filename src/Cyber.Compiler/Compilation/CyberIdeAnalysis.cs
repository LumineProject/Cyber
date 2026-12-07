using System.Text.Json;
using Cyber.Compiler.Project;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

public sealed record CyberIdeDiagnostic(
	string File,
	int Start,
	int Length,
	string Severity,
	string Message);

public sealed record CyberIdeAnalysisModel(
	string Project,
	bool Success,
	IReadOnlyList<CyberIdeSymbol> Symbols,
	IReadOnlyList<CyberIdeDiagnostic> Diagnostics);

public static class CyberIdeAnalyzer {
	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase
	};

	public static CyberIdeAnalysisModel Analyze(
		CyberProject project,
		IReadOnlyDictionary<string, string>? sourceOverrides = null) {
		var low = CyberLowCompilation.Build(project, sourceOverrides);
		var symbols = CyberIdeSymbolCollector.Collect(project, low.SourceGraph).Symbols;
		var diagnostics = low.Diagnostics
			.Select(diagnostic => new CyberIdeDiagnostic(
				diagnostic.FilePath,
				diagnostic.Span.Start,
				diagnostic.Span.Length,
				diagnostic.Severity switch {
					CyberDiagnosticSeverity.Info => "info",
					CyberDiagnosticSeverity.Warning => "warning",
					_ => "error"
				},
				diagnostic.Message))
			.ToArray();

		return new CyberIdeAnalysisModel(
			project.ProjectFile,
			low.Success,
			symbols,
			diagnostics);
	}


	public static CyberIdeAnalysisModel AnalyzeSyntax(
		CyberProject project,
		string sourcePath,
		IReadOnlyDictionary<string, string>? sourceOverrides = null) {
		var fullPath = Path.IsPathRooted(sourcePath)
			? Path.GetFullPath(sourcePath)
			: Path.GetFullPath(Path.Combine(project.ProjectDirectory, sourcePath));
		string text;
		if (sourceOverrides is not null) {
			var match = sourceOverrides.FirstOrDefault(pair =>
				CyberPath.Equals(pair.Key, fullPath));
			text = match.Key is not null ? match.Value : File.ReadAllText(fullPath);
		} else {
			text = File.ReadAllText(fullPath);
		}

		var tree = global::Cyber.Compiler.CyberFrontend.Parse(text);
		var sourceFile = new CyberSourceFile(fullPath, text, tree);
		var graph = new CyberSourceGraph(fullPath, [sourceFile], [], []);
		var symbols = CyberIdeSymbolCollector.Collect(project, graph).Symbols;
		var diagnostics = tree.Diagnostics
			.Select(diagnostic => new CyberIdeDiagnostic(
				fullPath,
				diagnostic.Span.Start,
				diagnostic.Span.Length,
				"error",
				diagnostic.Message))
			.ToArray();

		return new CyberIdeAnalysisModel(
			project.ProjectFile,
			diagnostics.Length == 0,
			symbols,
			diagnostics);
	}

	public static string ToJson(CyberIdeAnalysisModel model) =>
		JsonSerializer.Serialize(model, JsonOptions);
}
