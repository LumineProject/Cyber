using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cyber.Compiler.Compilation;

namespace Cyber.Compiler.Packages;

[JsonConverter(typeof(CpmRequirementConverter))]
internal sealed record CpmRequirement(string Version = "*", string Source = "official");
internal sealed class CpmRequirementConverter : JsonConverter<CpmRequirement> {
	public CpmRequirementConverter() { }
	public override CpmRequirement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
		if (reader.TokenType == JsonTokenType.String) return new(reader.GetString()!);
		using var doc = JsonDocument.ParseValue(ref reader);
		if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("A package dependency must be a version string or object.");
		string version = "*", source = "official";
		foreach (var prop in doc.RootElement.EnumerateObject()) {
			if (prop.Value.ValueKind != JsonValueKind.String) throw new JsonException("Dependency version/source must be strings.");
			if (prop.Name == "version") version = prop.Value.GetString()!;
			else if (prop.Name == "source") source = prop.Value.GetString()!;
			else throw new JsonException("Unknown package requirement property: " + prop.Name);
		}
		return new(version, source);
	}
	public override void Write(Utf8JsonWriter writer, CpmRequirement value, JsonSerializerOptions options) {
		writer.WriteStartObject();
		writer.WriteString("version", value.Version);
		writer.WriteString("source", value.Source);
		writer.WriteEndObject();
	}
}
internal sealed record CpmExport(string? Library = null, Dictionary<string, string>? Targets = null);
internal sealed record CpmCompatibility(string? Cyber = null, int[]? Cylib = null, string[]? Runtimes = null);
internal sealed record CpmManifest(int FormatVersion, string Id, string Version, string Type,
	Dictionary<string, CpmExport> Exports, Dictionary<string, CpmRequirement> Dependencies,
	string[]? Runtimes = null, string[]? Targets = null, string? Description = null, string? License = null,
	Dictionary<string, Dictionary<string, CpmRequirement>>? TargetDependencies = null,
	Dictionary<string, Dictionary<string, CpmRequirement>>? FeatureDependencies = null,
	string[]? Authors = null, CpmCompatibility? Compatibility = null);
internal sealed record CpmArchive(CpmManifest Manifest, string Sha256, Dictionary<string, string> Checksums,
	string File);

