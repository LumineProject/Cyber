using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Cyber.Build;

/// <summary>
/// Uses the pinned Gradle 8.9 wrapper and selects a compatible JDK, rather than
/// assuming Android Studio's bundled JBR can run an older Gradle distribution.
/// Both the wrapper process AND its daemon receive the selected JAVA_HOME.
/// </summary>
internal static class GradleBootstrap {
	private const string GradleVersion = "8.9";
	private const int MinimumJavaMajor = 17; // Android Gradle Plugin 8.7.3 requires Java 17+
	private const int MaximumJavaMajor = 22; // Gradle 8.9 can run on Java 17..22
	private const string WrapperJarUrl = "https://raw.githubusercontent.com/gradle/gradle/v8.9.0/gradle/wrapper/gradle-wrapper.jar";
	private const string WrapperJarSha256 = "498495120a03b9a6ab5d155f5de3c8f0d986a449153702fb80fc80e134484f17";
	private const string DistributionSha256 = "d725d707bfabd4dfdc958c624003b3c80accc03f7037b5122c4b1d0ef15cecab";

	internal sealed record JavaRuntime(string Executable, string Home, int Major);

	internal sealed record Command(string Executable, string[] Prefix, string JavaHome) {
		internal void Run(string task, string projectDir)
			=> Exec.Run(Executable, [.. Prefix, "--no-daemon", "--console=plain", task], projectDir,
				new Dictionary<string, string> { ["JAVA_HOME"] = JavaHome },
				stage: "Packaging Android (Gradle " + task + ")");
	}

