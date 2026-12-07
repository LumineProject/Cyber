using Cyber.Compiler.Backends.Llvm;
using Cyber.Compiler.Project;
using Cyber.Compiler.Interop;
using Cyber.Compiler.Toolchain;
using Cyber.Compiler.Infrastructure;
using System.Text;

namespace Cyber.Compiler.Compilation;

public sealed record CyberNativeBuildResult(
	CyberProject Project,
	CyberSourceGraph SourceGraph,
	string? LlvmIrPath,
	IReadOnlyList<CyberCompilationDiagnostic> Diagnostics,
	LlvmToolchainResult? Toolchain) {
	public bool Success => LlvmIrPath is not null
		&& Diagnostics.All(d => d.Severity != CyberDiagnosticSeverity.Error)
		&& Toolchain is { Success: true };
}

/// <summary>
/// Native build pipeline: Cyber source -> Cyber Low IR -> LLVM IR -> clang/LLVM.
/// The LLVM backend never receives Cyber AST or high-level language semantics.
/// </summary>
public static class CyberNativeCompilation {
	public static CyberNativeBuildResult Build(CyberProject project) {
		if (!project.Target.IsNativeLlvm)
			throw new ArgumentException("Native compilation requires target runtime=native, backend=llvm.",
				nameof(project));

		var low = CyberLowCompilation.Build(project);
		var diagnostics = low.Diagnostics.ToList();
		if (!low.Success || low.Module is null)
			return new CyberNativeBuildResult(project, low.SourceGraph, null, diagnostics, null);

		IReadOnlyList<CyberLlvmCompilationUnit> units;
		try {
			units = LlvmBackend.EmitUnits(project, low.Module);
		} catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {
			diagnostics.Add(new CyberCompilationDiagnostic(
				project.RootSource,
				default,
				$"Internal LLVM backend error: {ex.Message}",
				CyberDiagnosticSeverity.Error));
			return new CyberNativeBuildResult(project, low.SourceGraph, null, diagnostics, null);
		}

		Directory.CreateDirectory(project.IntermediateDirectory);
		var unitIrPaths = new List<string>();
		string llvmIrPath;
		if (units.Count <= 1) {
			// A single unit is already the complete program; keep the traditional project .ll
			// path without performing a second backend traversal.
			llvmIrPath = Path.Combine(project.IntermediateDirectory, project.Name + ".ll");
			var singleIr = units.Count == 0 ? LlvmBackend.Emit(project, low.Module) : units[0].LlvmIr;
			WriteTextIfChanged(llvmIrPath, singleIr);
			unitIrPaths.Add(llvmIrPath);
		} else {
			var unitDirectory = Path.Combine(project.IntermediateDirectory, "cyber-units");
			Directory.CreateDirectory(unitDirectory);
			var active = new HashSet<string>(CyberPath.Comparer);
			for (var i = 0; i < units.Count; i++) {
				var unit = units[i];
				var sourceStem = SanitizePathPart(Path.GetFileNameWithoutExtension(unit.SourcePath));
				if (string.IsNullOrWhiteSpace(sourceStem)) sourceStem = "unit";
				var unitPath = Path.Combine(unitDirectory, $"{sourceStem}-{unit.Key}.ll");
				WriteTextIfChanged(unitPath, unit.LlvmIr);
				active.Add(Path.GetFullPath(unitPath));
				unitIrPaths.Add(unitPath);
			}
			RemoveStaleUnitFiles(unitDirectory, active);
			llvmIrPath = unitIrPaths[0];

			// A monolithic dump is useful for diagnostics, but is deliberately opt-in so
			// ordinary builds never traverse/materialize the LLVM backend twice.
			if (string.Equals(Environment.GetEnvironmentVariable("CYBER_EMIT_MONOLITHIC_LLVM"), "1",
				StringComparison.Ordinal)) {
				var monolithicPath = Path.Combine(project.IntermediateDirectory, project.Name + ".ll");
				WriteTextIfChanged(monolithicPath, LlvmBackend.Emit(project, low.Module));
				llvmIrPath = monolithicPath;
			}
		}

		// Emit both a raw C bridge header and a C++ source-level facade. The C++ header
		// exposes the original Cyber names (including overload sets), while the physical
		// linker symbols stay unique and portable across ELF/Mach-O/PE toolchains.
		CyberNativeExportHeaderGenerator.Emit(project, low.Module);

		var packageLinkInputs = MaterializeNativePackageInputs(project, low.SourceGraph, diagnostics);
		if (diagnostics.Any(d => d.Severity == CyberDiagnosticSeverity.Error))
			return new CyberNativeBuildResult(project, low.SourceGraph, llvmIrPath, diagnostics, null);

		var toolchain = LlvmToolchain.Compile(project, unitIrPaths, packageLinkInputs);
		if (!toolchain.Success) {
			var detail = string.IsNullOrWhiteSpace(toolchain.StandardError)
				? $"LLVM driver '{toolchain.Tool}' failed with exit code {toolchain.ExitCode}."
				: toolchain.StandardError.Trim();
			diagnostics.Add(new CyberCompilationDiagnostic(
				project.RootSource,
				default,
				$"LLVM toolchain failed: {detail}",
				CyberDiagnosticSeverity.Error));
		}

		return new CyberNativeBuildResult(project, low.SourceGraph, llvmIrPath, diagnostics, toolchain);
	}


