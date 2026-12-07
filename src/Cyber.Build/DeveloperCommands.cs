using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cyber.Build;

/// <summary>Scaffolding and developer commands. Platform SDKs are only required by package/build.</summary>
internal static class DeveloperCommands {
	public static int New(string[] args) {
		if (args.Length < 1) throw new BuildError("Usage: cyber new <ProjectName> [--runtime lumine|native] [--profile standard|script|freestanding] [--kind executable|library] [--dir <directory>]");
		var name = args[0];
		if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant))
			throw new BuildError("Project name must be a valid Cyber/C identifier.");
		var values = ParsePairs(args.Skip(1).ToArray(), "--runtime", "--profile", "--kind", "--dir");
		var runtime = values.GetValueOrDefault("--runtime") ?? "lumine";
		var kind = values.GetValueOrDefault("--kind") ?? "executable";
		var profile = values.GetValueOrDefault("--profile") ?? (runtime == "lumine" ? "script" : "standard");
		if (runtime is not ("lumine" or "native")) throw new BuildError("--runtime must be lumine or native.");
		if (kind is not ("executable" or "library")) throw new BuildError("--kind must be executable or library.");
		if (profile is not ("standard" or "script" or "freestanding"))
			throw new BuildError("--profile must be standard, script or freestanding.");
		if ((profile == "script") != (runtime == "lumine") || (profile == "freestanding" && runtime != "native"))
			throw new BuildError("--profile script requires --runtime lumine; standard/freestanding require --runtime native.");
		var directory = Path.GetFullPath(values.GetValueOrDefault("--dir") ?? name);
		if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
			throw new BuildError("Project destination is not empty: " + directory);
		Directory.CreateDirectory(Path.Combine(directory, "src"));
		var code = kind == "library"
			? "pub fn Add(a: i32, b: i32) -> i32 { return a + b; }\n"
			: "fn main() -> i32 {\n    return 0i32;\n}\n";
		File.WriteAllText(Path.Combine(directory, "src", "main.cyber"), code, new UTF8Encoding(false));
		var project = new Dictionary<string, object> {
			["schemaVersion"] = 1,
			["packages"] = new Dictionary<string, object>(),
			["name"] = name,
			["root"] = "src/main.cyber",
			["outputType"] = kind == "library" ? "library" : "exe",
			["language"] = profile,
			["target"] = runtime == "native"
				? new Dictionary<string, object> { ["runtime"] = "native", ["backend"] = "llvm",
					["freestanding"] = profile == "freestanding" }
				: "lumine"
		};
		File.WriteAllText(Path.Combine(directory, name + ".cyberproj"),
			JsonSerializer.Serialize(project, new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
		Console.WriteLine("Created Cyber " + runtime + " " + kind + " project: " + directory);
		Console.WriteLine("Build: cyber build " + Path.Combine(directory, name + ".cyberproj"));
		return 0;
	}

	public static int Run(string[] args) => CompilerGateway.Forward("run", args);
	public static int Check(string[] args) => CompilerGateway.Forward("check", args);
	public static int Restore(string[] args) => CompilerGateway.Forward("restore", args);

	public static int Test(string[] args) {
		if (args.Any(arg => arg != "--verbose")) throw new BuildError("Usage: cyber test [--verbose]");
		Exec.Verbose = args.Contains("--verbose");
		var directory = FindRepositoryRoot();
		if (directory is null)
			throw new BuildError("cyber test requires the LumineRuntime source tree (tests/ and LumineRuntime.slnx).");
		foreach (var name in new[] { "Cyber.Compiler.Tests", "Cyber.Build.Tests" }) {
			var project = Path.Combine(directory, "tests", name, name + ".csproj");
			if (!File.Exists(project)) throw new BuildError("Missing regression project: " + project);
			Exec.Run("dotnet", ["run", "--project", project, "-c", "Release"], directory, stage: name);
		}
		Console.WriteLine("[Cyber] All regression suites completed.");
		return 0;
	}

	private static string? FindRepositoryRoot() {
		foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory }) {
			for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
				if (File.Exists(Path.Combine(dir.FullName, "LumineRuntime.slnx"))) return dir.FullName;
		}
		return null;
	}

	private static Dictionary<string, string> ParsePairs(string[] args, params string[] allowed) {
		var known = allowed.ToHashSet(StringComparer.Ordinal);
		var options = new Dictionary<string, string>(StringComparer.Ordinal);
		for (var i = 0; i < args.Length; i++) {
			if (!known.Contains(args[i])) throw new BuildError("Unknown option: " + args[i]);
			if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
				throw new BuildError("Missing value for " + args[i]);
			if (!options.TryAdd(args[i], args[++i])) throw new BuildError("Duplicate option: " + args[i - 1]);
		}
		return options;
	}
}
