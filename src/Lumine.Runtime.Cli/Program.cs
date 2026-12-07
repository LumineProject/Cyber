using Lumine;

if (args.Length == 0) {
	PrintHelp();
	return;
}

try {
	// Framework-dependent applications may invoke: lumine MyApplication.dll
	if (LooksLikeAssemblyPath(args[0])) {
		RunAssembly(args[0]);
		return;
	}

	switch (args[0]) {
		case "exec":
		case "run":
			if (args.Length < 2) throw new ArgumentException($"{args[0]} requires a Lumine assembly path.");
			RunAssembly(args[1]);
			break;

		case "inspect":
			if (args.Length < 2) throw new ArgumentException("inspect requires a Lumine assembly path.");
			var inspectPath = Path.GetFullPath(args[1]);
			var inspectContext = new LumineLoadContext(Path.GetDirectoryName(inspectPath));
			var assembly = inspectContext.LoadFromAssemblyPath(inspectPath);
			Console.WriteLine(LumineAssemblyInspector.Inspect(assembly));
			break;

		case "version":
		case "--version":
		case "-v":
			Console.WriteLine($"Lumine Runtime {LumineRuntimeInfo.InformationalVersion}");
			break;

		case "info":
		case "--info":
			Console.WriteLine($"Lumine Runtime {LumineRuntimeInfo.InformationalVersion}");
			Console.WriteLine($"Framework: {LumineRuntimeInfo.FrameworkName}");
			Console.WriteLine($"Assembly format: {LumineRuntimeInfo.AssemblyFormatVersion}");
			Console.WriteLine($"Process architecture: {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
			Console.WriteLine($"OS: {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
			break;


		default:
			Console.Error.WriteLine($"Unknown command '{args[0]}'.");
			PrintHelp();
			Environment.ExitCode = 2;
			break;
	}
} catch (Exception ex) when (ex is LumineTrap or LumineLoadException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) {
	Console.Error.WriteLine($"Lumine runtime error: {ex.Message}");
	Environment.ExitCode = 1;
}

static bool LooksLikeAssemblyPath(string value) {
	var extension = Path.GetExtension(value);
	return extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
		|| extension.Equals(".lumexe", StringComparison.OrdinalIgnoreCase)
		|| extension.Equals(".lumlib", StringComparison.OrdinalIgnoreCase);
}

static void RunAssembly(string path) {
	var result = LumineRuntime.Execute(path);
	if (result.Type == LType.I32)
		Environment.ExitCode = checked((int)result.AsI64());
	else if (result.Type != LType.Void)
		Console.WriteLine($"[Lumine returned {result}]");
}

static void PrintHelp() {
	Console.WriteLine($"Lumine Runtime {LumineRuntimeInfo.InformationalVersion}");
	Console.WriteLine("Usage:");
	Console.WriteLine("  lumine <app.dll>            Execute a framework-dependent Lumine application");
	Console.WriteLine("  lumine exec <app.dll>       Execute a Lumine application");
	Console.WriteLine("  lumine inspect <file>       Inspect a Lumine assembly");
	Console.WriteLine("  lumine version              Print installed runtime version");
	Console.WriteLine("  lumine --info               Print runtime, assembly-format and platform information");
}
