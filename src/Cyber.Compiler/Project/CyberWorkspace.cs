using System.Text.Json;
using System.Text.RegularExpressions;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Project;

/// <summary>
/// A logical reference to another Cyber project. References are resolved by project name
/// through the nearest Cyber workspace, so consumer projects do not encode machine-specific
/// relative/absolute paths.
/// </summary>
public sealed record CyberProjectReference(string Name, string ProjectPath, bool Optional = false);

public sealed record CyberWorkspace(string FilePath, string Name, IReadOnlyList<string> Roots,
	IReadOnlyDictionary<string, string> Projects) {
	public string Directory => Path.GetDirectoryName(FilePath)!;
}

/// <summary>
/// Workspace/project resolver. A workspace is a small JSON file named cyber.workspace.json
/// (cyberworkspace.json and .cyberworkspace are also accepted). It indexes .cyberproj files
/// below configured roots and lets cyberc address projects by their logical project name.
/// </summary>
public static class CyberWorkspaceResolver {
	private static readonly string[] WorkspaceFileNames = ["cyber.workspace.json", "cyberworkspace.json",
		".cyberworkspace"];
	private static readonly HashSet<string> IgnoredDirectories = new(CyberPath.Comparer) {
		".git", ".vs", ".vscode", "bin", "obj", "node_modules", "packages", ".idea"
	};

