using System.Text.Json;
using System.Text.Json.Nodes;
using Cyber.Compiler.Project;

namespace Cyber.Compiler.Packages;

internal static class CpmCommands {
	public static void Restore(CyberProject project, bool locked, bool offline, bool update) {
		using var guard = Guard(project.ProjectDirectory);
		project = CyberProjectLoader.Load(project.ProjectFile);
		if (project.Packages is null) throw new InvalidDataException("CPM restore requires a packages object.");
		var result = new CpmResolver(new(), project, offline, false, update).Resolve(locked);
		if (!locked) CpmFormat.AtomicJson(CpmResolver.LockPath(project), result.Lock);
		Console.WriteLine($"Resolved {result.Lock.Packages.Length} package(s) for {result.Lock.Target}.");
	}
	private static FileStream Guard(string directory) {
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, ".cpm-write.lock");
		try {
			return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
		} catch (IOException ex) {
			throw new IOException("Another CPM operation is writing this project/store (or its lock is unavailable).", ex);
		}
	}
	public static void Run(string[] args) {
		var store = new CpmStore();
		if (args.Length == 0 || args[0] is "help" or "--help") {
			Help();
			return;
		}
		switch (args[0]) {
			case "home":
				Exact(args, 1);
				Console.WriteLine(store.Home);
				return;
			case "init":
				if (args.Length != 4)
					throw new ArgumentException("cpm init STAGING ID VERSION");
				Init(args[1], args[2], args[3]);
				return;
			case "pack-project":
				Exact(args, 6);
				PackProject(args[1], args[2], args[3], args[4], args[5]);
				return;
			case "pack":
				Exact(args, 3);
				CpmFormat.Pack(args[1], args[2]);
				Console.WriteLine(args[2]);
				return;
			case "verify":
				Exact(args, 2);
				var archive = CpmFormat.Inspect(args[1]);
				CpmFormat.VerifyPayloads(archive);
				Console.WriteLine($"{archive.Manifest.Id}@{archive.Manifest.Version} SHA-256 {archive.Sha256} (integrity, not publisher authentication)");
				return;
			case "registry":
				Exact(args, 4);
				if (args[1] != "publish-local")
					throw new ArgumentException("cpm registry publish-local ROOT FILE.cypkg");
				PublishLocal(args[2], args[3]);
				return;
			case "local":
				Local(store, args);
				return;
			case "source":
				Source(store, args);
				return;
			case "cache":
				Cache(store, args);
				return;
			case "info":
				if (args.Length is < 2 or > 3)
					throw new ArgumentException("cpm info ID [SOURCE]");
				var candidates = store.Candidates(args[1], args.Length == 3 ? args[2] : "official", false);
				var info = candidates.Select(c => new { c.Id, c.Version, c.Source, c.Sha256 });
				Console.WriteLine(JsonSerializer.Serialize(info, CpmFormat.Json));
				return;
		}
		if (args[0] is not ("add" or "remove" or "restore" or "update" or "list" or "tree")) throw new ArgumentException("Unknown CPM command: " + args[0]);
		if (args.Length < 2) throw new ArgumentException("Specify a .cyberproj path as the second argument.");
		var project = CyberProjectLoader.Load(args[1]);
		if (args[0] is "list" or "tree") {
			Exact(args, 2);
			var l = CpmResolver.ReadLock(project) ?? throw new InvalidDataException("No CPM lock; run restore.");
			// JSON output is also the IDE integration contract.
			Console.WriteLine(JsonSerializer.Serialize(l, CpmFormat.Json));
			return;
		}
		if (args[0] is "restore" or "update") {
			if (project.Packages is null) throw new InvalidDataException("Add a packages object to the project before using CPM restore.");
			var flags = args.Skip(2).ToArray();
			if (flags.Any(f => f is not ("--offline" or "--locked" or "--dry-run")) ||
				flags.Distinct().Count() != flags.Length || (args[0] == "update" &&
				flags.Contains("--locked"))) throw new ArgumentException("Invalid restore/update flags.");
			if (flags.Contains("--dry-run")) {
				var result = new CpmResolver(store, project, flags.Contains("--offline"), false,
					args[0] == "update").Resolve(flags.Contains("--locked"));
				Console.WriteLine(JsonSerializer.Serialize(result.Lock, CpmFormat.Json));
				return;
			}
			Restore(project, flags.Contains("--locked"), flags.Contains("--offline"), args[0] == "update");
			return;
		}
		if (args.Length < 3) throw new ArgumentException("cpm add/remove PROJECT PACKAGE [--source NAME|--local] [--offline]");
		using var guard = Guard(project.ProjectDirectory);
		// Reload under the exclusive mutation lock.
		project = CyberProjectLoader.Load(project.ProjectFile);
		if (project.Dependencies.Count != 0) throw new InvalidDataException("Remove legacy dependencies before switching this project to CPM packages.");
		var packages = project.Packages?.ToDictionary(x => x.Key, x => x.Value,
			StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
		string spec = args[2];
		bool offline = false;
		string? source = null;
		string? staging = null;
		int firstOption = 3;
		if (spec == "--path" && args[0] == "add") {
			if (args.Length < 4) throw new ArgumentException("--path requires a staging directory with package.json.");
			staging = args[3];
			firstOption = 4;
		}
		for (int i = firstOption; i < args.Length; i++) {
			if (args[i] == "--offline" && !offline) offline = true;
			else if (args[i] == "--local" && source is null) source = "local";
			else if (args[i] == "--source" && source is null && i + 1 < args.Length) source = CpmFormat.Id(args[++i]);
			else throw new ArgumentException("Invalid add/remove option: " + args[i]);
		}
		if (args[0] == "remove") {
			if (source is not null || !packages.Remove(CpmFormat.Id(spec))) throw new InvalidDataException("Package is not a direct dependency, or source was specified for remove.");
		} else {
			if (staging is not null || spec.EndsWith(".cypkg", StringComparison.OrdinalIgnoreCase)) {
				if (source is not (null or "local")) throw new ArgumentException("File packages use the local source.");
				using var localGuard = Guard(store.Home);
				var temporary = staging is null ? null : Path.Combine(Path.GetTempPath(),
					"cpm-" + Guid.NewGuid().ToString("N") + ".cypkg");
				try {
					if (temporary is not null) CpmFormat.Pack(staging!, temporary);
					var imported = store.Import(temporary ?? spec);
					packages[imported.Id] = new(imported.Version, "local");
				} finally {
					if (temporary is not null) File.Delete(temporary);
				}
			} else {
				if (spec.StartsWith("local:", StringComparison.Ordinal)) {
					if (source is not (null or "local")) throw new ArgumentException("Conflicting sources.");
					source = "local";
					spec = spec[6..];
				}
				int at = spec.IndexOf('@');
				var id = CpmFormat.Id(at < 0 ? spec : spec[..at]);
				var req = new CpmRequirement(at < 0 ? "*" : spec[(at + 1)..], source ?? "official");
				CpmFormat.ValidateRequirement(req);
				packages[id] = req;
			}
		}
		var result2 = new CpmResolver(store, project, offline, false, false).Resolve(false, packages);
		var oldProject = File.ReadAllText(project.ProjectFile);
		var lockPath = CpmResolver.LockPath(project);
		var oldLock = File.Exists(lockPath) ? File.ReadAllText(lockPath) : null;
		var json = JsonNode.Parse(oldProject,
			documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip,
			AllowTrailingCommas = true })!.AsObject();
		json["packages"] = JsonSerializer.SerializeToNode(packages.OrderBy(p => p.Key,
			StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value), CpmFormat.Json);
		json.Remove("dependencies");
		// The resolver and all integrity checks finish before either project file changes.
		// Each replacement is atomic; a process crash between replacements is detected by inputSha256 on the next build.
		try {
			CpmFormat.AtomicJson(lockPath, result2.Lock);
			CpmFormat.AtomicText(project.ProjectFile, json.ToJsonString(CpmFormat.Json) + "\n");
		} catch { if (oldLock is null) File.Delete(lockPath);
		else CpmFormat.AtomicText(lockPath, oldLock);
		throw; }
		Console.WriteLine($"{args[0]}: {result2.Lock.Packages.Length} resolved package(s).");
	}
	private static void Init(string directory, string id, string version) {
		_ = CpmFormat.Id(id);
		_ = CpmVersion.Parse(version);
		Directory.CreateDirectory(directory);
		if (Directory.EnumerateFileSystemEntries(directory).Any()) throw new InvalidDataException("Staging directory must be empty.");
		Directory.CreateDirectory(Path.Combine(directory, "lib", "common"));
		// Meta is valid immediately; change type and populate exports for library packages.
		CpmFormat.AtomicJson(Path.Combine(directory, "package.json"), new CpmManifest(1, id, version, "meta",
			new(), new()));
		Console.WriteLine("Created package staging: " + Path.GetFullPath(directory));
	}
	private static void PackProject(string path, string id, string version, string module, string output) {
		_ = CpmFormat.Id(id);
		var semver = CpmVersion.Parse(version);
		CpmFormat.SafePath(module);
		var project = CyberProjectLoader.Load(path);
		if (project.Dependencies.Count != 0 ||
			project.ProjectReferences.Count != 0) throw new InvalidDataException("pack-project requires CPM dependencies and no project references; pack a staging manifest manually for composite projects.");
		var numeric = $"{semver.Major}.{semver.Minor}.{semver.Patch}";
		var staging = Path.Combine(Path.GetTempPath(), "cpm-pack-" + Guid.NewGuid().ToString("N"));
		bool native = project.Target.Runtime == CyberRuntimeTarget.Native;
		// The current CYLIB ABI is numeric, independent of the package SemVer identity.
		var relative = native ? "lib/native/library.cylib" : "lib/common/library.cylib";
		var target = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(target)!);
		try {
			if (native) {
				var result = Cyber.Compiler.Compilation.CyberLibraryPacker.PackNativeProject(project, module,
					target, numeric);
				if (!result.Success) throw new InvalidDataException(string.Join(Environment.NewLine,
					result.Diagnostics.Select(d => d.Message)));
			} else {
				var result = Cyber.Compiler.Compilation.CyberLibraryPacker.PackProject(project, module,
					target, numeric);
				if (!result.Success) throw new InvalidDataException(string.Join(Environment.NewLine,
					result.Diagnostics.Select(d => d.Message)));
			}
			var dependencies = project.Packages?.ToDictionary(p => p.Key, p => p.Value,
				StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
			var manifest = new CpmManifest(1, id, version, native ? "native" : "library",
				new() { [module] = new(relative) }, dependencies,
				Runtimes: [native ? "native" : "lumine"], Targets: native ? [project.Target.NativePackageTargetKey] : null);
			CpmFormat.AtomicJson(Path.Combine(staging, "package.json"), manifest);
			CpmFormat.Pack(staging, output);
			Console.WriteLine(output);
		} finally {
			Directory.Delete(staging, true);
		}
	}
	private static void PublishLocal(string root, string file) {
		root = Path.GetFullPath(root);
		using var guard = Guard(root);
		var a = CpmFormat.Inspect(file);
		CpmFormat.VerifyPayloads(a);
		var id = CpmFormat.Id(a.Manifest.Id);
		var indexPath = Path.Combine(root, "v1", "packages", id, "versions.json");
		var index = File.Exists(indexPath) ? CpmFormat.Read<CpmRegistryIndex>(indexPath) : new CpmRegistryIndex(1, id, []);
		if (index.FormatVersion != 1 || CpmFormat.Id(index.Id) != id ||
			index.Versions is null) throw new InvalidDataException("Invalid registry index.");
		var existing = index.Versions.SingleOrDefault(e => e.Version == a.Manifest.Version);
		if (existing is not null && existing.Sha256 != a.Sha256) throw new InvalidDataException("Published package version is immutable; increment version.");
		var relative = "v1/artifacts/" + a.Sha256 + ".cypkg";
		var dest = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
		if (!File.Exists(dest)) {
			var tmp = dest + ".tmp-" + Guid.NewGuid().ToString("N");
			try {
				File.Copy(file, tmp);
				if (CpmFormat.Hash(tmp) != a.Sha256) throw new InvalidDataException("Package changed while publishing.");
				File.Move(tmp, dest);
			} finally {
				File.Delete(tmp);
			}
		}
		if (CpmFormat.Hash(dest) != a.Sha256) throw new InvalidDataException("Registry artifact was modified.");
		if (existing is null) {
			var next = index with { Versions = index.Versions.Append(new(a.Manifest.Version, a.Sha256,
				relative)).OrderBy(e => CpmVersion.Parse(e.Version)).ThenBy(e => e.Version,
				StringComparer.Ordinal).ToArray() };
			CpmFormat.AtomicJson(indexPath, next);
		}
		Console.WriteLine($"Published {id}@{a.Manifest.Version} to static registry {root}");
	}
	private static void Local(CpmStore store, string[] args) {
		if (args.Length == 2 && args[1] == "list") {
			Console.WriteLine(JsonSerializer.Serialize(store.LocalCandidates().Select(c => new { c.Id, c.Version,
				c.Sha256 }), CpmFormat.Json));
			return;
		}
		if (args.Length == 3 && args[1] is "add" or "import") { using var guard = Guard(store.Home); var c = store.Import(args[2]); Console.WriteLine($"{c.Id}@{c.Version} {c.Sha256}"); return; }
		if (args.Length == 3 && args[1] == "remove") {
			using var guard = Guard(store.Home);
			int at = args[2].IndexOf('@');
			if (at <= 0) throw new ArgumentException("local remove requires ID@VERSION.");
			var id = CpmFormat.Id(args[2][..at]);
			var version = args[2][(at + 1)..];
			_ = CpmVersion.Parse(version);
			Directory.CreateDirectory(store.Local);
			foreach (var f in Directory.EnumerateFiles(store.Local,
				"*.cypkg")) { var a = CpmFormat.Inspect(f); if (CpmFormat.Id(a.Manifest.Id) == id &&
				a.Manifest.Version == version) File.Delete(f); } return;
		}
		throw new ArgumentException("cpm local add FILE | list | remove ID@VERSION");
	}
	private static void Source(CpmStore store, string[] args) {
		if (args.Length == 2 && args[1] == "list") {
			Console.WriteLine(JsonSerializer.Serialize(store.Sources, CpmFormat.Json));
			return;
		}
		if (args.Length < 3) throw new ArgumentException("cpm source add NAME HTTPS_URL | list | enable/disable/remove NAME");
		using var guard = Guard(store.Home);
		var name = CpmFormat.Id(args[2]);
		if (name == "local") throw new ArgumentException("local is a built-in source.");
		if (args[1] == "add-git" && args.Length == 6) {
			var uri = CpmStore.Https(args[3]);
			if (uri.Query.Length != 0) throw new ArgumentException("Git URL cannot have a query.");
			var file = CpmFormat.SafePath(args[5]);
			if (!file.EndsWith(".cypkg", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Git source file must be .cypkg.");
			Cyber.Compiler.Compilation.CyberGitPackageResolver.ValidateSource(uri.AbsoluteUri, args[4], file,
				allowPackage: true);
			if (!store.Sources.TryAdd(name, new(uri.AbsoluteUri, true, "git", args[4],
				file))) throw new InvalidDataException("Source already exists.");
		} else if (args[1] == "add" && args.Length == 4) {
			var uri = CpmStore.Https(args[3]);
			if (uri.Query.Length != 0) throw new ArgumentException("Registry base URL cannot have a query.");
			if (!store.Sources.TryAdd(name,
				new(uri.AbsoluteUri.TrimEnd('/') + "/"))) throw new InvalidDataException("Source already exists; remove it explicitly before replacing it.");
		} else if (args[1] == "remove" && args.Length == 3) {
			if (!store.Sources.Remove(name)) throw new InvalidDataException("Unknown source.");
		} else if (args[1] is "enable" or "disable" && args.Length == 3) {
			if (!store.Sources.TryGetValue(name, out var s)) throw new InvalidDataException("Unknown source.");
			store.Sources[name] = s with { Enabled = args[1] == "enable" };
		} else throw new ArgumentException("Invalid source command.");
		store.SaveSources();
	}
	private static void Cache(CpmStore store, string[] args) {
		Exact(args, 2);
		var dir = Path.Combine(store.Home, "cache");
		if (args[1] == "size") {
			Console.WriteLine(Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*",
				SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0);
			return;
		}
		if (args[1] == "verify") {
			if (Directory.Exists(store.Objects)) foreach (var objectDirectory in Directory.EnumerateDirectories(store.Objects)) {
				var f = Path.Combine(objectDirectory, "package.cypkg");
				var a = CpmFormat.Inspect(f);
				if (Path.GetFileName(objectDirectory) != a.Sha256) throw new InvalidDataException("Object hash mismatch: " + f);
				var files = Path.Combine(objectDirectory, "files");
				if (Directory.Exists(files)) foreach (var extracted in Directory.EnumerateFiles(files, "*",
					SearchOption.AllDirectories)) {
					var relative = Path.GetRelativePath(files, extracted).Replace('\\', '/');
					if (!a.Checksums.TryGetValue(relative, out var sha) ||
						CpmFormat.Hash(extracted) != sha) throw new InvalidDataException("Extracted object hash mismatch: " + extracted);
				}
			}
			Console.WriteLine("Package objects and extracted files verified.");
			return;
		}
		if (args[1] == "clean") {
			using var guard = Guard(store.Home);
			var metadata = Path.Combine(dir, "metadata");
			if (Directory.Exists(metadata)) Directory.Delete(metadata, true);
			Console.WriteLine("Metadata cache removed; package objects and local source preserved.");
			return;
		}
		throw new ArgumentException("cpm cache size|verify|clean");
	}
	private static void Exact(string[] args, int count) {
		if (args.Length != count) throw new ArgumentException("Unexpected number of arguments. Run cpm help.");
	}
    private static void Help() => Console.WriteLine("""
        Cyber Package Manager (CPM) - CYPKG v1 / lock v1
          cpm init STAGING ID VERSION
          cpm pack STAGING OUTPUT.cypkg
          cpm pack-project PROJECT ID VERSION MODULE OUTPUT.cypkg
          cpm verify FILE.cypkg
          cpm local add FILE.cypkg | list | remove ID@VERSION
          cpm source add NAME HTTPS_URL | list | enable/disable/remove NAME
          cpm registry publish-local ROOT FILE.cypkg
          cpm source add-git NAME HTTPS_GIT_URL REF FILE.cypkg
          cpm add PROJECT ID[@RANGE] [--local|--source NAME] [--offline]
          cpm add PROJECT FILE.cypkg
          cpm add PROJECT --path STAGING
          cpm remove PROJECT ID
          cpm restore PROJECT [--locked] [--offline] [--dry-run]
          cpm update PROJECT [--offline] [--dry-run]
          cpm list PROJECT | tree PROJECT (JSON)
          cpm info ID [SOURCE]
          cpm cache size|verify|clean
          cpm home
        """);
}
