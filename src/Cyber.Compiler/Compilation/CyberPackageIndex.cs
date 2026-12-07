using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Compilation;

internal sealed record CyberPackageMetadata(string Path, string? Module, Version? Version, string? Error, long Length,
	long LastWriteTicks);

internal static class CyberPackageIndex {
	private static readonly ConcurrentDictionary<string, CyberPackageMetadata> Cache = new(CyberPath.Comparer);

	public static CyberPackageMetadata Read(string path) {
		var full = CyberPath.Normalize(path);
		var info = new FileInfo(full);
		if (Cache.TryGetValue(full, out var cached) && cached.Length == info.Length &&
			cached.LastWriteTicks == info.LastWriteTimeUtc.Ticks)
			return cached;
		CyberPackageMetadata metadata;
		try {
			var library = CyberCompiledLibrary.Load(full);
			metadata = Version.TryParse(library.Manifest.Version, out var version)
				? new CyberPackageMetadata(full, library.Manifest.Module, version, null, info.Length,
					info.LastWriteTimeUtc.Ticks)
				: new CyberPackageMetadata(full, library.Manifest.Module, null,
					$"Invalid package version '{library.Manifest.Version}'.", info.Length,
					info.LastWriteTimeUtc.Ticks);
		} catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
			metadata = new CyberPackageMetadata(full, null, null, ex.Message, info.Length, info.LastWriteTimeUtc.Ticks);
		}
		Cache[full] = metadata;
		return metadata;
	}
}

internal sealed record CyberLockedPackage(
	string Module, string Version, string Sha256,
	string Source = "registry", string? Git = null, string? GitRef = null,
	string? GitCommit = null, string? File = null);

internal sealed class CyberPackageLock {
	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
	private readonly string _path;
	private readonly Dictionary<string, CyberLockedPackage> _packages;

	private CyberPackageLock(string path, Dictionary<string, CyberLockedPackage> packages, bool exists) {
		_path = path;
		_packages = packages;
		Exists = exists;
	}

	public bool Exists { get; }
	public IReadOnlyDictionary<string, CyberLockedPackage> Packages => _packages;
	public bool TryGet(string module, out CyberLockedPackage package) => _packages.TryGetValue(module, out package!);

	public static CyberPackageLock Load(string projectDirectory) {
		var path = Path.Combine(projectDirectory, "cyber.lock");
		var packages = new Dictionary<string, CyberLockedPackage>(StringComparer.Ordinal);
		if (!File.Exists(path)) return new CyberPackageLock(path, packages, false);
		try {
			using var document = JsonDocument.Parse(File.ReadAllText(path));
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object ||
				!root.TryGetProperty("packages", out var array) || array.ValueKind != JsonValueKind.Array)
				throw new InvalidDataException("cyber.lock must contain a packages array.");
			if (!root.TryGetProperty("formatVersion", out var format)
				|| format.ValueKind != JsonValueKind.Number || format.GetInt32() != 1)
				throw new InvalidDataException("Unsupported cyber.lock formatVersion (expected 1).");
			if (!root.TryGetProperty("kind", out var kind) || kind.GetString() != "module-lock")
				throw new InvalidDataException("Expected a module-lock v1; restore dependencies to recreate the lock.");
			foreach (var item in array.EnumerateArray()) {
				string? Read(string name) => item.TryGetProperty(name, out var entry) &&
					entry.ValueKind == JsonValueKind.String
					? entry.GetString() : null;
				var module = Read("module");
				var version = Read("version");
				var sha = Read("sha256");
				var source = Read("source") ?? "registry";
				var git = Read("git");
				var gitRef = Read("ref");
				var gitCommit = Read("commit");
				var file = Read("file");
				if (string.IsNullOrWhiteSpace(module) || !Version.TryParse(version, out _) ||
					sha is null || sha.Length != 64 || !sha.All(Uri.IsHexDigit) ||
					source is not ("registry" or "path" or "git"))
					throw new InvalidDataException("cyber.lock has an invalid module/version/SHA-256/source entry.");
				if (source == "git" && (string.IsNullOrWhiteSpace(git) ||
					string.IsNullOrWhiteSpace(gitRef) || string.IsNullOrWhiteSpace(file)
					|| gitCommit is null || gitCommit.Length != 40 || !gitCommit.All(Uri.IsHexDigit)))
					throw new InvalidDataException($"cyber.lock Git entry '{module}' requires git/ref/file/40-character commit.");
				var package = new CyberLockedPackage(module, version!, sha.ToLowerInvariant(),
					source, git, gitRef, gitCommit?.ToLowerInvariant(), file);
				if (!packages.TryAdd(module, package))
					throw new InvalidDataException($"cyber.lock contains duplicate module '{module}'.");
			}
			return new CyberPackageLock(path, packages, true);
		} catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
			or KeyNotFoundException or FormatException) {
			throw new InvalidDataException($"Invalid package lock file '{path}': {ex.Message}", ex);
		}
	}

	public static string HashPackage(string path) {
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
	}

	public void Write(IReadOnlyDictionary<string, CyberLockedPackage> resolved) {
		var payload = new {
			formatVersion = 1,
			kind = "module-lock",
			packages = resolved.Values.OrderBy(p => p.Module, StringComparer.Ordinal)
				.Select(p => new Dictionary<string, string>(StringComparer.Ordinal) {
					["module"] = p.Module, ["version"] = p.Version, ["sha256"] = p.Sha256,
					["source"] = p.Source
				}.WithOptional(p))
				.ToArray()
		};
		var content = JsonSerializer.Serialize(payload, JsonOptions) + Environment.NewLine;
		if (File.Exists(_path) && string.Equals(File.ReadAllText(_path), content, StringComparison.Ordinal)) return;
		var temp = _path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
		try {
			File.WriteAllText(temp, content);
			File.Move(temp, _path, overwrite: true);
		} finally {
			if (File.Exists(temp)) File.Delete(temp);
		}
	}
}

internal static class CyberLockSerializationExtensions {
	public static Dictionary<string, string> WithOptional(this Dictionary<string, string> data,
		CyberLockedPackage package) {
		if (package.Git is not null) data["git"] = package.Git;
		if (package.GitRef is not null) data["ref"] = package.GitRef;
		if (package.GitCommit is not null) data["commit"] = package.GitCommit;
		if (package.File is not null) data["file"] = package.File;
		return data;
	}
}
