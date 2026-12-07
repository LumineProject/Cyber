using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cyber.Compiler.Project;

namespace Cyber.Compiler.Compilation;

/// <summary>
/// Immutable Git source adapter for Cyber dependencies. It reads one declared file at a
/// pinned commit (never executes build scripts, Git hooks or code from the repository).
/// Git credentials are provided by the user's normal Git credential/SSH configuration.
/// </summary>
internal static class CyberGitPackageResolver {
	public static void ValidateSource(string url, string revision, string file, bool allowPackage = false) {
		var isUri = Uri.TryCreate(url, UriKind.Absolute, out var uri);
		if (string.IsNullOrWhiteSpace(url) || url.StartsWith('-')
			|| !((isUri && uri!.Scheme is "https" or "ssh" or "file")
				|| IsScpLike(url) || Path.IsPathFullyQualified(url)))
			throw new InvalidDataException("Git URL must be HTTPS, SSH, file://, a full local path, or git@host:repo.");
		if (uri is not null && (uri.Scheme is "https" or "ssh")
			&& (!string.IsNullOrEmpty(uri.UserInfo) && uri.UserInfo != "git"))
			throw new InvalidDataException("Do not embed credentials in Git URLs; use Git's credential helper or SSH agent.");
		if (string.IsNullOrWhiteSpace(revision) || revision.StartsWith('-')
			|| revision.Contains("..", StringComparison.Ordinal) || revision.Contains("@{", StringComparison.Ordinal)
			|| revision.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '/' or '.' or '-')))
			throw new InvalidDataException("Git ref must be a branch, tag, HEAD, or commit hash without Git revision expressions.");
		var parts = file.Replace('\\', '/').Split('/');
		if (Path.IsPathRooted(file) || file.Contains(':')
			|| parts.Any(x => x.Length == 0 || x is "." or "..")
			|| !(file.EndsWith(".cylib", StringComparison.OrdinalIgnoreCase)
				|| file.EndsWith(".cyber", StringComparison.OrdinalIgnoreCase)
				|| (allowPackage && file.EndsWith(".cypkg", StringComparison.OrdinalIgnoreCase))))
			throw new InvalidDataException("Git 'file' must be a supported repository-relative artifact path without traversal.");
	}

	// CPM reads a prebuilt package blob without checkout, submodules, build hooks or scripts.
	public static (string Path, string Commit) FetchPackage(string url, string revision, string file, string tempRoot) {
		ValidateSource(url, revision, file, allowPackage: true);
		Directory.CreateDirectory(tempRoot);
		var repo = Path.Combine(tempRoot, "git-" + Guid.NewGuid().ToString("N"));
		var output = Path.Combine(tempRoot, Guid.NewGuid().ToString("N") + ".cypkg");
		try {
			Git(null, null, "init", "--bare", repo);
			Git(repo, null, "fetch", "--no-tags", "--no-auto-gc", "--depth=1", url, revision);
			var commit = Git(repo, null, "rev-parse", "--verify", "FETCH_HEAD^{commit}").Trim().ToLowerInvariant();
			if (commit.Length != 40 || !commit.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid Git commit.");
			if (revision.Length == 40 && revision.All(Uri.IsHexDigit) && !string.Equals(revision, commit,
				StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Git commit mismatch.");
			var objectName = commit + ":" + file;
			if (Git(repo, null, "cat-file", "-t",
				objectName).Trim() != "blob") throw new InvalidDataException("Git package must be a blob.");
			var sizeText = Git(repo, null, "cat-file", "-s", objectName).Trim();
			if (!long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0 ||
				size > Cyber.Compiler.Packages.CpmFormat.MaxArchive) throw new InvalidDataException("Git package exceeds size limit.");
			Git(repo, output, "cat-file", "blob", objectName);
			if (new FileInfo(output).Length != size) throw new InvalidDataException("Git package size mismatch.");
			return (output, commit);
		} catch { File.Delete(output);
		throw; }
		finally {
			if (Directory.Exists(repo)) Directory.Delete(repo, true);
		}
	}

	private static bool IsScpLike(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^[A-Za-z0-9_.-]+@[A-Za-z0-9_.-]+:[A-Za-z0-9_./-]+$");

	public static (string Path, string Commit) Resolve(CyberPackageReference dependency,
		CyberLockedPackage? pinned, bool offline, bool refresh) {
		var url = dependency.Git ?? throw new InvalidOperationException("Not a Git dependency.");
		var revision = dependency.GitRef ?? "HEAD";
		var file = dependency.GitFile ?? throw new InvalidDataException("Git dependency file is missing.");
		ValidateSource(url, revision, file);
		if (pinned is not null && (pinned.Source != "git" || pinned.Git != url
			|| pinned.GitRef != revision || pinned.File != file))
			throw new InvalidDataException($"Git dependency '{dependency.Module}' has changed since cyber.lock; run 'cyberc restore <project> --update'.");

		var cache = Environment.GetEnvironmentVariable("CYBER_PACKAGE_CACHE");
		cache = Path.GetFullPath(string.IsNullOrWhiteSpace(cache)
			? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cyber", "cache")
			: cache);
		var urlHash = HashText(url);
		var repo = Path.Combine(cache, "git", "repos", urlHash + ".git");
		var artifactId = HashText(dependency.Module + "\n" + file + "\n" + dependency.MinimumVersion);
		// Store the immutable artifact under a single file name rather than making
		// the commit SHA a directory. On Windows this avoids directory/file
		// collisions and keeps the on-disk path short. Existing caches remain readable.
		string Artifact(string commit) => Path.Combine(cache, "git", "artifacts", urlHash,
			commit + "-" + artifactId + ".cylib");
		string LegacyArtifact(string commit) => Path.Combine(cache, "git", "artifacts", urlHash,
			commit, artifactId + ".cylib");
		var pinnedCommit = pinned?.GitCommit;
		if (!refresh && pinnedCommit is not null) {
			if (File.Exists(Artifact(pinnedCommit)))
				return (Artifact(pinnedCommit), pinnedCommit);
			if (File.Exists(LegacyArtifact(pinnedCommit)))
				return (LegacyArtifact(pinnedCommit), pinnedCommit);
		}
		if (offline && (pinnedCommit is null || !Directory.Exists(repo) || !HasObject(repo, pinnedCommit)))
			throw new InvalidDataException($"Git dependency '{dependency.Module}' is unavailable in the offline cache. Restore it online first.");

		// The bare object database is shared per URL; packages are stored under immutable commits.
		if (!Directory.Exists(repo)) {
			Directory.CreateDirectory(Path.GetDirectoryName(repo)!);
			Git(null, null, "init", "--bare", repo);
			Git(repo, null, "remote", "add", "origin", url);
		}
		string commit;
		if (!refresh && pinnedCommit is not null && HasObject(repo, pinnedCommit))
			commit = pinnedCommit;
		else {
			Git(repo, null, "fetch", "--no-tags", "--depth=1", "origin", pinnedCommit ?? revision);
			commit = Git(repo, null, "rev-parse", "--verify", "FETCH_HEAD^{commit}").Trim();
		}
		if (!System.Text.RegularExpressions.Regex.IsMatch(commit, "^[0-9a-fA-F]{40}$"))
			throw new InvalidDataException($"Git returned an invalid commit SHA: {commit}");
		commit = commit.ToLowerInvariant();
		if (pinnedCommit is not null && !refresh && commit != pinnedCommit)
			throw new InvalidDataException($"Git repository did not resolve the locked commit '{pinnedCommit}'.");

		var outputPath = Artifact(commit);
		if (File.Exists(outputPath)) return (outputPath, commit);
		if (!refresh && File.Exists(LegacyArtifact(commit))) return (LegacyArtifact(commit), commit);
		Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
		var temp = outputPath + ".tmp-" + Guid.NewGuid().ToString("N");
		try {
			var gitFile = file.Replace('\\', '/');
			var sizeText = Git(repo, null, "cat-file", "-s", commit + ":" + gitFile).Trim();
			if (!long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
				|| size < 0 || size > 256L * 1024 * 1024)
				throw new InvalidDataException("Git dependency file exceeds the 256 MiB safety limit.");
			if (file.EndsWith(".cylib", StringComparison.OrdinalIgnoreCase))
				Git(repo, temp, "show", commit + ":" + gitFile);
			else {
				var source = temp + ".cyber";
				try {
					Git(repo, source, "show", commit + ":" + gitFile);
					CyberLibraryPacker.PackSource(dependency.Module, source, temp,
						version: dependency.MinimumVersion);
				} finally {
					if (File.Exists(source)) File.Delete(source);
				}
			}
			// Another resolver may have populated the same immutable artifact meanwhile.
			try {
				File.Move(temp, outputPath);
			}
			catch (IOException) when (File.Exists(outputPath)) { /* concurrent immutable cache writer */ }
			return (outputPath, commit);
		} finally {
			if (File.Exists(temp)) File.Delete(temp);
		}
	}

	private static string HashText(string value) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

	private static bool HasObject(string repo, string sha) {
		try {
			Git(repo, null, "cat-file", "-e", sha + "^{commit}");
			return true;
		} catch (InvalidDataException) {
			return false;
		}
	}

	private static string Git(string? repository, string? outputFile, params string[] args) {
		using var process = new Process();
		process.StartInfo.FileName = "git";
		process.StartInfo.UseShellExecute = false;
		process.StartInfo.RedirectStandardOutput = true;
		process.StartInfo.RedirectStandardError = true;
		process.StartInfo.CreateNoWindow = true;
		process.StartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
		process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
		process.StartInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
		process.StartInfo.ArgumentList.Add("-c");
		process.StartInfo.ArgumentList.Add("protocol.ext.allow=never");
		if (repository is not null) process.StartInfo.ArgumentList.Add("--git-dir=" + repository);
		foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
		try {
			if (!process.Start()) throw new InvalidDataException("Could not start Git.");
		} catch (System.ComponentModel.Win32Exception ex) {
			throw new InvalidDataException("Git executable not found; install Git and add it to PATH.", ex);
		}
		using Stream output = outputFile is null ? new MemoryStream() : File.Create(outputFile);
		var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(output);
		var stderrTask = process.StandardError.ReadToEndAsync();
		if (!process.WaitForExit(120_000)) {
			process.Kill(entireProcessTree: true);
			throw new InvalidDataException("Git operation exceeded its 120-second timeout.");
		}
		stdoutTask.GetAwaiter().GetResult();
		var stderr = stderrTask.GetAwaiter().GetResult();
		if (process.ExitCode != 0)
			throw new InvalidDataException($"Git {args[0]} failed (exit {process.ExitCode}): {stderr.Trim()}");
		return output is MemoryStream memory ? Encoding.UTF8.GetString(memory.ToArray()) : string.Empty;
	}
}
