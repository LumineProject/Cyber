using Cyber.Compiler.Backends.Lumine;
using Cyber.Compiler.Project;
using Lumine;

namespace Cyber.Compiler.Compilation;

public sealed record CyberBuildResult(
	CyberProject Project,
	CyberSourceGraph SourceGraph,
	LumineAssembly? Assembly,
	IReadOnlyList<CyberCompilationDiagnostic> Diagnostics) {
	public bool Success => Assembly is not null && Diagnostics.All(d => d.Severity != CyberDiagnosticSeverity.Error);
}

/// <summary>
/// Compatibility/front-door build for the Lumine target. Source semantics are
/// lowered once to backend-neutral Cyber Low IR, then translated to Lumine bytecode.
/// </summary>
public static class CyberCompilation {
	public static CyberBuildResult Build(CyberProject project) {
		var low = CyberLowCompilation.Build(project);
		if (!low.Success || low.Module is null)
			return new CyberBuildResult(project, low.SourceGraph, null, low.Diagnostics);

		var diagnostics = low.Diagnostics.ToList();
		try {
			var assembly = LumineBackend.Emit(project, low.Module);
			LumineVerifier.Verify(assembly);
			return new CyberBuildResult(project, low.SourceGraph, assembly, diagnostics);
		} catch (Exception ex) when (ex is LumineLoadException or InvalidOperationException or ArgumentException) {
			diagnostics.Add(new CyberCompilationDiagnostic(
				project.RootSource,
				default,
				$"Internal Lumine backend error: {ex.Message}",
				CyberDiagnosticSeverity.Error));
			return new CyberBuildResult(project, low.SourceGraph, null, diagnostics);
		}
	}
}
