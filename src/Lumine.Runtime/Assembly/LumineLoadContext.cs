namespace Lumine;

public readonly record struct ResolvedLumineFunction(LumineAssembly Assembly, int FunctionIndex) {
	public LFunction Function => Assembly.Functions[FunctionIndex];
}

/// <summary>
/// Resolves and caches Lumine assemblies. Similar in role to .NET AssemblyLoadContext,
/// but intentionally deterministic: one assembly name maps to one exact version per context.
/// </summary>
public sealed class LumineLoadContext {
	private readonly Dictionary<string, LumineAssembly> _assemblies = new(StringComparer.Ordinal);
	private readonly List<string> _probingPaths = [];

	public LumineLoadContext(string? baseDirectory = null, LumineSecurityPolicy? securityPolicy = null) {
		SecurityPolicy = securityPolicy ?? LumineSecurityPolicy.Trusted();
		if (!string.IsNullOrWhiteSpace(baseDirectory)) AddProbingPath(baseDirectory);
	}

	public LumineSecurityPolicy SecurityPolicy { get; }
	public IReadOnlyCollection<LumineAssembly> Assemblies => _assemblies.Values;
	public IReadOnlyList<string> ProbingPaths => _probingPaths;

	/// <summary>Optional custom resolver used after normal probing fails.</summary>
	public Func<string, LVersion?, LumineAssembly?>? Resolving { get; set; }

	public void AddProbingPath(string path) {
		var full = Path.GetFullPath(path);
		if (!_probingPaths.Contains(full, StringComparer.OrdinalIgnoreCase))
			_probingPaths.Add(full);
	}

	public LumineAssembly LoadFromAssemblyPath(string path) {
		var fullPath = Path.GetFullPath(path);
		AddProbingPath(Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory());

		var assembly = LumineAssemblyFormat.Read(fullPath);
		assembly = Register(assembly);
		LoadReferences(assembly);
		return assembly;
	}

	public LumineAssembly Load(LumineAssembly assembly) {
		assembly = Register(assembly);
		LoadReferences(assembly);
		return assembly;
	}

	public LumineAssembly LoadFromStream(Stream stream) {
		var assembly = Register(LumineAssemblyFormat.Read(stream));
		LoadReferences(assembly);
		return assembly;
	}

	public LumineAssembly LoadFromBytes(byte[] image) {
		using var stream = new MemoryStream(image, writable: false);
		return LoadFromStream(stream);
	}

	/// <summary>Releases this context's assembly cache. Existing assembly objects remain ordinary managed objects.</summary>
	public void Unload() => _assemblies.Clear();

	public bool TryGetAssembly(string name, out LumineAssembly assembly) =>
		_assemblies.TryGetValue(name, out assembly!);

	public LumineAssembly ResolveAssembly(string name, LVersion? version = null) {
		SecurityPolicy.DemandAssemblyReference(name);
		if (_assemblies.TryGetValue(name, out var loaded)) {
			if (version is { } requested && loaded.Version != requested)
				throw new LumineLoadException($"Assembly '{name}' version mismatch: requested {requested}, loaded {loaded.Version}.");
			return loaded;
		}

		var path = SecurityPolicy.Has(LumineCapability.AssemblyFileLoading) ? Probe(name) : null;
		LumineAssembly? assembly = null;
		if (path is not null)
			assembly = LoadFromAssemblyPath(path);
		else if (Resolving is not null)
			assembly = Resolving(name, version);

		if (assembly is null) {
			var probing = SecurityPolicy.Has(LumineCapability.AssemblyFileLoading)
				? $"Probing paths: {string.Join(", ", _probingPaths)}"
				: "file-system assembly probing is disabled by the sandbox";
			throw new LumineLoadException($"Could not resolve Lumine assembly '{name}': {probing}.");
		}

		if (assembly.Name != name)
			throw new LumineLoadException($"Resolved image for '{name}' declares assembly name '{assembly.Name}'.");
		if (version is { } required && assembly.Version != required)
			throw new LumineLoadException($"Assembly '{name}' version mismatch: requested {required}, found {assembly.Version}{(path is null ? string.Empty : $" at '{path}'")}.");

		assembly = Register(assembly);
		LoadReferences(assembly);
		return assembly;
	}

	public ResolvedLumineFunction ResolveFunction(LumineAssembly caller, LFunctionImport import) {
		var reference = caller.References.FirstOrDefault(r => r.Name == import.AssemblyName);
		if (reference is null)
			throw new LumineLoadException($"Assembly '{caller.Name}' imports '{import.AssemblyName}::{import.FunctionName}' but does not reference assembly '{import.AssemblyName}'.");

		var target = ResolveAssembly(reference.Name, reference.Version);
		EnsureAbiCompatible(caller, target);
		var matches = target.Functions
			.Select((function, index) => (function, index))
			.Where(x => x.function.IsExported &&
						x.function.Name == import.FunctionName &&
						x.function.SignatureEquals(import.ReturnType, import.ParameterTypes))
			.ToArray();

		return matches.Length switch {
			1 => new ResolvedLumineFunction(target, matches[0].index),
			0 => throw new LumineLoadException(
				$"Could not resolve imported function '{import.AssemblyName}::{import.FunctionName}' with signature {FormatSignature(import.ReturnType, import.ParameterTypes)}."),
			_ => throw new LumineLoadException($"Ambiguous imported function '{import.AssemblyName}::{import.FunctionName}'.")
		};
	}

	private LumineAssembly Register(LumineAssembly assembly) {
		if (_assemblies.TryGetValue(assembly.Name, out var existing)) {
			if (ReferenceEquals(existing, assembly)) return existing;
			if (existing.Version != assembly.Version)
				throw new LumineLoadException($"Assembly '{assembly.Name}' {existing.Version} is already loaded; cannot load {assembly.Version} into the same context.");
			return existing;
		}

		_assemblies.Add(assembly.Name, assembly);
		return assembly;
	}

	private void LoadReferences(LumineAssembly assembly) {
		foreach (var reference in assembly.References) {
			if (_assemblies.TryGetValue(reference.Name, out var existing)) {
				if (existing.Version != reference.Version)
					throw new LumineLoadException($"Reference '{assembly.Name}' -> '{reference.Name}' requires {reference.Version}, loaded {existing.Version}.");
				EnsureAbiCompatible(assembly, existing);
				continue;
			}

			var dependency = ResolveAssembly(reference.Name, reference.Version);
			EnsureAbiCompatible(assembly, dependency);
		}
	}

	private static void EnsureAbiCompatible(LumineAssembly caller, LumineAssembly dependency) {
		if (!caller.Abi.IsCompatibleWith(dependency.Abi, out var reason))
			throw new LumineLoadException($"ABI mismatch '{caller.Name}' -> '{dependency.Name}': {reason}.");
	}

	private string? Probe(string assemblyName) {
		foreach (var directory in _probingPaths) {
			// C#/.NET-like portable naming is now the primary deployment shape.
			// The LUMN header, not the extension, determines executable vs library kind.
			var portable = Path.Combine(directory, assemblyName + ".dll");
			if (File.Exists(portable)) return portable;

			// Legacy v0.1 names remain loadable for compatibility.
			var library = Path.Combine(directory, assemblyName + ".lumlib");
			if (File.Exists(library)) return library;

			var executable = Path.Combine(directory, assemblyName + ".lumexe");
			if (File.Exists(executable)) return executable;
		}
		return null;
	}

	private static string FormatSignature(LType returnType, IReadOnlyList<LType> parameters) =>
		$"({string.Join(", ", parameters)}) -> {returnType}";
}