internal static class CpmFormat {
	public const long MaxArchive = 512L * 1024 * 1024;
	public const long MaxExpanded = 1024L * 1024 * 1024;
	public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true,
		PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		NumberHandling = JsonNumberHandling.Strict, RespectNullableAnnotations = true,
		RespectRequiredConstructorParameters = true };
	public static string Id(string id) {
        if (id is null || !Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9][A-Za-z0-9_-]*)*\z") || id.Length > 128)
			throw new InvalidDataException($"Invalid package/source ID '{id}'.");
		return id.ToLowerInvariant();
	}
	public static string Hash(Stream stream) => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
	public static string Hash(string path) {
		using var f = File.OpenRead(path);
		return Hash(f);
	}
	public static bool IsHash(string? value) => value is { Length: 64 } &&
		value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
	public static T Read<T>(Stream stream) {
		using var doc = JsonDocument.Parse(stream);
		CheckJson(doc.RootElement);
		return doc.RootElement.Deserialize<T>(Json) ?? throw new InvalidDataException("Null JSON document.");
	}
	public static T Read<T>(string path) {
		using var f = File.OpenRead(path);
		return Read<T>(f);
	}
	private static void CheckJson(JsonElement e) {
		if (e.ValueKind == JsonValueKind.Object) {
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var p in e.EnumerateObject()) {
				if (!names.Add(p.Name)) throw new InvalidDataException($"Duplicate JSON key '{p.Name}'.");
				CheckJson(p.Value);
			}
		} else if (e.ValueKind == JsonValueKind.Array) foreach (var item in e.EnumerateArray()) CheckJson(item);
	}
	public static void AtomicJson<T>(string path, T data) => AtomicText(path, JsonSerializer.Serialize(data,
		Json) + "\n");
	public static void AtomicText(string path, string data) {
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
		try {
			File.WriteAllText(temp, data);
			File.Move(temp, path, true);
		} finally {
			File.Delete(temp);
		}
	}
	public static string SafePath(string path) {
        if (string.IsNullOrEmpty(path) || path.Length > 512 || path.Contains('\\') || path.Split('/').Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ') || s.Any(c => c < 32 || "<>:\"|?*".Contains(c)) || Regex.IsMatch(s.Split('.')[0], @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase)))
			throw new InvalidDataException($"Unsafe archive path '{path}'.");
		return path;
	}
	public static void ValidateRequirement(CpmRequirement req) {
		if (req is null) throw new InvalidDataException("Null package requirement.");
		_ = new CpmRange(req.Version);
		_ = Id(req.Source);
	}
	public static void ValidateManifest(CpmManifest m) {
		if (m.FormatVersion != 1 || m.Type is not ("library" or "native" or "mixed" or "framework" or "meta" or "assets")) throw new InvalidDataException("Unsupported package format/type.");
		_ = Id(m.Id);
		_ = CpmVersion.Parse(m.Version);
		if (m.Exports is null || m.Dependencies is null) throw new InvalidDataException("exports and dependencies are required.");
		if ((m.Type is "library" or "native" or "mixed" or "framework") &&
			m.Exports.Count == 0) throw new InvalidDataException("Library package must export CYLIB modules.");
		foreach (var (module, export) in m.Exports) {
			SafePath(module);
			if (module.Trim() != module || module.StartsWith("std/", StringComparison.OrdinalIgnoreCase) || module.EndsWith(".cyber", StringComparison.OrdinalIgnoreCase) || module.EndsWith(".cylib", StringComparison.OrdinalIgnoreCase) || export is null) throw new InvalidDataException($"Reserved/invalid module: {module}");
			var paths = ExportPaths(export).ToArray();
			if (paths.Length == 0) throw new InvalidDataException($"Export {module} has no library.");
			foreach (var path in paths)
                if (!SafePath(path).StartsWith("lib/", StringComparison.Ordinal) || !path.EndsWith(".cylib", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Export '{module}' must reference lib/*.cylib.");
        }
        foreach (var map in new[] { m.Dependencies }.Concat(m.TargetDependencies?.Values.AsEnumerable() ?? []).Concat(m.FeatureDependencies?.Values.AsEnumerable() ?? []))
            { if (map is null) throw new InvalidDataException("Null dependency map."); foreach (var (id, req) in map) { _ = Id(id); ValidateRequirement(req); } }
        if (m.Runtimes?.Any(r => r is not ("native" or "lumine")) == true || m.Compatibility?.Runtimes?.Any(r => r is not ("native" or "lumine")) == true) throw new InvalidDataException("Unsupported runtime in package.");
        if (m.Compatibility?.Cyber is { } range) _ = new CpmRange(range);
        if (m.Compatibility?.Cylib?.Any(v => v < 1) == true) throw new InvalidDataException("Invalid CYLIB compatibility version.");
    }
    public static IEnumerable<string> ExportPaths(CpmExport export) =>
        (export.Library is null ? Enumerable.Empty<string>() : new[] { export.Library! }).Concat(export.Targets?.Values.AsEnumerable() ?? []);
    public static string HashEntry(ZipArchiveEntry entry)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); using var stream = entry.Open();
        byte[] buffer = new byte[65536]; long count = 0; int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            if ((count += n) > entry.Length || count > MaxArchive) throw new InvalidDataException("Expanded entry exceeds declared size.");
            hash.AppendData(buffer, 0, n);
        }
        if (count != entry.Length) throw new InvalidDataException("Expanded entry length mismatch.");
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    public static CpmArchive Inspect(string file)
    {
        using var input = File.OpenRead(file);
        if (input.Length > MaxArchive) throw new InvalidDataException("Package compressed size exceeds limit.");
        string sha = Hash(input); input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        if (zip.Entries.Count > 8192) throw new InvalidDataException("Too many package entries.");
        foreach (var entry in zip.Entries)
        {
            SafePath(entry.FullName);
            int mode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (mode is not (0 or 0x8000) || (entry.ExternalAttributes & 0x410) != 0 || !entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException($"Invalid/duplicate archive entry: {entry.FullName}");
            if (entry.Length > MaxArchive || (total += entry.Length) > MaxExpanded) throw new InvalidDataException("Expanded package exceeds limit.");
        }
        foreach (var name in entries.Keys)
        {
            var parent = name;
            while (parent.Contains('/')) { parent = parent[..parent.LastIndexOf('/')]; if (entries.ContainsKey(parent)) throw new InvalidDataException("File/directory collision in package."); }
        }
        T Metadata<T>(string name)
        {
            if (!entries.TryGetValue(name, out var e) || e.FullName != name || e.Length > 4 * 1024 * 1024) throw new InvalidDataException($"Missing/oversized {name}.");
            using var s = e.Open(); using var data = new MemoryStream(); byte[] buffer = new byte[65536]; int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) != 0) { if (data.Length + n > e.Length) throw new InvalidDataException("Oversized package metadata."); data.Write(buffer, 0, n); }
            if (data.Length != e.Length) throw new InvalidDataException("Metadata length mismatch."); data.Position = 0; return Read<T>(data);
        }
        var manifest = Metadata<CpmManifest>("package.json"); ValidateManifest(manifest);
        var hashes = Metadata<Dictionary<string, string>>("checksums.json");
        if (hashes.Count != entries.Count - 1 || hashes.ContainsKey("checksums.json")) throw new InvalidDataException("Checksum table does not cover all package files.");
        foreach (var entry in entries.Values.Where(e => e.FullName != "checksums.json"))
        {
            if (!hashes.TryGetValue(entry.FullName, out var expected) || !IsHash(expected) || HashEntry(entry) != expected) throw new InvalidDataException($"Checksum mismatch: {entry.FullName}");
        }
        foreach (var export in manifest.Exports.Values)
            foreach (var path in ExportPaths(export))
                if (!hashes.ContainsKey(path)) throw new InvalidDataException($"Missing export '{path}'.");
        return new(manifest, sha, hashes, Path.GetFullPath(file));
    }
    public static void VerifyPayloads(CpmArchive archive)
    {
        var temp = Path.Combine(Path.GetTempPath(), "cpm-verify-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
        try
        {
            using var zip = ZipFile.OpenRead(archive.File);
            foreach (var (module, export) in archive.Manifest.Exports)
                foreach (var path in ExportPaths(export).Distinct(StringComparer.Ordinal))
                {
                    var file = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".cylib");
                    using (var input = zip.GetEntry(path)!.Open()) using (var output = File.Create(file)) input.CopyTo(output);
                    if (Hash(file) != archive.Checksums[path]) throw new InvalidDataException("Export hash mismatch.");
                    var library = CyberCompiledLibrary.Load(file);
                    if (library.Manifest.Module != module) throw new InvalidDataException($"Export {module} contains {library.Manifest.Module}.");
                    if (archive.Manifest.Compatibility?.Cylib is { } formats && !formats.Contains(library.Manifest.FormatVersion)) throw new InvalidDataException("Export CYLIB version contradicts package compatibility.");
                    if (library.HasPortableIr) _ = library.LoadPortableIr();
                    if (library.HasNativePayloads) _ = library.LoadNativePayloads();
                    File.Delete(file);
                }
        }
        finally { Directory.Delete(temp, true); }
    }
    public static void Pack(string directory, string output)
    {
        directory = Path.GetFullPath(directory); output = Path.GetFullPath(output);
        if (Path.GetRelativePath(directory, output) is var rel && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && rel != ".." && !Path.IsPathRooted(rel)) throw new InvalidDataException("Output must be outside staging directory.");
        var manifest = Read<CpmManifest>(Path.Combine(directory, "package.json")); ValidateManifest(manifest);
        var files = new List<string>();
        void Walk(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Symlinks are not allowed in staging.");
            foreach (var file in Directory.EnumerateFileSystemEntries(dir))
            {
                var attr = File.GetAttributes(file);
                if ((attr & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Symlinks are not allowed in staging.");
                if ((attr & FileAttributes.Directory) != 0) Walk(file); else files.Add(file);
            }
        }
        Walk(directory);
        if (files.Count > 8191 || files.Sum(f => new FileInfo(f).Length) > MaxExpanded || files.Any(f => new FileInfo(f).Length > MaxArchive)) throw new InvalidDataException("Staging exceeds package limits.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string tmp = output + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                foreach (var file in files.OrderBy(f => f, StringComparer.Ordinal))
                {
                    var name = SafePath(Path.GetRelativePath(directory, file).Replace('\\', '/'));
                    if (name == "checksums.json") continue;
                    using var input = File.OpenRead(file); hashes.Add(name, Hash(input)); input.Position = 0;
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal); entry.LastWriteTime = new DateTimeOffset(1980,1,1,0,0,0,TimeSpan.Zero);
                    using var target = entry.Open(); input.CopyTo(target);
                }
                var checksums = zip.CreateEntry("checksums.json"); checksums.LastWriteTime = new DateTimeOffset(1980,1,1,0,0,0,TimeSpan.Zero);
                using var s = checksums.Open(); JsonSerializer.Serialize(s, hashes, Json);
            }
            VerifyPayloads(Inspect(tmp)); File.Move(tmp, output, true);
        }
        finally { File.Delete(tmp); }
    }
}
