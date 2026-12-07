namespace Lumine;

/// <summary>Convenience facade for loading and executing Lumine executable assemblies (.dll; legacy .lumexe is also supported).</summary>
public static class LumineRuntime {
	/// <summary>Creates a persistent VM suitable for embedding/script execution inside a host application.</summary>
	public static LumineScriptEngine CreateScriptEngine(string assemblyPath, LumineEmbeddingOptions? options = null) =>
		LumineScriptEngine.Load(assemblyPath, options);

	public static LValue Execute(string executablePath, LumineHost? host = null, params LValue[] args) {
		var fullPath = Path.GetFullPath(executablePath);
		var runtimeConfiguration = LumineRuntimeConfiguration.LoadForAssembly(fullPath);
		var loadContext = new LumineLoadContext(Path.GetDirectoryName(fullPath));
		var assembly = loadContext.LoadFromAssemblyPath(fullPath);
		if (assembly.Kind != LumineAssemblyKind.Executable)
			throw new LumineLoadException($"'{fullPath}' is a Lumine library, not an executable.");

		if (string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase) &&
			runtimeConfiguration is null) {
			throw new LumineLoadException(
				$"Framework-dependent Lumine application '{fullPath}' is missing " +
				$"'{Path.GetFileNameWithoutExtension(fullPath)}.runtimeconfig.json'.");
		}
		runtimeConfiguration?.ValidateInstalledRuntime();

		using var vm = new LumineVm(assembly, host, loadContext: loadContext);
		return vm.Run(args);
	}

	public static LumineAssembly LoadLibrary(string libraryPath, LumineLoadContext? context = null) {
		var fullPath = Path.GetFullPath(libraryPath);
		context ??= new LumineLoadContext(Path.GetDirectoryName(fullPath));
		var assembly = context.LoadFromAssemblyPath(fullPath);
		if (assembly.Kind != LumineAssemblyKind.Library)
			throw new LumineLoadException($"'{fullPath}' is not a Lumine library.");
		return assembly;
	}
}
