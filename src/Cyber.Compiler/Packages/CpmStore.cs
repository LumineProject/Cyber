using System.IO.Compression;
using System.Net;
using Cyber.Compiler.Compilation;

namespace Cyber.Compiler.Packages;

internal sealed record CpmSource(string Url, bool Enabled = true, string Kind = "registry", string? Ref = null,
	string? File = null);
internal sealed record CpmRegistryEntry(string Version, string Sha256, string Download);
internal sealed record CpmRegistryIndex(int FormatVersion, string Id, CpmRegistryEntry[] Versions);
internal sealed record CpmCandidate(string Id, string Version, string Source, string Origin, string Sha256,
	string Location, string? GitCommit = null);

internal sealed class CpmStore {
	public string Home { get; } = Path.GetFullPath(Environment.GetEnvironmentVariable("CYBER_PACKAGE_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cyber", "packages"));
	public string Local => Path.Combine(Home, "local");
	public string Objects => Path.Combine(Home, "cache", "objects");
	public string SourcesFile => Path.Combine(Home, "sources.json");
	private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
	private Dictionary<string, CpmSource>? _sources;
	private List<CpmCandidate>? _local;
	public Dictionary<string, CpmSource> Sources => _sources ??= File.Exists(SourcesFile) ? CpmFormat.Read<Dictionary<string, CpmSource>>(SourcesFile) : new(StringComparer.Ordinal);
	public void SaveSources() => CpmFormat.AtomicJson(SourcesFile, Sources);
	public static Uri Https(string value) {
		if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps ||
			u.UserInfo.Length != 0 ||
			u.Fragment.Length != 0) throw new InvalidDataException("Registry URLs must use HTTPS without credentials/fragments.");
		return u;
	}
	public string Origin(string source) {
		source = CpmFormat.Id(source);
		if (source == "local") return "local";
		if (!Sources.TryGetValue(source, out var entry) ||
			!entry.Enabled) throw new InvalidDataException($"Source '{source}' is not configured/enabled. Configure it with cpm source add.");
		var u = Https(entry.Url);
		if (u.Query.Length != 0) throw new InvalidDataException("Registry base URL cannot have a query.");
		return entry.Kind switch { "registry" => u.AbsoluteUri.TrimEnd('/') + "/", "git" => u.AbsoluteUri,
			_ => throw new InvalidDataException("Unsupported source kind.") };
	}
	private static Uri DownloadUri(Uri root, string value) {
		if (!Uri.TryCreate(root, value, out var u) || u.Scheme != "https" || u.UserInfo.Length != 0 ||
			u.Fragment.Length != 0 || u.Query.Length != 0 || u.Host != root.Host ||
			u.Port != root.Port) throw new InvalidDataException("Registry download must use the configured HTTPS origin.");
		return u;
	}
	private static void Fetch(Uri url, string dest, long limit) {
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
		using var response = Http.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
		if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException($"Registry object not found: {url}");
		response.EnsureSuccessStatusCode();
		if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Download exceeds size limit.");
		using var input = response.Content.ReadAsStream(cts.Token);
		using var output = File.Create(dest);
		var buf = new byte[65536];
		long bytes = 0;
		int n;
		while ((n = input.ReadAsync(buf.AsMemory(),
			cts.Token).AsTask().GetAwaiter().GetResult()) != 0) { if ((bytes += n) > limit) throw new InvalidDataException("Download exceeds size limit."); output.Write(buf, 0, n); }
	}
	private string Temp() {
		var dir = Path.Combine(Home, "temp");
		Directory.CreateDirectory(dir);
		return Path.Combine(dir, Guid.NewGuid().ToString("N"));
	}
	public IReadOnlyList<CpmCandidate> LocalCandidates() {
		if (_local is not null) return _local;
		var all = new List<CpmCandidate>();
		Directory.CreateDirectory(Local);
		foreach (var file in Directory.EnumerateFiles(Local, "*.cypkg").Order(StringComparer.Ordinal)) {
			var a = CpmFormat.Inspect(file);
			var id = CpmFormat.Id(a.Manifest.Id);
			var c = new CpmCandidate(id, a.Manifest.Version, "local", "local", a.Sha256, file);
			var old = all.FirstOrDefault(x => x.Id == id && x.Version == c.Version);
			if (old is not null && old.Sha256 != c.Sha256) throw new InvalidDataException($"Local source conflict: {id}@{c.Version} has different contents.");
			if (old is null) all.Add(c);
		}
		return _local = all;
	}
	public CpmCandidate Import(string file) {
		var a = CpmFormat.Inspect(file);
		var id = CpmFormat.Id(a.Manifest.Id);
		var existing = LocalCandidates().FirstOrDefault(c => c.Id == id && c.Version == a.Manifest.Version);
		if (existing is not null) {
			if (existing.Sha256 != a.Sha256) throw new InvalidDataException($"Local version is immutable: {id}@{a.Manifest.Version}");
			return existing;
		}
		var path = Path.Combine(Local, id + "." + a.Manifest.Version + ".cypkg");
		var tmp = Temp();
		try {
			File.Copy(file, tmp);
			if (CpmFormat.Hash(tmp) != a.Sha256) throw new InvalidDataException("Package changed during import.");
			MoveOnce(tmp, path, a.Sha256);
		} finally {
			File.Delete(tmp);
		}
		_local = null;
		return new(id, a.Manifest.Version, "local", "local", a.Sha256, path);
	}
	public IReadOnlyList<CpmCandidate> Candidates(string id, string source, bool offline) {
		id = CpmFormat.Id(id);
		source = CpmFormat.Id(source);
		if (source == "local") return LocalCandidates().Where(c => c.Id == id).ToArray();
		if (id.StartsWith("cyber.", StringComparison.Ordinal) && source != "official") throw new InvalidDataException($"Reserved package '{id}' requires official (or explicitly local) source.");
		var origin = Origin(source);
		var root = Https(origin);
		var config = Sources[source];
		if (config.Kind == "git") return GitCandidates(id, source, origin, config, offline);
		var indexUri = new Uri(root, "v1/packages/" + id + "/versions.json");
		var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(indexUri.AbsoluteUri))).ToLowerInvariant();
		var cache = Path.Combine(Home, "cache", "metadata", key + ".json");
		if (!offline) {
			var tmp = Temp();
			try {
				Fetch(indexUri, tmp, 4 * 1024 * 1024);
				_ = Parse(tmp);
				Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
				File.Move(tmp, cache, true);
			} catch (FileNotFoundException) {
				return [];
			} finally {
				File.Delete(tmp);
			}
		}
		if (!File.Exists(cache)) return [];
		var index = Parse(cache);
		return index.Versions.Select(e => new CpmCandidate(id, e.Version, source, origin, e.Sha256, DownloadUri(root,
			e.Download).AbsoluteUri)).ToArray();
		CpmRegistryIndex Parse(string path) {
			var index = CpmFormat.Read<CpmRegistryIndex>(path);
			if (index.FormatVersion != 1 || CpmFormat.Id(index.Id) != id || index.Versions is null ||
				index.Versions.Length > 4096) throw new InvalidDataException("Invalid registry index.");
			var seen = new HashSet<string>(StringComparer.Ordinal);
			foreach (var e in index.Versions) {
				_ = CpmVersion.Parse(e.Version);
				_ = DownloadUri(root, e.Download);
				if (!seen.Add(e.Version) || !CpmFormat.IsHash(e.Sha256)) throw new InvalidDataException("Duplicate version or invalid registry checksum.");
			}
			return index;
		}
	}
	private IReadOnlyList<CpmCandidate> GitCandidates(string id, string source, string origin, CpmSource config,
		bool offline) {
		var revision = config.Ref ?? throw new InvalidDataException("Git source requires ref.");
		var file = CpmFormat.SafePath(config.File ?? "");
		if (!file.EndsWith(".cypkg", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Git source requires a prebuilt .cypkg.");
		var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(origin + "\n" + revision + "\n" + file))).ToLowerInvariant();
		var metadata = Path.Combine(Home, "cache", "metadata", "git-" + key + ".json");
		if (offline) {
			if (!File.Exists(metadata)) return [];
			var saved = CpmFormat.Read<CpmCandidate>(metadata);
			if (saved.Id != id || saved.Origin != origin || saved.Location != file ||
				saved.GitCommit is not { Length: 40 } ||
				!saved.GitCommit.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid cached Git metadata.");
			return [saved with { Source = source }];
		}
		var (temp, commit) = CyberGitPackageResolver.FetchPackage(origin, revision, file, Path.Combine(Home, "temp"));
		try {
			var archive = CpmFormat.Inspect(temp);
			if (CpmFormat.Id(archive.Manifest.Id) != id) throw new InvalidDataException($"Git artifact is {archive.Manifest.Id}, expected {id}.");
			var candidate = new CpmCandidate(id, archive.Manifest.Version, source, origin, archive.Sha256,
				file, commit);
			var dest = ObjectPath(archive.Sha256);
			Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
			MoveOnce(temp, dest, archive.Sha256);
			CpmFormat.AtomicJson(metadata, candidate);
			return [candidate];
		} finally {
			File.Delete(temp);
		}
	}
	public string ObjectPath(string sha) {
		if (!CpmFormat.IsHash(sha)) throw new InvalidDataException("Invalid object hash.");
		return Path.Combine(Objects, sha, "package.cypkg");
	}
	public CpmArchive Materialize(CpmCandidate c, bool offline, bool cacheOnly = false) {
		var path = ObjectPath(c.Sha256);
		if (!File.Exists(path)) {
			if (cacheOnly) throw new InvalidDataException($"Missing package object {c.Id}@{c.Version}; run cpm restore.");
			var tmp = Temp();
			try {
				if (c.Source == "local") File.Copy(c.Location, tmp);
				else {
					if (offline) throw new InvalidDataException($"Offline cache miss: {c.Id}@{c.Version}");
					if (c.GitCommit is not null) {
						if (!Sources.TryGetValue(c.Source, out var config) || config.Kind != "git" ||
							config.File != c.Location ||
							Origin(c.Source) != c.Origin) throw new InvalidDataException("Locked Git source configuration differs.");
						var (artifact, commit) = CyberGitPackageResolver.FetchPackage(c.Origin, c.GitCommit, c.Location,
							Path.Combine(Home, "temp"));
						try {
							if (commit != c.GitCommit) throw new InvalidDataException("Git commit mismatch.");
							File.Move(artifact, tmp);
						} finally {
							File.Delete(artifact);
						}
					} else Fetch(DownloadUri(Https(c.Origin), c.Location), tmp, CpmFormat.MaxArchive);
				}
				Check(CpmFormat.Inspect(tmp));
				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				MoveOnce(tmp, path, c.Sha256);
			} finally {
				File.Delete(tmp);
			}
		}
		var a = CpmFormat.Inspect(path);
		Check(a);
		return a;
		void Check(CpmArchive archive) {
			if (archive.Sha256 != c.Sha256 || CpmFormat.Id(archive.Manifest.Id) != c.Id ||
				archive.Manifest.Version != c.Version) throw new InvalidDataException($"Package identity/hash mismatch: {c.Id}@{c.Version}");
		}
	}
	private static void MoveOnce(string temp, string path, string sha) {
		try {
			File.Move(temp, path);
		} catch (IOException) when (File.Exists(path)) {
			if (CpmFormat.Hash(path) != sha) throw new InvalidDataException($"Immutable object conflict: {path}");
		}
	}
	public string Export(CpmArchive a, string relative) {
		CpmFormat.SafePath(relative);
		var dest = Path.Combine(Objects, a.Sha256, "files", relative.Replace('/', Path.DirectorySeparatorChar));
		if (!a.Checksums.TryGetValue(relative,
			out var expected)) throw new InvalidDataException("Export missing in checksum table.");
		if (!File.Exists(dest)) {
			var tmp = Temp();
			try {
				using (var zip = ZipFile.OpenRead(a.File)) { using var s = (zip.GetEntry(relative) ?? throw new InvalidDataException("Missing export.")).Open(); using var f = File.Create(tmp); s.CopyTo(f); }
				if (CpmFormat.Hash(tmp) != expected) throw new InvalidDataException("Extracted file hash mismatch.");
				Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
				MoveOnce(tmp, dest, expected);
			} finally {
				File.Delete(tmp);
			}
		}
		if (CpmFormat.Hash(dest) != expected) throw new InvalidDataException($"Cached export was modified: {relative}");
		return dest;
	}
}