	internal static Command Resolve(string gradleRoot, string? explicitGradle, string? explicitJavaHome = null,
		int? requiredJavaMajor = null) {
		var java = ResolveJava(explicitJavaHome, requiredJavaMajor);
		if (!string.IsNullOrWhiteSpace(explicitGradle)) {
			var file = ResolveExecutable(explicitGradle)
				?? throw new BuildError("--gradle executable not found: " + explicitGradle);
			Console.WriteLine(Exec.Verbose ? $"[Cyber] Java: {java.Executable} (JDK {java.Major})" : $"[Cyber] Using JDK {java.Major}");
			return FromGradle(file, java.Home);
		}

		var wrapperDir = Path.Combine(gradleRoot, "gradle", "wrapper");
		var jar = Path.Combine(wrapperDir, "gradle-wrapper.jar");
		Directory.CreateDirectory(wrapperDir);
		WriteWrapperFiles(gradleRoot, wrapperDir);
		if (!File.Exists(jar) || !Verify(jar, WrapperJarSha256)) {
			Console.WriteLine("[Cyber] Setting up Gradle Wrapper " + GradleVersion + " (first build only)...");
			try {
				FetchVerifiedWrapper(jar);
			} catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
											 or TaskCanceledException) {
				var global = FindGlobalGradle();
				if (global is not null) {
					Console.WriteLine("[Cyber] Wrapper unavailable; using installed Gradle: " + global);
					return FromGradle(global, java.Home);
				}
				throw new BuildError("Unable to obtain the verified Gradle Wrapper: " + ex.Message +
					". Internet access to raw.githubusercontent.com and services.gradle.org is needed for the first build. " +
					"Alternatively install Gradle 8.9 and pass --gradle <path-to-gradle.bat>.");
			}
		}
		Console.WriteLine(Exec.Verbose ? $"[Cyber] Java: {java.Executable} (JDK {java.Major})" : $"[Cyber] Using JDK {java.Major}");
		if (Exec.Verbose) Console.WriteLine("[Cyber] Gradle: Wrapper " + GradleVersion + " (cached under GRADLE_USER_HOME)");
		return new Command(java.Executable,
			["-Dorg.gradle.appname=gradlew", "-cp", jar, "org.gradle.wrapper.GradleWrapperMain"], java.Home);
	}

	internal static string? FindJava() => FindCompatibleJava(null, null, out _)?.Executable;

	internal static string JavaDiagnostic(string? explicitJavaHome = null, int? requiredJavaMajor = null) {
		var java = FindCompatibleJava(explicitJavaHome, requiredJavaMajor, out var rejected);
		if (java is not null) return $"{java.Executable} (JDK {java.Major}; supported by Gradle {GradleVersion})";
		return (requiredJavaMajor is int desired ? $"JDK {desired} not found or incompatible" :
			"no compatible JDK (requires 17-22, prefer 17 or 21)") +
			(rejected.Count == 0 ? "" : "; detected: " + string.Join("; ", rejected.Take(4)));
	}

	private static JavaRuntime ResolveJava(string? explicitJavaHome, int? requiredJavaMajor) {
		var java = FindCompatibleJava(explicitJavaHome, requiredJavaMajor, out var rejected);
		if (java is not null) return java;
		var expectedText = requiredJavaMajor is int expected ? $"JDK {expected}" : "a JDK in the range 17-22";
		var incompatibleStudio = rejected.Any(item => item.Contains("Java 25", StringComparison.OrdinalIgnoreCase));
		throw new BuildError($"Could not find {expectedText} for Gradle {GradleVersion}. " +
			(incompatibleStudio ? "Android Studio's bundled Java 25 is incompatible. " : "") +
			"Install a compatible JDK, e.g.: winget install --id EclipseAdoptium.Temurin.17.JDK --exact. " +
			"Then run BUILD-MOBILE.cmd doctor <project.cyberproj> or set mobile.java.home in the project. " +
			"The full Java detection report is available from doctor.");
	}

	private static JavaRuntime? FindCompatibleJava(string? explicitJavaHome, int? requiredJavaMajor,
		out List<string> rejected) {
		rejected = [];
		var requested = !string.IsNullOrWhiteSpace(explicitJavaHome)
			? explicitJavaHome : Environment.GetEnvironmentVariable("CYBER_JAVA_HOME");
		if (!string.IsNullOrWhiteSpace(requested)) {
			var explicitJava = Path.Combine(requested, "bin", ExecutableName("java"));
			var selection = ProbeJava(explicitJava, rejected);
			// Explicit overrides are strict, even when another matching JDK exists.
			if (selection is not null && requiredJavaMajor is int required && selection.Major != required) {
				rejected.Add($"{explicitJava} (JDK {selection.Major}; project requires JDK {required})");
				return null;
			}
			return selection;
		}

		var candidates = new List<JavaRuntime>();
		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var javaPath in JavaCandidates()) {
			if (!visited.Add(javaPath) || !File.Exists(javaPath)) continue;
			var selection = ProbeJava(javaPath, rejected);
			if (selection is null) continue;
			if (requiredJavaMajor is int required && selection.Major != required) {
				rejected.Add($"{javaPath} (JDK {selection.Major}; requested JDK {required})");
				continue;
			}
			candidates.Add(selection);
		}
		// Prefer LTS JDKs while keeping JAVA_HOME as the user's first preference
		// when it already points to a compatible version.
		if (candidates.Count == 0) return null;
		var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
		var selectedByUser = candidates.FirstOrDefault(c =>
			!string.IsNullOrWhiteSpace(javaHome) &&
			Path.GetFullPath(javaHome).TrimEnd(Path.DirectorySeparatorChar)
				.Equals(c.Home.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
		return selectedByUser ?? candidates.OrderBy(c => c.Major == 17 ? 0 : c.Major == 21 ? 1 : 2).First();
	}

	private static JavaRuntime? ProbeJava(string path, List<string> rejected) {
		if (!File.Exists(path)) {
			rejected.Add(path + " (not found)");
			return null;
		}
		var home = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ".."));
		// Running Gradle/AGP requires a JDK, not a minimal JRE.
		if (!File.Exists(Path.Combine(home, "bin", ExecutableName("javac")))) {
			rejected.Add(path + " (JRE only; javac missing)");
			return null;
		}
		try {
			var info = new ProcessStartInfo(path) {
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				UseShellExecute = false,
				CreateNoWindow = true
			};
			info.ArgumentList.Add("-version");
			using var process = Process.Start(info);
			if (process is null) return null;
			if (!process.WaitForExit(5000)) {
				process.Kill(entireProcessTree: true);
				rejected.Add(path + " (version check timed out)");
				return null;
			}
			var output = process.StandardError.ReadToEnd() + "\n" + process.StandardOutput.ReadToEnd();
			if (process.ExitCode != 0) {
				rejected.Add(path + " (java -version failed)");
				return null;
			}
			var match = Regex.Match(output,
                """(?:openjdk|java)\s+(?:version\s+)?["']?(?<major>\d+)(?:[."'\s-]|$)""",
				RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
			if (!match.Success || !int.TryParse(match.Groups["major"].Value, out var major)) {
				rejected.Add(path + " (cannot detect JDK version)");
				return null;
			}
			if (major < MinimumJavaMajor || major > MaximumJavaMajor) {
				rejected.Add($"{path} (Java {major})");
				return null;
			}
			return new JavaRuntime(path, home, major);
		} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) {
			rejected.Add(path + " (" + ex.Message + ")");
			return null;
		}
	}

	private static IEnumerable<string> JavaCandidates() {
		var home = Environment.GetEnvironmentVariable("JAVA_HOME");
		if (!string.IsNullOrWhiteSpace(home)) yield return Path.Combine(home, "bin", ExecutableName("java"));
		if (OperatingSystem.IsWindows()) {
			var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
			var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
			var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			foreach (var root in new[] { programFiles, x86 }) {
				foreach (var vendor in new[] { "Eclipse Adoptium", "Java", "Microsoft", "Amazon Corretto", "Zulu",
					"BellSoft" })
					foreach (var path in JdksIn(Path.Combine(root, vendor))) yield return path;
				yield return Path.Combine(root, "Android", "Android Studio", "jbr", "bin", "java.exe");
				yield return Path.Combine(root, "Android Studio", "jbr", "bin", "java.exe");
			}
			foreach (var path in JdksIn(Path.Combine(local, "Programs", "Eclipse Adoptium"))) yield return path;
			yield return Path.Combine(local, "Programs", "Android Studio", "jbr", "bin", "java.exe");
		} else if (OperatingSystem.IsMacOS()) {
			foreach (var path in JdksIn("/Library/Java/JavaVirtualMachines",
				"Contents/Home/bin/java")) yield return path;
			yield return "/opt/homebrew/opt/openjdk@17/bin/java";
			yield return "/opt/homebrew/opt/openjdk@21/bin/java";
			yield return "/usr/local/opt/openjdk@17/bin/java";
			yield return "/Applications/Android Studio.app/Contents/jbr/Contents/Home/bin/java";
		} else {
			foreach (var path in JdksIn("/usr/lib/jvm")) yield return path;
			yield return "/opt/android-studio/jbr/bin/java";
		}
		var onPath = Program.FindOnPath(ExecutableName("java"));
		if (onPath is not null) yield return onPath;
	}

	private static IEnumerable<string> JdksIn(string directory, string relativeJava = "bin/java") {
		if (!Directory.Exists(directory)) yield break;
		foreach (var child in Directory.GetDirectories(directory))
			yield return Path.Combine(child, relativeJava.Replace('/', Path.DirectorySeparatorChar));
	}

	private static string ExecutableName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

	private static string? FindGlobalGradle()
		=> Program.FindOnPath(OperatingSystem.IsWindows() ? "gradle.bat" : "gradle");

	private static string? ResolveExecutable(string path) {
		if (File.Exists(path)) return Path.GetFullPath(path);
		return Program.FindOnPath(path);
	}

	private static Command FromGradle(string file, string javaHome) {
		if (OperatingSystem.IsWindows() && (file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
										   || file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)))
			return new Command(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
				["/d", "/c", file], javaHome);
		return new Command(file, [], javaHome);
	}

	private static void WriteWrapperFiles(string root, string dir) {
		File.WriteAllText(Path.Combine(dir, "gradle-wrapper.properties"),
			"distributionUrl=https\\://services.gradle.org/distributions/gradle-8.9-bin.zip\n" +
			"distributionSha256Sum=" + DistributionSha256 + "\n" +
			"networkTimeout=120000\n" +
			"validateDistributionUrl=true\n");

		var bat = Path.Combine(root, "gradlew.bat");
        File.WriteAllText(bat, """
            @echo off
            setlocal
            set "APP_HOME=%~dp0"
            if defined CYBER_JAVA_HOME set "JAVA_HOME=%CYBER_JAVA_HOME%"
            if defined JAVA_HOME (
              set "JAVA_EXE=%JAVA_HOME%\bin\java.exe"
            ) else (
              set "JAVA_EXE=java.exe"
            )
            "%JAVA_EXE%" -Dorg.gradle.appname=gradlew -cp "%APP_HOME%gradle\wrapper\gradle-wrapper.jar" org.gradle.wrapper.GradleWrapperMain %*
            exit /b %ERRORLEVEL%
            """.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n");
		var shell = Path.Combine(root, "gradlew");
        File.WriteAllText(shell, """
            #!/bin/sh
            APP_HOME=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
            if [ -n "$CYBER_JAVA_HOME" ]; then
              JAVA_HOME=$CYBER_JAVA_HOME
            fi
            if [ -n "$JAVA_HOME" ]; then
              JAVA="$JAVA_HOME/bin/java"
            else
              JAVA=java
            fi
            exec "$JAVA" -Dorg.gradle.appname=gradlew -cp "$APP_HOME/gradle/wrapper/gradle-wrapper.jar" org.gradle.wrapper.GradleWrapperMain "$@"
            """ + "\n");
		if (!OperatingSystem.IsWindows())
			File.SetUnixFileMode(shell, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
				| UnixFileMode.GroupRead | UnixFileMode.GroupExecute
				| UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
	}

	private static bool Verify(string path, string checksum) {
		using var stream = File.OpenRead(path);
		var hex = Convert.ToHexString(SHA256.HashData(stream));
		return hex.Equals(checksum, StringComparison.OrdinalIgnoreCase);
	}

	private static void FetchVerifiedWrapper(string destination) {
		var tmp = destination + ".download";
		try {
			using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
			using var reply = client.GetAsync(WrapperJarUrl,
				HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
			reply.EnsureSuccessStatusCode();
			if (reply.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
				throw new BuildError("Gradle Wrapper download was redirected to an insecure URL.");
			using (var dst = File.Create(tmp))
				reply.Content.CopyToAsync(dst).GetAwaiter().GetResult();
			if (!Verify(tmp, WrapperJarSha256))
				throw new BuildError("Gradle Wrapper SHA-256 mismatch. Refusing to execute downloaded JAR.");
			File.Move(tmp, destination, true);
		} finally {
			if (File.Exists(tmp)) File.Delete(tmp);
		}
	}
}
