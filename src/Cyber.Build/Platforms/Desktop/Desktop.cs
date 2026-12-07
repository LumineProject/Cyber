using System.Text.Json;

namespace Cyber.Build;

internal static class Desktop {
	public static void Build(string project, Options options) {
		var path = Path.GetFullPath(project);
		if (!File.Exists(path)) throw new BuildError("Project not found: " + path);
		using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
		{ AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
		var root = doc.RootElement;
		if (root.TryGetProperty("target", out var target)
			&& ((target.ValueKind == JsonValueKind.String && target.GetString() is not ("native" or "llvm"))
				|| (target.ValueKind == JsonValueKind.Object && target.TryGetProperty("runtime", out var rt) && rt.GetString() != "native")))
			throw new BuildError("Desktop target requires target.runtime=native and backend=llvm.");
		var isWindows = options.Target == "windows-x64";
		var triple = isWindows ? "x86_64-pc-windows-msvc" : "x86_64-unknown-linux-gnu";
		var name = root.TryGetProperty("name",
			out var nameValue) ? nameValue.GetString()! : Path.GetFileNameWithoutExtension(path);
		var outputType = root.TryGetProperty("outputType", out var outValue) &&
			outValue.GetString() is "lib" or "library";
		var extension = outputType ? isWindows ? ".lib" : ".a" : isWindows ? ".exe" : "";
		var output = Path.Combine(Path.GetDirectoryName(path)!, "bin", "native", options.Target,
			outputType ? isWindows ? name + extension : "lib" + name + extension : name + extension);
		if (options.Plan) {
			Console.WriteLine($"[plan] cyberc native build: {triple} -> {output}");
			return;
		}
		if (isWindows && !OperatingSystem.IsWindows() || !isWindows && !OperatingSystem.IsLinux())
			throw new BuildError($"{options.Target} currently requires a matching build host with a working native clang/linker toolchain.");
		Directory.CreateDirectory(Path.GetDirectoryName(output)!);
		var compiler = Exec.Compiler(options.Compiler);
		var arguments = new List<string> { compiler, "build", path, "--target-triple", triple,
			"--output", output, "--intermediate", Path.Combine(Path.GetDirectoryName(path)!, "obj", "cyber",
				options.Target) };
		if (outputType) arguments.AddRange(["--library-kind", "static"]);
		if (options.Configuration is not null) arguments.AddRange(["-c", options.Configuration]);
		else if (options.Release) arguments.Add("--release");
		if (options.Locked) arguments.Add("--locked");
		if (options.Offline) arguments.Add("--offline");
		Exec.Run("dotnet", arguments, Path.GetDirectoryName(path)!, stage: "Compiling native " + options.Target);
		Console.WriteLine("Native output: " + output);
	}
}