	private static void WriteTextIfChanged(string path, string text) {
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		if (File.Exists(path)) {
			try {
				var expectedBytes = Encoding.UTF8.GetByteCount(text);
				if (new FileInfo(path).Length == expectedBytes && string.Equals(File.ReadAllText(path), text,
					StringComparison.Ordinal)) return;
			} catch (IOException) { }
		}
		var temporary = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
		File.WriteAllText(temporary, text, new UTF8Encoding(false));
		File.Move(temporary, path, overwrite: true);
	}

	private static void RemoveStaleUnitFiles(string directory, HashSet<string> active) {
		try {
			foreach (var file in Directory.EnumerateFiles(directory, "*.ll", SearchOption.TopDirectoryOnly))
				if (!active.Contains(Path.GetFullPath(file))) File.Delete(file);
		} catch (IOException) {
			// Unit cleanup is best-effort; stale IR is never included in the link list.
		} catch (UnauthorizedAccessException) {
		}
	}


	internal static List<string> MaterializeNativePackageInputs(
		CyberProject project,
		CyberSourceGraph graph,
		List<CyberCompilationDiagnostic> diagnostics) {
		var result = new List<string>();
		var target = project.Target.NativePackageTargetKey;
		foreach (var library in graph.Libraries.Where(library => library.HasNativePayloads)) {
			var payloads = library.LoadNativePayloads()
				.Where(payload => string.Equals(payload.TargetTriple, target, StringComparison.OrdinalIgnoreCase))
				.OrderBy(payload => PayloadPreference(payload.Format))
				.ToArray();
			if (payloads.Length == 0) {
				diagnostics.Add(new CyberCompilationDiagnostic(
					project.RootSource,
					default,
					$"Native CYLIB '{library.Manifest.Module}' {library.Manifest.Version} has no payload for target '{target}'.",
					CyberDiagnosticSeverity.Error));
				continue;
			}

			var payload = payloads[0];
			if (PayloadPreference(payload.Format) >= 2) {
				diagnostics.Add(new CyberCompilationDiagnostic(
					project.RootSource,
					default,
					$"Native CYLIB '{library.Manifest.Module}' selected shared payload '{payload.Format}'. Automatic dependency linking currently requires an object/static payload; shared-library deployment/import-library handling must be explicit.",
					CyberDiagnosticSeverity.Error));
				continue;
			}

			var moduleDirectory = Path.Combine(
				project.IntermediateDirectory,
				"packages",
				SanitizePathPart(library.Manifest.Module),
				SanitizePathPart(library.Manifest.Version));
			Directory.CreateDirectory(moduleDirectory);
			var extension = PayloadExtension(payload.Format, project.Target);
			var fileName = SanitizePathPart(library.Manifest.Module.Split('/')[^1]) + extension;
			var path = Path.Combine(moduleDirectory, fileName);
			if (!FileEquals(path, payload.Data)) {
				var temporary = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
				File.WriteAllBytes(temporary, payload.Data);
				File.Move(temporary, path, overwrite: true);
			}
			result.Add(path);
		}
		return result;
	}

	private static bool FileEquals(string path, ReadOnlySpan<byte> data) {
		if (!File.Exists(path)) return false;
		var info = new FileInfo(path);
		if (info.Length != data.Length) return false;
		using var stream = File.OpenRead(path);
		var buffer = new byte[64 * 1024];
		var offset = 0;
		while (offset < data.Length) {
			var read = stream.Read(buffer, 0, Math.Min(buffer.Length, data.Length - offset));
			if (read == 0) return false;
			if (!buffer.AsSpan(0, read).SequenceEqual(data.Slice(offset, read))) return false;
			offset += read;
		}
		return stream.ReadByte() == -1;
	}

	private static int PayloadPreference(string format) => format.Trim().ToLowerInvariant() switch {
		"static" or "archive" or "lib" or "a" => 0,
		"object" or "obj" or "o" => 1,
		"shared" or "dynamic" or "dll" or "so" or "dylib" => 2,
		_ => 3
	};

	private static string PayloadExtension(string format, CyberTargetOptions target) {
		var normalized = format.Trim().ToLowerInvariant();
		var windows = target.Triple?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
			|| (target.Triple is null && OperatingSystem.IsWindows());
		var mac = target.Triple?.Contains("darwin", StringComparison.OrdinalIgnoreCase) == true
			|| target.Triple?.Contains("apple", StringComparison.OrdinalIgnoreCase) == true
			|| (target.Triple is null && OperatingSystem.IsMacOS());
		return normalized switch {
			"object" or "obj" or "o" => windows ? ".obj" : ".o",
			"static" or "archive" or "lib" or "a" => windows ? ".lib" : ".a",
			"shared" or "dynamic" or "dll" or "so" or "dylib" => windows ? ".dll" : mac ? ".dylib" : ".so",
			_ => ".bin"
		};
	}

	private static string SanitizePathPart(string value) {
		var invalid = Path.GetInvalidFileNameChars().ToHashSet();
		return string.Concat(value.Select(ch => ch is '/' or '\\' || invalid.Contains(ch) ? '_' : ch));
	}

	public static (CyberLowBuildResult Low, string? LlvmIr) EmitLlvm(CyberProject project) {
		if (!project.Target.IsNativeLlvm)
			throw new ArgumentException("emit-llvm requires target runtime=native, backend=llvm.", nameof(project));

		var low = CyberLowCompilation.Build(project);
		if (!low.Success || low.Module is null)
			return (low, null);
		return (low, LlvmBackend.Emit(project, low.Module));
	}
}
