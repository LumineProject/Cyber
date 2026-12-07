using System.Text.Json;
using Cyber.Compiler.Compilation;
using Cyber.Compiler.Project;

namespace Cyber.Compiler.Packages;

internal sealed record CpmLockedNode(string Id, string Version, string Source, string Origin, string Sha256,
	string Download, string[] Dependencies, Dictionary<string, string> Modules, string? GitCommit = null);
internal sealed record CpmLock(int FormatVersion, string Target, string Runtime, string[] Features, string InputSha256,
	CpmLockedNode[] Packages) {
	[System.Text.Json.Serialization.JsonRequired]
	public string Kind { get; init; } = "cpm-lock";
}
internal sealed record CpmSelection(CpmCandidate Candidate, CpmArchive Archive);
internal sealed record CpmResult(CpmLock Lock, Dictionary<string, string> Modules);
internal sealed record CpmConstraint(string Id, CpmRequirement Requirement, string Parent);

internal sealed class CpmResolver(CpmStore store, CyberProject project, bool offline, bool cacheOnly, bool update) {
	private readonly string _target = project.Target.NativePackageTargetKey;
	private readonly string _rid = Rid(project.Target.NativePackageTargetKey);
	private static string Rid(string triple) {
		var t = triple.ToLowerInvariant();
		var arch = t.Contains("x86_64") || t.Contains("amd64") || t.Contains("x64") ? "x64" : t.Contains("aarch64") ||
			t.Contains("arm64") ? "arm64" : t.Contains("wasm32") ? "wasm32" : t.Contains("i686") ||
			t.Contains("x86") ? "x86" : t.Contains("arm") ? "arm" : "";
		var os = t.Contains("android") ? "android" : t.Contains("windows") ||
			t.Contains("mingw") ? "windows" : t.Contains("ios") ? "ios" : t.Contains("darwin") ||
			t.Contains("apple") ||
			t.Contains("macos") ? "macos" : t.Contains("linux") ? "linux" : t.Contains("wasm32") &&
			(t.Contains("emscripten") || t.Contains("browser")) ? "browser" : "";
		return arch.Length == 0 || os.Length == 0 ? triple : os == "browser" ? arch + "-browser" : os + "-" + arch;
	}
	private readonly string _runtime = project.Target.Runtime == CyberRuntimeTarget.Native ? "native" : "lumine";
	private readonly string[] _features = project.Features.Where(p => p.Value).Select(p => p.Key).Order(StringComparer.Ordinal).ToArray();
	private readonly Dictionary<(string Id, string Source), IReadOnlyList<CpmCandidate>> _catalog = new();
	private readonly Dictionary<string, CpmArchive> _archives = new(StringComparer.Ordinal);
	private Dictionary<string, CpmLockedNode> _pinned = new(StringComparer.Ordinal);
	private Dictionary<string, CpmLockedNode> _previous = new(StringComparer.Ordinal);
	private int _steps;
	private string _failure = "No compatible package graph.";
	public static string LockPath(CyberProject project) => Path.Combine(project.ProjectDirectory, "cyber.lock");
	public static CpmLock? ReadLock(CyberProject p) {
		var path = LockPath(p);
		if (!File.Exists(path)) return null;
		var l = CpmFormat.Read<CpmLock>(path);
		if (l.FormatVersion != 1 || l.Kind != "cpm-lock" || l.Packages is null || l.Packages.Length > 256 ||
			l.Features is null ||
			!CpmFormat.IsHash(l.InputSha256)) throw new InvalidDataException("Expected CPM cyber.lock formatVersion 1; remove the obsolete lock and restore.");
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var n in l.Packages) {
			if (n.Id != CpmFormat.Id(n.Id) || !ids.Add(n.Id) || !CpmFormat.IsHash(n.Sha256) || n.Modules is null ||
				n.Dependencies is null ||
				n.Source != CpmFormat.Id(n.Source)) throw new InvalidDataException("Invalid or duplicate lock node.");
			_ = CpmVersion.Parse(n.Version);
			if (n.Id.StartsWith("cyber.", StringComparison.Ordinal) &&
				n.Source is not ("official" or "local")) throw new InvalidDataException("Reserved package ID in non-official lock source.");
			if (n.Source == "local") {
				if (n.Origin != "local" || n.Download != "" ||
					n.GitCommit is not null) throw new InvalidDataException("Invalid local lock source.");
			} else if (n.GitCommit is not null) {
				_ = CpmStore.Https(n.Origin);
				_ = CpmFormat.SafePath(n.Download);
				if (n.GitCommit.Length != 40 || !n.GitCommit.All(Uri.IsHexDigit) || !n.Download.EndsWith(".cypkg",
					StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid Git lock source.");
			} else {
				var origin = CpmStore.Https(n.Origin);
				var download = CpmStore.Https(n.Download);
				if (origin.Host != download.Host || origin.Port != download.Port || origin.Query.Length != 0 ||
					download.Query.Length != 0) throw new InvalidDataException("Invalid locked registry source.");
			}
		}
		return l;
	}
	private static List<CpmConstraint> Roots(CyberProject p, IReadOnlyDictionary<string, CpmRequirement>? replacement) {
		var result = new List<CpmConstraint>();
		foreach (var owner in new[] { p }.Concat(CyberProjectGraph.ReferenceClosure(p))) {
			if (owner.Dependencies.Count != 0) throw new InvalidDataException("CPM projects cannot mix legacy module dependencies with packages (including project references).");
			var map = owner == p && replacement is not null ? replacement : owner.Packages;
			if (map is null) continue;
			foreach (var (id, req) in map.OrderBy(x => x.Key,
				StringComparer.Ordinal)) { CpmFormat.ValidateRequirement(req); result.Add(new(CpmFormat.Id(id),
				req with { Source = CpmFormat.Id(req.Source) }, owner.Name)); }
		}
		return result;
	}
	public CpmResult Resolve(bool locked, IReadOnlyDictionary<string, CpmRequirement>? replacement = null,
		CpmLock? previous = null) {
		var roots = Roots(project, replacement);
		var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { roots, project.Target.BackendId, project.Target.Cpu, cpuFeatures = project.Target.Features, project.Target.Endian, project.Target.PointerBitsOverride, project.Target.Freestanding, profile = project.Language.Profile.ToString(), project.Target.LumineRuntimeVersion }, CpmFormat.Json)))).ToLowerInvariant();
		previous ??= ReadLock(project);
		if (!locked && !update && replacement is null && previous is not null && previous.Target == _target &&
			previous.Runtime == _runtime && previous.Features.SequenceEqual(_features) &&
			previous.InputSha256 == fingerprint) locked = true;
		if (locked && cacheOnly && previous is null && roots.Count == 0 &&
			project.DependencyLockMode != CyberDependencyLockMode.Frozen) return BuildResult(new(StringComparer.Ordinal), fingerprint);
		if (locked && (previous is null || previous.Target != _target || previous.Runtime != _runtime ||
			!previous.Features.SequenceEqual(_features) ||
			previous.InputSha256 != fingerprint)) throw new InvalidDataException("Missing/stale lock for this target, features or package requirements; run cpm restore.");
		if (previous is not null) _previous = previous.Packages.ToDictionary(n => n.Id, StringComparer.Ordinal);
		if (!update) _pinned = _previous;
		Dictionary<string, CpmSelection>? solved;
		if (locked) {
			solved = new(StringComparer.Ordinal);
			foreach (var n in previous!.Packages) {
				var c = FromLock(n);
				if (!cacheOnly && !File.Exists(store.ObjectPath(c.Sha256)) && c.Source == "local") {
					c = store.LocalCandidates().FirstOrDefault(x => x.Id == c.Id && x.Version == c.Version &&
						x.Sha256 == c.Sha256) ?? throw new InvalidDataException($"Locked local package not available: {n.Id}@{n.Version}");
				}
				if (!cacheOnly && !File.Exists(store.ObjectPath(c.Sha256)) && c.Source != "local" &&
					store.Origin(c.Source) != c.Origin) throw new InvalidDataException("Locked registry origin changed.");
				solved.Add(n.Id, new(c, Archive(c)));
			}
			var reachable = new HashSet<string>(StringComparer.Ordinal);
			void Visit(CpmConstraint r) {
				if (!solved.TryGetValue(r.Id, out var s) || !Matches(s.Candidate, r) ||
					!Compatible(s.Archive.Manifest)) throw new InvalidDataException($"Locked graph violates requirement {r.Parent} -> {r.Id} {r.Requirement.Version} from {r.Requirement.Source}.");
				if (reachable.Add(r.Id)) foreach (var d in Dependencies(s)) Visit(d);
			}
			foreach (var r in roots) Visit(r);
			if (reachable.Count != solved.Count) throw new InvalidDataException("Lock contains unreachable packages.");
		} else solved = Search(roots, new(StringComparer.Ordinal)) ?? throw new InvalidDataException(_failure);
		var result = BuildResult(solved, fingerprint);
		if (locked && JsonSerializer.Serialize(result.Lock, CpmFormat.Json) != JsonSerializer.Serialize(previous,
			CpmFormat.Json)) throw new InvalidDataException("Lock graph, exports or provenance differs from verified packages.");
		return result;
	}
	private static CpmCandidate FromLock(CpmLockedNode n) => new(n.Id, n.Version, n.Source, n.Origin, n.Sha256,
		n.Download, n.GitCommit);
	private CpmArchive Archive(CpmCandidate c) {
		if (!_archives.TryGetValue(c.Sha256, out var a)) _archives[c.Sha256] = a = store.Materialize(c, offline,
			cacheOnly);
		if (CpmFormat.Id(a.Manifest.Id) != c.Id ||
			a.Manifest.Version != c.Version) throw new InvalidDataException("Registry identity mismatch.");
		return a;
	}
	private bool Compatible(CpmManifest m) {
		var v = typeof(CyberProject).Assembly.GetName().Version!;
		if (m.Compatibility?.Cyber is { } range &&
			!new CpmRange(range).Matches(CpmVersion.Parse($"{v.Major}.{v.Minor}.{v.Build}"))) return false;
		return (m.Runtimes is null || m.Runtimes.Contains(_runtime, StringComparer.Ordinal)) &&
			(m.Compatibility?.Runtimes is null || m.Compatibility.Runtimes.Contains(_runtime,
			StringComparer.Ordinal)) && (m.Targets is null || m.Targets.Contains(_target, StringComparer.Ordinal) ||
			m.Targets.Contains(_rid, StringComparer.Ordinal));
	}
	private static bool Matches(CpmCandidate c, CpmConstraint r) => c.Source == CpmFormat.Id(r.Requirement.Source) &&
		new CpmRange(r.Requirement.Version).Matches(CpmVersion.Parse(c.Version));
	private IEnumerable<CpmConstraint> Dependencies(CpmSelection s) {
		var m = s.Archive.Manifest;
		var maps = new List<Dictionary<string, CpmRequirement>> { m.Dependencies };
		if (m.TargetDependencies?.TryGetValue(_target, out var t) == true) maps.Add(t);
		else if (_rid != _target && m.TargetDependencies?.TryGetValue(_rid, out var r) == true) maps.Add(r);
		foreach (var f in _features) if (m.FeatureDependencies?.TryGetValue(f, out var d) == true) maps.Add(d);
		foreach (var map in maps) foreach (var (id, req) in map.OrderBy(p => p.Key, StringComparer.Ordinal)) {
			var canonical = CpmFormat.Id(id);
			var source = CpmFormat.Id(req.Source);
			// A non-official package cannot request a local fork of a reserved namespace implicitly.
			if (canonical.StartsWith("cyber.", StringComparison.Ordinal) && source != "official") throw new InvalidDataException($"{s.Candidate.Id} cannot redirect reserved dependency {canonical} to {source}.");
            yield return new(canonical, req with { Source = source }, s.Candidate.Id + "@" + s.Candidate.Version);
        }
    }
    private Dictionary<string, CpmSelection>? Search(List<CpmConstraint> constraints, Dictionary<string, CpmSelection> chosen)
    {
        if (++_steps > 20000 || chosen.Count > 256) throw new InvalidDataException("Package resolution complexity limit exceeded.");
		foreach (var r in constraints) if (chosen.TryGetValue(r.Id, out var s) && !Matches(s.Candidate, r)) {
			_failure = $"Conflict: {r.Parent} requires {r.Id} {r.Requirement.Version} from {r.Requirement.Source}, selected {s.Candidate.Version} from {s.Candidate.Source}.";
			return null;
		}
		var next = constraints.Where(r => !chosen.ContainsKey(r.Id)).OrderBy(r => r.Id,
			StringComparer.Ordinal).FirstOrDefault();
		if (next is null) {
			try {
				ValidateCycles(chosen);
				_ = BuildResult(chosen, "");
				return chosen;
			} catch (InvalidDataException ex) {
				_failure = ex.Message;
				return null;
			}
		}
		var reqs = constraints.Where(r => r.Id == next.Id).ToArray();
		if (reqs.Select(r => r.Requirement.Source).Distinct(StringComparer.Ordinal).Count() != 1) { _failure = $"Conflicting sources for {next.Id}: " + string.Join(", ", reqs.Select(r => r.Parent + " -> " + r.Requirement.Source)); return null; }
		var source = CpmFormat.Id(next.Requirement.Source);
		var candidates = new List<CpmCandidate>();
		if (_pinned.TryGetValue(next.Id, out var pin) && pin.Source == source) {
			if (File.Exists(store.ObjectPath(pin.Sha256))) candidates.Add(FromLock(pin));
			// Prefer a valid pin without contacting the registry (even online).
			foreach (var c in candidates.Where(c => reqs.All(r => Matches(c, r))).ToArray()) {
				var result = Try(c);
				if (result is not null) return result;
			}
		}
		var key = (next.Id, source);
		if (!_catalog.TryGetValue(key, out var catalog)) _catalog[key] = catalog = store.Candidates(next.Id,
			source, offline);
		var eligible = catalog.Where(c => reqs.All(r => Matches(c,
			r))).OrderByDescending(c => CpmVersion.Parse(c.Version)).ThenBy(c => c.Version,
			StringComparer.Ordinal).ToArray();
		foreach (var c in eligible) {
			if (_previous.TryGetValue(c.Id, out var old) && old.Source == c.Source && (old.Origin != c.Origin ||
				(old.Version == c.Version &&
				old.Sha256 != c.Sha256))) throw new InvalidDataException($"Immutable package/source changed: {c.Id}@{c.Version}");
			if (candidates.Any(x => x.Sha256 == c.Sha256)) continue;
			var result = Try(c);
			if (result is not null) return result;
		}
		if (eligible.Length == 0) _failure = $"No version of {next.Id} satisfies " + string.Join("; ", reqs.Select(r => $"{r.Parent}: {r.Requirement.Version} ({r.Requirement.Source})"));
		return null;
		Dictionary<string, CpmSelection>? Try(CpmCandidate c) {
			var a = Archive(c);
			if (!Compatible(a.Manifest)) {
				_failure = $"{c.Id}@{c.Version} is incompatible with {_runtime}/{_target}.";
				return null;
			}
			var s = new CpmSelection(c, a);
			var copy = new Dictionary<string, CpmSelection>(chosen, StringComparer.Ordinal) { [c.Id] = s };
			return Search(constraints.Concat(Dependencies(s)).ToList(), copy);
		}
	}
	private void ValidateCycles(Dictionary<string, CpmSelection> selected) {
		var active = new HashSet<string>();
		var done = new HashSet<string>();
		void Visit(string id) {
			if (done.Contains(id)) return;
			if (!active.Add(id)) throw new InvalidDataException($"Package dependency cycle at {id}.");
			foreach (var dep in Dependencies(selected[id])) Visit(dep.Id);
			active.Remove(id);
			done.Add(id);
		}
		foreach (var id in selected.Keys) Visit(id);
	}
	private CpmResult BuildResult(Dictionary<string, CpmSelection> selected, string input) {
		ValidateCycles(selected);
		var modules = new Dictionary<string, string>(StringComparer.Ordinal);
		var libraries = new Dictionary<string, CyberCompiledLibrary>(StringComparer.Ordinal);
		var nodes = new List<CpmLockedNode>();
		foreach (var (id, s) in selected.OrderBy(p => p.Key, StringComparer.Ordinal)) {
			var exported = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var (module, export) in s.Archive.Manifest.Exports.OrderBy(p => p.Key, StringComparer.Ordinal)) {
				var relative = export.Targets?.GetValueOrDefault(_target) ?? export.Targets?.GetValueOrDefault(_rid) ?? export.Library ?? throw new InvalidDataException($"No {module} export for {_target}.");
				var path = store.Export(s.Archive, relative);
				var lib = CyberCompiledLibrary.Load(path);
				if (s.Archive.Manifest.Compatibility?.Cylib is { } versions &&
					!versions.Contains(lib.Manifest.FormatVersion)) throw new InvalidDataException("CYLIB format not allowed by package compatibility.");
				if (lib.Manifest.Module != module) throw new InvalidDataException($"{id} export {module} contains {lib.Manifest.Module}.");
				if (lib.HasPortableIr) _ = lib.LoadPortableIr();
				if (!modules.TryAdd(module, path)) throw new InvalidDataException($"Duplicate module export '{module}'.");
				if (lib.HasNativePayloads && !lib.HasEmbeddedSource && !lib.HasPortableIr && (_runtime != "native" || !lib.LoadNativePayloads().Any(p => p.TargetTriple == _target))) throw new InvalidDataException($"Native CYLIB {module} has no compatible {_runtime}/{_target} payload.");
				libraries.Add(module, lib);
				exported.Add(module, relative);
			}
			var c = s.Candidate;
			nodes.Add(new(id, c.Version, c.Source, c.Origin, c.Sha256, c.Source == "local" ? "" : c.Location,
				Dependencies(s).Select(d => d.Id).Distinct().Order(StringComparer.Ordinal).ToArray(), exported,
				c.GitCommit));
		}
		foreach (var lib in libraries.Values)
			foreach (var d in lib.Dependencies.Where(d => !d.Module.StartsWith("std/", StringComparison.Ordinal))) {
				if (libraries.TryGetValue(d.Module, out var dep)) CyberStandardLibrary.ValidateDependency(dep, d);
				else if (!d.Optional) throw new InvalidDataException($"CYLIB '{lib.Manifest.Module}' requires missing module '{d.Module}'; declare its package dependency.");
			}
		return new(new(1, _target, _runtime, _features, input, nodes.ToArray()), modules);
	}
}