	public static string ResolveProjectPath(string projectOrName, string? baseDirectory = null) {
		if (string.IsNullOrWhiteSpace(projectOrName))
			throw new ArgumentException("Project path/name cannot be empty.", nameof(projectOrName));

		baseDirectory = Path.GetFullPath(baseDirectory ?? Environment.CurrentDirectory);
		var candidate = projectOrName.Trim();

		// Explicit paths keep working, but paths are not required for normal workspace use.
		if (LooksLikePath(candidate)) {
			var full = Path.IsPathRooted(candidate)
				? Path.GetFullPath(candidate)
				: Path.GetFullPath(Path.Combine(baseDirectory, candidate));
			if (!File.Exists(full))
				throw new FileNotFoundException($"Cyber project not found: {full}", full);
			if (!string.Equals(Path.GetExtension(full), ".cyberproj", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException("Cyber project files must use the .cyberproj extension.");
			return full;
		}

		var direct = Path.GetFullPath(Path.Combine(baseDirectory, candidate));
		if (File.Exists(direct) && string.Equals(Path.GetExtension(direct), ".cyberproj",
			StringComparison.OrdinalIgnoreCase))
			return direct;
		var withExtension = direct + ".cyberproj";
		if (File.Exists(withExtension)) return withExtension;

		var workspace = FindWorkspace(baseDirectory)
			?? throw new FileNotFoundException(
				$"Cyber project '{candidate}' was not found by name. Create cyber.workspace.json (or pass an explicit .cyberproj path) so project names can be resolved without relative paths.");
		if (workspace.Projects.TryGetValue(candidate, out var resolved))
			return resolved;

		throw new FileNotFoundException(
			$"Cyber workspace '{workspace.Name}' has no project named '{candidate}'. Available projects: {string.Join(", ", workspace.Projects.Keys.OrderBy(x => x, StringComparer.Ordinal))}.");
	}

	public static CyberWorkspace? FindWorkspace(string startDirectory) {
		var configured = Environment.GetEnvironmentVariable("CYBER_WORKSPACE");
		if (!string.IsNullOrWhiteSpace(configured)) {
			var configuredPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
			if (Directory.Exists(configuredPath)) {
				var file = WorkspaceFileNames.Select(name => Path.Combine(configuredPath, name)).FirstOrDefault(File.Exists);
				if (file is not null) return Load(file);
			}
			else if (File.Exists(configuredPath)) {
				return Load(configuredPath);
			}
		}

		var directory = new DirectoryInfo(Path.GetFullPath(startDirectory));
		while (directory is not null) {
			foreach (var name in WorkspaceFileNames) {
				var file = Path.Combine(directory.FullName, name);
				if (File.Exists(file)) return Load(file);
			}
			directory = directory.Parent;
		}
		return null;
	}

	public static CyberWorkspace Load(string workspacePath) {
		var full = Path.GetFullPath(workspacePath);
		using var stream = File.OpenRead(full);
		using var document = JsonDocument.Parse(stream, new JsonDocumentOptions {
			AllowTrailingCommas = true,
			CommentHandling = JsonCommentHandling.Skip
		});
		if (document.RootElement.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException("Cyber workspace root must be a JSON object.");

		var root = document.RootElement;
		var allowedProperties = new HashSet<string>(["schemaVersion", "name", "roots", "projects"], StringComparer.Ordinal);
		foreach (var property in root.EnumerateObject())
			if (!allowedProperties.Contains(property.Name))
				throw new InvalidDataException($"Unknown workspace property '{property.Name}'.");
		if (root.TryGetProperty("schemaVersion", out var schemaVersion) &&
			(schemaVersion.ValueKind != JsonValueKind.Number || !schemaVersion.TryGetInt32(out var version) || version != 1))
			throw new InvalidDataException("workspace.schemaVersion must be 1.");
		var directory = Path.GetDirectoryName(full)!;
		var name = root.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
			? nameElement.GetString()?.Trim()
			: null;
		if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(directory);

		var roots = new List<string>();
		if (root.TryGetProperty("roots", out var rootsElement)) {
			if (rootsElement.ValueKind != JsonValueKind.Array)
				throw new InvalidDataException("workspace.roots must be an array of directory paths.");
			foreach (var item in rootsElement.EnumerateArray()) {
				if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
					throw new InvalidDataException("workspace.roots items must be non-empty strings.");
				roots.Add(ResolveWorkspaceDirectory(directory, item.GetString()!));
			}
		}
		if (roots.Count == 0) roots.Add(directory);

		var projectFiles = new HashSet<string>(CyberPath.Comparer);
		if (root.TryGetProperty("projects", out var projectsElement)) {
			if (projectsElement.ValueKind != JsonValueKind.Array)
				throw new InvalidDataException("workspace.projects must be an array of .cyberproj paths.");
			foreach (var item in projectsElement.EnumerateArray()) {
				if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
					throw new InvalidDataException("workspace.projects items must be non-empty strings.");
				var project = Path.GetFullPath(Path.Combine(directory, item.GetString()!));
				if (!File.Exists(project) || !string.Equals(Path.GetExtension(project), ".cyberproj", StringComparison.OrdinalIgnoreCase))
					throw new FileNotFoundException($"Workspace project not found: {project}", project);
				projectFiles.Add(project);
			}
		}

		foreach (var scanRoot in roots)
			DiscoverProjects(scanRoot, projectFiles);

		var projects = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var projectFile in projectFiles.OrderBy(path => path, CyberPath.Comparer)) {
			var projectName = ReadProjectName(projectFile);
			if (!projects.TryAdd(projectName, projectFile))
				throw new InvalidDataException($"Workspace contains multiple .cyberproj files named '{projectName}': '{projects[projectName]}' and '{projectFile}'. Project names must be unique inside a workspace.");
		}

		return new CyberWorkspace(full, name!, roots, projects);
	}

	public static IReadOnlyList<string> ExpandAdditionalFiles(string projectDirectory, IReadOnlyList<string> patterns) {
		var result = new HashSet<string>(CyberPath.Comparer);
		foreach (var rawPattern in patterns) {
			if (string.IsNullOrWhiteSpace(rawPattern)) continue;
			var pattern = rawPattern.Trim().Replace('\\', '/');
			if (Path.IsPathRooted(pattern))
				throw new InvalidDataException("additionalFiles entries must be relative to the .cyberproj directory.");
			if (pattern.Split('/').Any(segment => segment == ".."))
				throw new InvalidDataException("additionalFiles entries cannot escape the project directory.");

			if (!pattern.Contains('*') && !pattern.Contains('?')) {
				var full = Path.GetFullPath(Path.Combine(projectDirectory, pattern));
				EnsureInside(projectDirectory, full, "additional file");
				if (!File.Exists(full)) throw new FileNotFoundException($"Additional file not found: {full}", full);
				result.Add(full);
				continue;
			}

			var regex = GlobToRegex(pattern);
			foreach (var file in EnumerateFiles(projectDirectory)) {
				var relative = Path.GetRelativePath(projectDirectory, file).Replace('\\', '/');
				if (regex.IsMatch(relative)) result.Add(Path.GetFullPath(file));
			}
		}
		return result.OrderBy(path => path, CyberPath.Comparer).ToArray();
	}

	private static bool LooksLikePath(string value) =>
		value.EndsWith(".cyberproj", StringComparison.OrdinalIgnoreCase)
		|| value.Contains(Path.DirectorySeparatorChar)
		|| value.Contains(Path.AltDirectorySeparatorChar)
		|| value.StartsWith('.');

	private static string ResolveWorkspaceDirectory(string workspaceDirectory, string raw) {
		if (Path.IsPathRooted(raw))
			throw new InvalidDataException("workspace.roots entries must be relative to the workspace file.");
		var full = Path.GetFullPath(Path.Combine(workspaceDirectory, raw));
		if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Workspace root not found: {full}");
		return full;
	}

	private static void DiscoverProjects(string directory, HashSet<string> result) {
		foreach (var file in EnumerateTreeFiles(directory, "*.cyberproj"))
			result.Add(Path.GetFullPath(file));
	}

	private static IEnumerable<string> EnumerateFiles(string directory) => EnumerateTreeFiles(directory, "*");

	private static IEnumerable<string> EnumerateTreeFiles(string directory, string pattern) {
		var pending = new Stack<string>();
		pending.Push(Path.GetFullPath(directory));
		var options = new EnumerationOptions { IgnoreInaccessible = true, ReturnSpecialDirectories = false, RecurseSubdirectories = false };
		while (pending.Count != 0) {
			var current = pending.Pop();
			IEnumerable<string> files;
			IEnumerable<string> directories;
			try {
				files = Directory.EnumerateFiles(current, pattern, options).ToArray();
				directories = Directory.EnumerateDirectories(current, "*", options).ToArray();
			}
			catch (IOException) { continue; }
			catch (UnauthorizedAccessException) { continue; }
			foreach (var file in files) yield return file;
			foreach (var child in directories.OrderByDescending(path => path, CyberPath.Comparer)) {
				if (IgnoredDirectories.Contains(Path.GetFileName(child))) continue;
				try {
					if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
				}
				catch (IOException) { continue; }
				catch (UnauthorizedAccessException) { continue; }
				pending.Push(child);
			}
		}
	}

	private static string ReadProjectName(string projectFile) {
		using var stream = File.OpenRead(projectFile);
		using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
		var root = document.RootElement;
		if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
			return name.GetString()!.Trim();
		return Path.GetFileNameWithoutExtension(projectFile);
	}

	private static Regex GlobToRegex(string glob) {
		var pattern = "^";
		for (var i = 0; i < glob.Length; i++) {
			var ch = glob[i];
			if (ch == '*') {
				var doubleStar = i + 1 < glob.Length && glob[i + 1] == '*';
				if (doubleStar) {
					// **/ matches zero or more complete directory segments, while a bare
					// ** remains an unrestricted recursive wildcard. This makes
					// schema/**/*.json include both schema/a.json and schema/x/a.json.
					var followedBySlash = i + 2 < glob.Length && glob[i + 2] == '/';
					pattern += followedBySlash ? "(?:.*/)?" : ".*";
					i += followedBySlash ? 2 : 1;
				}
				else pattern += "[^/]*";
			}
			else if (ch == '?') pattern += "[^/]";
			else pattern += Regex.Escape(ch.ToString());
		}
		return new Regex(pattern + "$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None));
	}

	private static void EnsureInside(string root, string path, string noun) {
		if (!CyberPath.IsInside(root, path))
			throw new InvalidDataException($"{noun} cannot escape the project directory.");
	}
}

public static class CyberProjectGraph {
	public static IReadOnlyList<CyberProject> ReferenceClosure(CyberProject root) {
		var result = new List<CyberProject>();
		var visited = new HashSet<string>(CyberPath.Comparer) { Path.GetFullPath(root.ProjectFile) };
		var active = new Stack<string>();
		active.Push(Path.GetFullPath(root.ProjectFile));

		void Visit(CyberProject owner) {
			foreach (var reference in owner.ProjectReferences) {
				var path = Path.GetFullPath(reference.ProjectPath);
				if (active.Contains(path, CyberPath.Comparer)) {
					var chain = active.Reverse().Append(path).Select(Path.GetFileNameWithoutExtension);
					throw new InvalidDataException("Cyber project reference cycle: " + string.Join(" -> ", chain));
				}
				if (visited.Contains(path)) continue;
				if (!File.Exists(path)) {
					if (reference.Optional) continue;
					throw new FileNotFoundException($"Referenced Cyber project '{reference.Name}' not found: {path}", path);
				}
				var project = CyberProjectLoader.Load(path);
				if (project.OutputType != CyberOutputType.Library)
					throw new InvalidDataException($"Project reference '{owner.Name}' -> '{project.Name}' requires the referenced project to use outputType='library'.");
				if (!string.Equals(reference.Name, project.Name, StringComparison.Ordinal))
					throw new InvalidDataException($"Project reference name '{reference.Name}' resolved to project '{project.Name}'.");

				active.Push(path);
				Visit(project);
				active.Pop();
				visited.Add(path);
				result.Add(project);
			}
		}

		Visit(root);
		return result;
	}
}
