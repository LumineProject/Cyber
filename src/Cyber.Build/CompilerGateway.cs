using System.Diagnostics;

namespace Cyber.Build;

/// <summary>
/// Stable CLI entry point used by editors and project tooling. It forwards the
/// compiler's stdout and stderr unchanged (especially IDE JSON and diagnostics),
/// preserving exit codes and without buffering the entire output in memory.
/// </summary>
internal static class CompilerGateway {
	private static readonly HashSet<string> IdeCommands = new(StringComparer.Ordinal) {
		"ide-analyze", "ide-symbols", "ide-syntax", "ide-builtins", "ide-layout", "ide-project", "ide-capabilities",
		"layout", "cinterop-view", "library-view", "workspace-list"
	};

	public static bool IsIdeCommand(string command) => IdeCommands.Contains(command);

	public static int Forward(string command, string[] args, bool projectOptional = false) {
		var forwarded = new List<string>();
		string? compilerOverride = null;
		for (var index = 0; index < args.Length; index++) {
			if (args[index] != "--compiler") {
				forwarded.Add(args[index]);
				continue;
			}
			if (compilerOverride is not null || index + 1 >= args.Length || args[index + 1].StartsWith("--",
				StringComparison.Ordinal))
				throw new BuildError("--compiler requires exactly one file path.");
			compilerOverride = args[++index];
		}

		if (!projectOptional && (forwarded.Count == 0 || forwarded[0].StartsWith("--", StringComparison.Ordinal)))
			forwarded.Insert(0, LocateProject(Environment.CurrentDirectory));

		// Only resolve a project for project-backed operations. Metadata commands
		// such as 'ide-builtins' may be invoked without a project.
		if (!projectOptional && forwarded.Count > 0 &&
			(forwarded[0].EndsWith(".cyberproj", StringComparison.OrdinalIgnoreCase) ||
			 !forwarded[0].StartsWith("--", StringComparison.Ordinal))) {
			var project = Path.GetFullPath(forwarded[0]);
			if (File.Exists(project)) forwarded[0] = project;
			else if (forwarded[0].EndsWith(".cyberproj", StringComparison.OrdinalIgnoreCase))
				throw new BuildError("Project not found: " + project);
			// An unqualified logical project name is resolved by cyberc's
			// workspace resolver; it is not necessarily a filesystem path.
		}

		var compiler = Exec.Compiler(compilerOverride);
		var isDll = compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
		var start = new ProcessStartInfo(isDll ? "dotnet" : compiler) {
			WorkingDirectory = forwarded.Count > 0 && Path.IsPathFullyQualified(forwarded[0]) &&
				File.Exists(forwarded[0])
				? Path.GetDirectoryName(forwarded[0])!
				: Environment.CurrentDirectory,
			UseShellExecute = false,
			// Leave streams inherited: text diagnostics remain visible to VS Code
			// tasks, while ide-* outputs remain valid JSON without CLI banners.
			RedirectStandardOutput = false,
			RedirectStandardError = false
		};
		if (isDll) start.ArgumentList.Add(compiler);
		start.ArgumentList.Add(command);
		foreach (var argument in forwarded) start.ArgumentList.Add(argument);
		using var process = Process.Start(start) ?? throw new BuildError("Unable to start compiler: " + compiler);
		process.WaitForExit();
		return process.ExitCode;
	}

	internal static string LocateProject(string directory) {
		for (var cursor = new DirectoryInfo(Path.GetFullPath(directory)); cursor is not null; cursor = cursor.Parent) {
			var projects = Directory.GetFiles(cursor.FullName, "*.cyberproj", SearchOption.TopDirectoryOnly);
			if (projects.Length == 1) return projects[0];
			if (projects.Length > 1)
				throw new BuildError("More than one .cyberproj in " + cursor.FullName + "; specify a project path.");
		}
		throw new BuildError("No .cyberproj found in the current directory or its parents.");
	}
}
