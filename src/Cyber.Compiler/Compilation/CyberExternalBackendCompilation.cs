using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cyber.Compiler.Infrastructure;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;

namespace Cyber.Compiler.Compilation;

public sealed record CyberExternalBackendBuildResult(
	CyberProject Project,
	CyberSourceGraph SourceGraph,
	string? LowIrPath,
	IReadOnlyList<CyberCompilationDiagnostic> Diagnostics,
	CyberProcessResult? BackendProcess) {
	public bool Success => LowIrPath is not null
		&& Diagnostics.All(x => x.Severity != CyberDiagnosticSeverity.Error)
		&& BackendProcess is { ExitCode: 0, TimedOut: false }
		&& File.Exists(Project.OutputPath);
}

/// <summary>
/// Versioned, out-of-process backend ABI. A configured backend executable declares
/// capabilities via --cyber-backend-info, then receives a JSON request path via
/// --cyber-backend-compile. The compiler writes the canonical, verified Low IR to
/// a separate JSON file and requires the expected artifact to be created.
/// </summary>
public static class CyberExternalBackendCompilation {
	public const int ProtocolVersion = 1;

	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		Converters = { new JsonStringEnumConverter() }
	};

	public static CyberExternalBackendBuildResult Build(CyberProject project) {
		if (project.Target.Backend != CyberBackendKind.External || project.Target.ExternalBackend is null ||
			!project.Target.IsNative)
			throw new ArgumentException("An external native backend is required.", nameof(project));
		var low = CyberLowCompilation.Build(project);
		var diagnostics = low.Diagnostics.ToList();
		if (!low.Success || low.Module is null)
			return new(project, low.SourceGraph, null, diagnostics, null);

		Directory.CreateDirectory(project.IntermediateDirectory);
		Directory.CreateDirectory(Path.GetDirectoryName(project.OutputPath)!);
		var lowIrPath = Path.Combine(project.IntermediateDirectory, project.Name + ".lowir.v1.json");
		try {
			var plugin = project.Target.ExternalBackend;
			ValidatePluginManifest(project, low.Module, plugin);
			File.WriteAllText(lowIrPath, JsonSerializer.Serialize(low.Module, JsonOptions));
			var packageInputs = CyberNativeCompilation.MaterializeNativePackageInputs(project, low.SourceGraph,
				diagnostics);
			if (diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error))
				return new(project, low.SourceGraph, lowIrPath, diagnostics, null);
			var requestPath = Path.Combine(project.IntermediateDirectory, project.Name + ".backend-request.v1.json");
			var request = new {
				protocolVersion = ProtocolVersion,
				backendId = project.Target.BackendId,
				profile = project.Language.Profile.ToString().ToLowerInvariant(),
				projectFile = project.ProjectFile,
				projectRoot = project.ProjectDirectory,
				outputPath = project.OutputPath,
				outputType = project.OutputType.ToString().ToLowerInvariant(),
				libraryKind = project.Target.NativeLibraryKind.ToString().ToLowerInvariant(),
				optimization = project.Optimization.ToString().ToLowerInvariant(),
				lowIrPath,
				target = new {
					triple = project.Target.Triple ?? "host",
					project.Target.Cpu,
					project.Target.Features,
					project.Target.Endian,
					pointerBits = CyberTargetDataModel.PointerBits(project.Target),
					project.Target.Freestanding,
					project.Target.Sysroot
				},
				link = new {
					project.Target.LinkerScript,
					project.Target.EntrySymbol,
					project.Link.Driver,
					project.Link.Tool,
					project.Link.Script,
					project.Link.MapFile,
					project.Link.NoStandardLibrary,
					project.Link.SearchPaths,
					project.Link.Libraries,
					project.Link.Arguments,
					packageInputs
				}
			};
			File.WriteAllText(requestPath, JsonSerializer.Serialize(request, JsonOptions));
			// Prevent a stale output from making a backend that did no work appear successful.
			if (File.Exists(project.OutputPath)) File.Delete(project.OutputPath);
			var run = Run(plugin, [.. plugin.Arguments, "--cyber-backend-compile", requestPath],
				project.ProjectDirectory);
			if (run.ExitCode != 0 || run.TimedOut || !File.Exists(project.OutputPath)) {
				var reason = run.TimedOut ? "timed out" : run.ExitCode != 0
					? $"failed (exit code {run.ExitCode})" : "did not create the requested output artifact";
				diagnostics.Add(new(project.RootSource, default,
					$"External backend '{project.Target.BackendId}' {reason}: {run.StandardError.Trim()}",
					CyberDiagnosticSeverity.Error));
			}
			return new(project, low.SourceGraph, lowIrPath, diagnostics, run);
		} catch (Exception e) when (e is InvalidDataException or IOException or Win32Exception or JsonException or ArgumentException or InvalidOperationException) {
			diagnostics.Add(new(project.RootSource, default,
				$"External backend '{project.Target.BackendId}' failed: {e.Message}",
				CyberDiagnosticSeverity.Error));
			return new(project, low.SourceGraph, lowIrPath, diagnostics, null);
		}
	}

	private static CyberProcessResult Run(CyberExternalBackendOptions plugin, IEnumerable<string> args,
		string directory) =>
		CyberProcessRunner.Run(plugin.Executable, args, directory, TimeSpan.FromSeconds(plugin.TimeoutSeconds));

	private static void ValidatePluginManifest(CyberProject project, CyberLowModule module,
		CyberExternalBackendOptions plugin) {
		var response = Run(plugin, [.. plugin.Arguments, "--cyber-backend-info"], project.ProjectDirectory);
		if (response.ExitCode != 0 || response.TimedOut)
			throw new InvalidDataException($"Backend capability handshake failed: {response.StandardError.Trim()}");
		using var doc = JsonDocument.Parse(response.StandardOutput);
		var info = doc.RootElement;
		if (!info.TryGetProperty("protocolVersion", out var protocol)
			|| protocol.GetInt32() != ProtocolVersion)
			throw new InvalidDataException("Backend protocol version mismatch (expected v1).");
		if (!info.TryGetProperty("id", out var id) || !string.Equals(id.GetString(), project.Target.BackendId,
			StringComparison.Ordinal))
			throw new InvalidDataException($"Backend identity mismatch (expected '{project.Target.BackendId}').");
		var profile = project.Language.Profile.ToString().ToLowerInvariant();
		if (!Contains(info, "supportedProfiles", profile, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException($"Backend does not declare support for profile '{profile}'.");
		if (!Contains(info, "supportedTriples", project.Target.Triple ?? "host", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException($"Backend does not declare support for target '{project.Target.Triple ?? "host"}'.");
		var pointerBits = CyberTargetDataModel.PointerBits(project.Target);
		if (!info.TryGetProperty("pointerBits", out var width) || width.GetInt32() != pointerBits)
			throw new InvalidDataException($"Backend pointer ABI mismatch (expected {pointerBits} bits).");
		var endian = CyberTargetDataModel.Resolve(project.Target).Endian;
		if (!info.TryGetProperty("endian", out var byteOrder) || !string.Equals(byteOrder.GetString(), endian,
			StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException($"Backend endianness mismatch (expected {endian}).");
		var supportedOps = GetStrings(info, "supportedOpcodes").ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (supportedOps.Count == 0)
			throw new InvalidDataException("Backend must explicitly declare supportedOpcodes.");
		foreach (var function in module.Functions)
			foreach (var instruction in function.Code)
				if (!supportedOps.Contains(instruction.Op.ToString()))
					throw new InvalidDataException($"Backend '{project.Target.BackendId}' does not support Low IR operation {instruction.Op} (function {function.Name}).");
	}

	private static bool Contains(JsonElement root, string name, string value, StringComparison comparison) =>
		GetStrings(root, name).Any(x => string.Equals(x, value, comparison));

	private static IEnumerable<string> GetStrings(JsonElement root, string name) {
		if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException($"Backend handshake requires '{name}' array.");
		foreach (var element in property.EnumerateArray()) {
			if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
				throw new InvalidDataException($"Backend handshake '{name}' must contain non-empty strings.");
			yield return element.GetString()!;
		}
	}
}
