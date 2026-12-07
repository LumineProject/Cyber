using System.Diagnostics;
using System.Text.Json;

namespace Cyber.Compiler.Infrastructure;

public enum CyberCompilationPhase {
	ParseSourceGraph,
	BindDeclarations,
	RegisterAbiTypes,
	ResolveTypes,
	LayoutTypes,
	EvaluateConstants,
	BindFunctions,
	ValidateDeclarations,
	AnalyzeEffects,
	LowerFunctions,
	ResolveEntryPoint,
	BuildReflectionMetadata,
	VerifyLowIr,
	EmitBackend,
	NativeToolchain
}

/// <summary>
/// Low-overhead compiler phase tracing. Set CYBER_TRACE_FILE to a JSONL path to collect timings.
/// Tracing is optional and never changes build results.
/// </summary>
public static class CyberCompilationTrace {
	private static readonly object Gate = new();

	public static IDisposable Measure(string project, CyberCompilationPhase phase) => new Scope(project, phase);

	private sealed class Scope(string project, CyberCompilationPhase phase) : IDisposable {
		private readonly long _start = Stopwatch.GetTimestamp();
		private bool _disposed;

		public void Dispose() {
			if (_disposed) return;
			_disposed = true;
			var elapsed = Stopwatch.GetElapsedTime(_start);
			var path = Environment.GetEnvironmentVariable("CYBER_TRACE_FILE");
			if (string.IsNullOrWhiteSpace(path)) return;
			var line = JsonSerializer.Serialize(new {
				timestampUtc = DateTimeOffset.UtcNow,
				project,
				phase = phase.ToString(),
				elapsedMilliseconds = elapsed.TotalMilliseconds,
				processId = Environment.ProcessId
			});
			try {
				var fullPath = Path.GetFullPath(path);
				Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
				lock (Gate) File.AppendAllText(fullPath, line + Environment.NewLine);
			} catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}
	}
}
