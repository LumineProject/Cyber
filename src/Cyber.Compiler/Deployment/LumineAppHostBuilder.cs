using System.Diagnostics;
using System.Text.Json;
using Cyber.Compiler.Project;
using Lumine;

namespace Cyber.Compiler.Deployment;

public sealed record LumineAppHostBuildResult(
	bool Success,
	string PayloadPath,
	string? AppHostPath,
	string? RuntimeConfigPath,
	string? GeneratedSourcePath,
	string? Tool,
	int ExitCode,
	string StandardOutput,
	string StandardError);

public static class LumineAppHostBuilder {
	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

	public static LumineAppHostBuildResult Build(CyberProject project, LumineAssembly assembly) {
		if (project.Target.Runtime != CyberRuntimeTarget.Lumine)
			throw new ArgumentException("Lumine deployment requires target.runtime='lumine'.", nameof(project));

		var payload = project.LuminePayloadPath;
		Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
		assembly.Save(payload);

		string? runtimeConfig = null;
		if (project.OutputType == CyberOutputType.Executable) {
			runtimeConfig = project.LumineRuntimeConfigPath
				?? throw new InvalidOperationException("Executable Lumine project has no runtime config path.");
			WriteRuntimeConfig(project, runtimeConfig);
		}

		if (!project.UsesLumineAppHost) {
			return new LumineAppHostBuildResult(
				true, payload, null, runtimeConfig, null, null, 0, string.Empty, string.Empty);
		}

		Directory.CreateDirectory(project.IntermediateDirectory);
		var source = Path.Combine(project.IntermediateDirectory, project.Name + ".apphost.c");
		File.WriteAllText(source, LumineAppHostSource.Render(project.Target.LumineRuntimeVersion));

		var tool = project.Target.AppHostTool
			?? project.Target.LlvmTool
			?? Environment.GetEnvironmentVariable("CYBER_APPHOST_TOOL")
			?? Environment.GetEnvironmentVariable("CYBER_LLVM_TOOL")
			?? "clang";

		var arguments = new List<string>();
		if (!string.IsNullOrWhiteSpace(project.Target.Triple))
			arguments.Add($"--target={project.Target.Triple}");
		arguments.Add(project.Optimization == CyberOptimizationLevel.Release ? "-O2" : "-O0");
		arguments.Add("-std=c11");
		arguments.Add(source);
		arguments.Add("-o");
		arguments.Add(project.OutputPath);

		Directory.CreateDirectory(Path.GetDirectoryName(project.OutputPath)!);
		var start = new ProcessStartInfo {
			FileName = tool,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);

		try {
			using var process = Process.Start(start)
				?? throw new InvalidOperationException($"Failed to start apphost compiler '{tool}'.");
			var stdoutTask = process.StandardOutput.ReadToEndAsync();
			var stderrTask = process.StandardError.ReadToEndAsync();
			process.WaitForExit();
			Task.WaitAll(stdoutTask, stderrTask);

			return new LumineAppHostBuildResult(
				process.ExitCode == 0,
				payload,
				project.OutputPath,
				runtimeConfig,
				source,
				tool,
				process.ExitCode,
				stdoutTask.Result,
				stderrTask.Result);
		} catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) {
			return new LumineAppHostBuildResult(
				false,
				payload,
				project.OutputPath,
				runtimeConfig,
				source,
				tool,
				-1,
				string.Empty,
				$"Apphost compiler '{tool}' was not found or could not be started: {ex.Message}. " +
				"Install clang/LLVM, set target.appHost=false, or set target.appHostTool / CYBER_APPHOST_TOOL.");
		}
	}

	private static void WriteRuntimeConfig(CyberProject project, string path) {
		var config = new {
			runtimeOptions = new {
				framework = new {
					name = LumineRuntimeInfo.FrameworkName,
					version = project.Target.LumineRuntimeVersion
				},
				rollForward = project.Target.LumineRollForward
			}
		};

		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, JsonSerializer.Serialize(config, JsonOptions) + Environment.NewLine);
	}
}
