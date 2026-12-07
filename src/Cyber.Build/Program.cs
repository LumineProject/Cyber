using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Cyber.Build;

internal static class Program {
	// Printed by doctor/build to identify the actual binary being executed.
	// A stale cyber.dll cannot silently masquerade as a newly applied source patch.
	internal static string BuildId { get; } =
		typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
			.OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
		?? typeof(Program).Assembly.GetName().Version!.ToString(3);

	private static int Main(string[] args) {
		try {
			if (args.Length == 0 || args[0] is "-h" or "--help" or "help") {
				Help();
				return 0;
			}
			var command = args[0];
			if (command == "--build-id") {
				Console.WriteLine(BuildId);
				return 0;
			}
			if (command is "version" or "--version") {
				Console.WriteLine("Cyber.Build " + BuildId);
				return 0;
			}
			if (CompilerGateway.IsIdeCommand(command))
				return CompilerGateway.Forward(command, args.Skip(1).ToArray(),
					projectOptional: command is "ide-builtins" or "ide-capabilities" or "library-view" or "workspace-list");
			if (command == "cpm" || (command == "package" && !args.Contains("--target", StringComparer.Ordinal)))
				return CompilerGateway.Forward("package", args.Skip(1).ToArray(), projectOptional: true);
			if (command == "new") return DeveloperCommands.New(args.Skip(1).ToArray());
			if (command == "run") return DeveloperCommands.Run(args.Skip(1).ToArray());
			if (command == "check") return DeveloperCommands.Check(args.Skip(1).ToArray());
			if (command == "test") return DeveloperCommands.Test(args.Skip(1).ToArray());
			if (command == "restore") return DeveloperCommands.Restore(args.Skip(1).ToArray());
			if (command == "doctor") {
				if (args.Length > 2) throw new BuildError("Usage: cyber doctor [project.cyberproj]");
				return Doctor(args.Length == 2 ? args[1] : null);
			}
			if (command is not ("build" or "package")) throw new BuildError($"Unknown command: {command}");
			// An ordinary `cyber build` is the profile-aware compiler build, just
			// like dotnet build. Explicit --target keeps the platform packager.
			if (command == "build" && !args.Contains("--target", StringComparer.Ordinal))
				return CompilerGateway.Forward("build", args.Skip(1).ToArray());
			if (args.Length < 2) throw new BuildError("Project .cyberproj path is required.");
			var options = Options.Parse(args.Skip(2).ToArray());
			Exec.Verbose = options.Verbose;
			if (options.Target is "windows-x64" or "linux-x64") {
				Desktop.Build(args[1], options);
				return 0;
			}
			var settings = MobileSettings.Load(args[1]);
			Console.WriteLine("[Cyber] CLI: " + BuildId);
			if (options.Target == "android-arm64")
				Android.Build(settings, options);
			else if (options.Target is "ios-arm64" or "ios-simulator-arm64")
				Ios.Build(settings, options);
			else
				throw new BuildError("Use --target android-arm64, ios-arm64, or ios-simulator-arm64.");
			return 0;
		} catch (Exception ex) when (ex is BuildError or IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception) {
			Console.Error.WriteLine("error: " + ex.Message);
			return 1;
		}
	}

	private static void Help() {
        Console.WriteLine("""
            Cyber platform build tool (separate from cyberc)
              cyber build [MyGame.cyberproj] [-c Debug|Release]     Build project using its configured profile/runtime
              cyber check [MyGame.cyberproj]                       Check source and Low IR without native codegen
              cyber run [MyGame.cyberproj]                         Build and execute the project
              cyber restore [MyGame.cyberproj] [--locked|--offline|--update]
              cyber ide-analyze <project.cyberproj> [--overlay file.json]  IDE JSON protocol
              cyber ide-symbols|ide-layout|ide-project <project.cyberproj>  IDE JSON metadata
              cyber ide-syntax <project.cyberproj> <file.cyber> [--overlay file.json]
              cyber build MyGame.cyberproj --target android-arm64 [--format apk|aab] [--release]
              cyber build MyGame.cyberproj --target windows-x64|linux-x64
              cyber build MyGame.cyberproj --target ios-arm64 [--export-options /path/ExportOptions.plist]
              cyber build MyGame.cyberproj --target ios-simulator-arm64
              cyber package <command>  Cyber Package Manager (package help)
              cyber package MyGame.cyberproj --target android-arm64
              cyber doctor [MyGame.cyberproj]
              cyber new ProjectName [--runtime lumine|native] [--kind executable|library] [--dir destination]
              For all compiler-backed commands: --compiler path/to/cyberc.dll (or CYBERC_DLL)
              cyber test [--verbose]  (run compiler and platform toolchain regression suites)
              cyber restore MyGame.cyberproj [--locked|--offline|--update]
            Dependency build flags: --locked, --offline
            Flags: --plan (no tools invoked), --compiler path/to/cyberc.dll, --gradle path/to/gradle,
                   --ndk path/to/ndk, --java-home path/to/JDK, --java-version 17|21,
                   --export-options path/to/plist, --verbose (show commands and full tool output)
            By default, only build stages, artifact paths and errors are shown.
            Android Gradle Wrapper 8.9 is downloaded and SHA256-verified on first build.
            Requires JDK 17-22 (17 or 21 recommended), Android NDK, and access to Gradle distribution on first build.
            Uses Android NDK + Gradle for APK/AAB and Xcode for .app/.xcarchive/IPA.
            An unsigned release Android bundle or iOS archive is NOT installable until signed.
            """);
	}
	private static int Doctor(string? project) {
		Console.WriteLine("Cyber.Build: " + BuildId);
		var sdk = AndroidSdk.FindSdk();
		Console.WriteLine("Android SDK: " + (sdk ?? "missing; check Android Studio SDK Manager or ANDROID_HOME"));
		try {
			Console.WriteLine("Android NDK: " + AndroidSdk.FindNdk(null));
		} catch (BuildError ex) {
			Console.WriteLine("Android NDK: " + ex.Message);
		}
		var settings = project is null ? null : MobileSettings.Load(project);
		var preferredHome = Environment.GetEnvironmentVariable("CYBER_JAVA_HOME") ?? settings?.JavaHome;
		if (settings is not null) {
			Console.WriteLine("Project Java requirement: " + (settings.JavaVersion.HasValue ? "JDK " + settings.JavaVersion : "compatible JDK 17-22 (automatic)"));
			var (bridge, customBridge) = Android.ResolveBridge(settings);
			Console.WriteLine("Android launcher: " + (customBridge
				? Path.GetRelativePath(settings.ProjectDirectory, bridge)
				: "built-in NativeActivity"));
		}
		Console.WriteLine("Java: " + GradleBootstrap.JavaDiagnostic(preferredHome, settings?.JavaVersion));
		Console.WriteLine("Gradle: managed Wrapper 8.9 (downloaded on first Android build); global installation optional");
		Console.WriteLine("Xcode: " + (OperatingSystem.IsMacOS() ? "requires xcrun/xcodebuild" : "requires macOS"));
		return 0;
	}
	internal static string? FindOnPath(string name) {
		foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) {
			if (dir.Length == 0) continue;
			var candidate = Path.Combine(dir, name);
			if (File.Exists(candidate)) return candidate;
		}
		return null;
	}
}

internal sealed class BuildError(string message) : Exception(message) { }

internal sealed record Options(string Target, bool Release, bool Plan, string Format, string? Compiler, string? Gradle,
	string? Ndk, string? ExportOptions, string? JavaHome, int? JavaVersion, bool Verbose) {
	public bool Locked { get; init; }
	public bool Offline { get; init; }
	public string? Configuration { get; init; }

	public static Options Parse(string[] args) {
		var values = new Dictionary<string, string>(StringComparer.Ordinal);
		var flags = new HashSet<string>(StringComparer.Ordinal);
		for (var i = 0; i < args.Length; i++) {
			var arg = args[i];
			if (arg is "--release" or "--plan" or "--verbose" or "--locked" or "--offline") {
				flags.Add(arg);
				continue;
			}
			if (arg is not ("--target" or "--format" or "--compiler" or "--gradle" or "--ndk" or "--java-home" or "--java-version" or "--export-options" or "--configuration" or "-c"))
				throw new BuildError("Unknown option: " + arg);
			if (++i == args.Length) throw new BuildError("Missing value for " + arg);
			values.Add(arg, args[i]);
		}
		int? javaVersion = null;
		if (values.TryGetValue("--java-version", out var javaVersionText)) {
			if (!int.TryParse(javaVersionText, out var parsed) || parsed is < 17 or > 22)
				throw new BuildError("--java-version must be a JDK major version between 17 and 22 for Gradle 8.9.");
			javaVersion = parsed;
		}
		var configurationText = values.GetValueOrDefault("--configuration") ?? values.GetValueOrDefault("-c");
		if (values.ContainsKey("--configuration") && values.ContainsKey("-c") ||
			flags.Contains("--release") && configurationText is not null)
			throw new BuildError("Choose only one of --release, --configuration, or -c.");
		if (configurationText is not null && configurationText is not ("Debug" or "Release" or "debug" or "release"))
			throw new BuildError("--configuration/-c must be Debug or Release.");
		var release = flags.Contains("--release") || string.Equals(configurationText, "Release",
			StringComparison.OrdinalIgnoreCase);
		var target = values.GetValueOrDefault("--target") ?? "android-arm64";
		var format = values.GetValueOrDefault("--format") ?? "apk";
		if (format is not ("apk" or "aab")) throw new BuildError("--format must be apk or aab.");
		if (target.StartsWith("ios", StringComparison.Ordinal) && values.ContainsKey("--format"))
			throw new BuildError("--format apk/aab applies only to Android; iOS uses .app/.xcarchive/.ipa.");
		return new(target, release, flags.Contains("--plan"), format,
			values.GetValueOrDefault("--compiler"), values.GetValueOrDefault("--gradle"),
			values.GetValueOrDefault("--ndk"), values.GetValueOrDefault("--export-options"), values.GetValueOrDefault("--java-home"), javaVersion, flags.Contains("--verbose"))
		{ Locked = flags.Contains("--locked"), Offline = flags.Contains("--offline"),
			Configuration = configurationText };
	}
}

internal sealed record MobileSettings(string Project, string Name, string ProjectDirectory, string OutputDirectory,
	string AppId, string DisplayName, string VersionName, int VersionCode, int AndroidMinSdk,
	int AndroidTargetSdk, string IosMinimum, string? Team, string? Assets, int? JavaVersion, string? JavaHome, string? AndroidBridge, string? AndroidOrientation) {
	public static MobileSettings Load(string project) {
		var full = Path.GetFullPath(project);
		if (!File.Exists(full)) throw new BuildError("Project missing: " + full);
		using var doc = JsonDocument.Parse(File.ReadAllText(full), new JsonDocumentOptions {
			AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
		});
		var root = doc.RootElement;
		string Read(JsonElement el, string key, string fallback) =>
			el.TryGetProperty(key, out var item) &&
				item.ValueKind == JsonValueKind.String ? item.GetString()! : fallback;
		int ReadNumber(JsonElement el, string key, int fallback) =>
			el.TryGetProperty(key, out var item) && item.TryGetInt32(out var n) ? n : fallback;
		if (Read(root, "outputType", "executable") is not ("library" or "lib"))
			throw new BuildError("Mobile packaging requires outputType='library' (native static library). Change .cyberproj outputType; the launchers provide main().");
		var dir = Path.GetDirectoryName(full)!;
		var name = Read(root, "name", Path.GetFileNameWithoutExtension(full));
		if (!Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant))
			throw new BuildError("Project name must be a C/C++ identifier for its generated C bridge header.");
		if (!root.TryGetProperty("mobile", out var mobile) || mobile.ValueKind != JsonValueKind.Object)
			throw new BuildError("Add a 'mobile' configuration block (see examples/android/ui-demo/Game.cyberproj).");
		var appId = Read(mobile, "applicationId", "");
		if (!Regex.IsMatch(appId, "^[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant))
			throw new BuildError("mobile.applicationId must be a valid reverse-DNS identifier, e.g. com.example.game.");
		var minSdk = ReadNumber(mobile, "minSdk", 26);
		var targetSdk = ReadNumber(mobile, "targetSdk", 35);
		if (minSdk < 21 || targetSdk < minSdk) throw new BuildError("Invalid Android minSdk/targetSdk.");
		if (ReadNumber(mobile, "versionCode",
			1) < 1) throw new BuildError("mobile.versionCode must be a positive integer.");
		var iosMin = Read(mobile, "iosMinimum", "16.0");
		if (!Regex.IsMatch(iosMin, "^(1[2-9]|[2-9][0-9])\\.[0-9]+$", RegexOptions.CultureInvariant))
			throw new BuildError("iosMinimum must be a version like 16.0.");
		var assetValue = Read(mobile, "assets", "");
		string? assets = null;
		if (assetValue.Length != 0) {
			assets = Path.GetFullPath(Path.Combine(dir, assetValue));
			// Do not allow a project configuration to publish unrelated private directories.
			if (!assets.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
				throw new BuildError("mobile.assets must be a directory inside the project.");
			if (!Directory.Exists(assets)) throw new BuildError("Asset directory missing: " + assets);
		}
		// Optional app-owned Android launcher: allows arbitrary GLES/NDK UIs without
		// adding UI/game dependencies to std or to the default platform bridge.
		string? androidBridge = null;
		var bridgeValue = Read(mobile, "androidBridge", "");
		if (bridgeValue.Length != 0) {
			androidBridge = Path.GetFullPath(Path.Combine(dir, bridgeValue));
			if (!androidBridge.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(Path.GetExtension(androidBridge), ".cpp", StringComparison.OrdinalIgnoreCase))
				throw new BuildError("mobile.androidBridge must be a .cpp file inside the project directory.");
			if (!File.Exists(androidBridge))
				throw new BuildError("mobile.androidBridge source missing: " + androidBridge);
		}
		var androidOrientation = Read(mobile, "androidOrientation", "unspecified");
		if (androidOrientation is not ("unspecified" or "portrait" or "landscape"))
			throw new BuildError("mobile.androidOrientation must be unspecified, portrait or landscape.");
		int? javaVersion = null;
		string? javaHome = null;
		if (mobile.TryGetProperty("java", out var javaConfig) && javaConfig.ValueKind != JsonValueKind.Null) {
			if (javaConfig.ValueKind != JsonValueKind.Object)
				throw new BuildError("mobile.java must be an object containing optional version and home.");
			if (javaConfig.TryGetProperty("version", out var versionConfig) &&
				versionConfig.ValueKind != JsonValueKind.Null) {
				if (versionConfig.ValueKind != JsonValueKind.Number ||
					!versionConfig.TryGetInt32(out var requestedVersion) || requestedVersion is < 17 or > 22)
					throw new BuildError("mobile.java.version must be an integer between 17 and 22 for Gradle 8.9.");
				javaVersion = requestedVersion;
			}
			if (javaConfig.TryGetProperty("home", out var homeConfig) && homeConfig.ValueKind != JsonValueKind.Null) {
				if (homeConfig.ValueKind != JsonValueKind.String)
					throw new BuildError("mobile.java.home must be a string containing a JDK directory or null.");
				var path = homeConfig.GetString();
				if (!string.IsNullOrWhiteSpace(path))
					javaHome = Path.GetFullPath(Path.Combine(dir, Environment.ExpandEnvironmentVariables(path)));
			}
		}
		return new(full, name, dir, Path.Combine(dir, "bin", "mobile"), appId,
			Read(mobile, "displayName", name), Read(mobile, "versionName", "1.0"),
			ReadNumber(mobile, "versionCode", 1), minSdk, targetSdk, iosMin,
			Read(mobile, "developmentTeam", "") is { Length: > 0 } team ? team : null, assets, javaVersion, javaHome, androidBridge, androidOrientation);
	}
}

internal static class Exec {
	// Normal builds show a short stage summary. --verbose streams all tool output and
	// full commands. Captured diagnostics are retained even when a tool fails silently.
	public static bool Verbose { get; set; }

	public static void Run(string executable, IEnumerable<string> arguments, string directory,
		IReadOnlyDictionary<string, string>? environment = null, string? stage = null) {
		var args = arguments.ToArray();
		if (Verbose)
			Console.WriteLine("$ " + Quote(executable) + " " + string.Join(" ", args.Select(Quote)));
		else if (stage is not null)
			Console.WriteLine("[Cyber] " + stage);

		var info = new ProcessStartInfo(executable) {
			WorkingDirectory = directory,
			UseShellExecute = false,
			RedirectStandardOutput = !Verbose,
			RedirectStandardError = !Verbose,
			CreateNoWindow = !Verbose
		};
		foreach (var arg in args) info.ArgumentList.Add(arg);
		if (environment is not null)
			foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
		using var process = Process.Start(info) ?? throw new BuildError("Unable to start " + executable);
		if (!Verbose) {
			// Drain both pipes concurrently to avoid deadlock on chatty tools such
			// as Gradle, Clang or dotnet. Retain a bounded failure-only transcript.
			var recent = new Queue<string>();
			var gate = new object();
			void Keep(string? value) {
				if (string.IsNullOrWhiteSpace(value)) return;
				var line = value.Length > 1500 ? value[..1500] + "..." : value;
				lock (gate) {
					recent.Enqueue(line);
					while (recent.Count > 35) recent.Dequeue();
				}
			}
			process.OutputDataReceived += (_, e) => Keep(e.Data);
			process.ErrorDataReceived += (_, e) => Keep(e.Data);
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			process.WaitForExit();
			if (process.ExitCode != 0) {
				string[] lines;
				lock (gate) lines = recent.ToArray();
				var failure = stage ?? Path.GetFileName(executable);
				var detail = lines.Length == 0 ? "No diagnostic output was produced." : string.Join(Environment.NewLine, lines);
				throw new BuildError($"{failure} failed (exit {process.ExitCode}).\n{detail}\nRetry with --verbose for complete logs.");
			}
			return;
		}
		process.WaitForExit();
		if (process.ExitCode != 0)
			throw new BuildError($"{stage ?? Path.GetFileName(executable)} failed (exit {process.ExitCode}).");
	}
	public static string Capture(string executable, IEnumerable<string> arguments, string directory) {
		var info = new ProcessStartInfo(executable) { WorkingDirectory = directory, RedirectStandardOutput = true,
			RedirectStandardError = true, UseShellExecute = false };
		foreach (var arg in arguments) info.ArgumentList.Add(arg);
		using var process = Process.Start(info) ?? throw new BuildError("Unable to start " + executable);
		var stdout = process.StandardOutput.ReadToEnd();
		var stderr = process.StandardError.ReadToEnd();
		process.WaitForExit();
		if (process.ExitCode != 0) throw new BuildError($"Command failed: {executable}: {stderr.Trim()}");
		return stdout.Trim();
	}
	private static string Quote(string arg) => arg.Any(char.IsWhiteSpace) ? "\"" + arg.Replace("\"",
		"\\\"") + "\"" : arg;

	// `--compiler` is an optional override for Cyber.Compiler, NOT the path to
	// this Cyber.Build executable. Detect the common configuration mistake before
	// Process.Start enters the wrong executable (or produces BadImageFormatException).
	internal static bool IsBuildExecutable(string filePath) {
		var name = Path.GetFileName(filePath);
		return name.Equals("cyber.exe", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("cyber.dll", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("cyber", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("Cyber.Build.dll", StringComparison.OrdinalIgnoreCase)
			|| name.Equals("Cyber.Build.exe", StringComparison.OrdinalIgnoreCase)
			|| Path.GetFullPath(filePath).Equals(Path.GetFullPath(Environment.ProcessPath ?? AppContext.BaseDirectory),
				OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
	}

	internal static string ValidateCompiler(string filePath, string source) {
		if (!File.Exists(filePath)) throw new BuildError(source + " file not found: " + filePath);
		if (IsBuildExecutable(filePath))
			throw new BuildError(source + " must point to Cyber.Compiler (cyberc.exe or cyberc.dll), not Cyber.Build (cyber.exe). " +
				"Use cyber.build.path to configure the unified CLI; omit --compiler for automatic compiler discovery.");
		return Path.GetFullPath(filePath);
	}

	public static string Compiler(string? value) {
		if (value is not null) return ValidateCompiler(value, "--compiler");
		var env = Environment.GetEnvironmentVariable("CYBERC_DLL")
			?? Environment.GetEnvironmentVariable("CYBER_COMPILER");
		if (!string.IsNullOrWhiteSpace(env)) return ValidateCompiler(env, "CYBERC_DLL/CYBER_COMPILER");
		// Direct invocation of versions/<version>/build/cyber.exe must work even
		// when the root SDK shim and its environment have not been used.
		var buildDirectory = new DirectoryInfo(Path.GetFullPath(AppContext.BaseDirectory));
		if (buildDirectory.Name.Equals("build", StringComparison.OrdinalIgnoreCase) &&
			buildDirectory.Parent?.Parent?.Name.Equals("versions", StringComparison.OrdinalIgnoreCase) == true) {
			var installedCompiler = Path.Combine(buildDirectory.Parent.FullName, "compiler", "cyberc.dll");
			if (File.Exists(installedCompiler)) return ValidateCompiler(installedCompiler, "installed SDK");
		}
		// System and per-user SDK roots can be used from arbitrary Cyber project
		// directories, including projects not checked out alongside LumineRuntime.
		var sdkRoot = Environment.GetEnvironmentVariable("CYBER_SDK_ROOT")
			?? Environment.GetEnvironmentVariable("CYBER_HOME");
		var sdkVersion = Environment.GetEnvironmentVariable("CYBER_VERSION");
		if (!string.IsNullOrWhiteSpace(sdkRoot) && !string.IsNullOrWhiteSpace(sdkVersion) &&
			!sdkVersion.Contains('/') && !sdkVersion.Contains('\\') && sdkVersion is not "." and not "..") {
			var selectedCompiler = Path.Combine(sdkRoot, "versions", sdkVersion, "compiler", "cyberc.dll");
			if (File.Exists(selectedCompiler)) return ValidateCompiler(selectedCompiler, "installed SDK");
		}
		// Installed SDKs can bundle cyber.dll and cyberc.dll side by side.
		var installed = Path.Combine(AppContext.BaseDirectory, "cyberc.dll");
		if (File.Exists(installed)) return Path.GetFullPath(installed);
		// Development builds must prefer the same Debug/Release configuration
		// as the Cyber.Build binary; otherwise a stale Release compiler can be
		// chosen by a freshly built Debug SDK (or vice versa).
		var ownConfig = Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!);
		var configurations = string.Equals(ownConfig, "Debug", StringComparison.OrdinalIgnoreCase)
			? new[] { "Debug", "Release" } : new[] { "Release", "Debug" };
		foreach (var configuration in configurations) {
			var sibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
				"Cyber.Compiler", "bin", configuration, "net10.0", "cyberc.dll"));
			if (File.Exists(sibling)) return sibling;
		}
		throw new BuildError("cyberc.dll not found. Set CYBERC_DLL/CYBER_COMPILER or use --compiler <path>.");
	}
	public static string Support(string relative) {
		var path = Path.Combine(AppContext.BaseDirectory, "mobile-support", relative);
		if (!File.Exists(path)) throw new BuildError("Missing bundled mobile support file: " + path);
		return path;
	}
	public static void CopyTree(string source, string destination) {
		Directory.CreateDirectory(destination);
		foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories)) {
			var output = Path.Combine(destination, Path.GetRelativePath(source, file));
			Directory.CreateDirectory(Path.GetDirectoryName(output)!);
			File.Copy(file, output, true);
		}
	}
	public static void CompileCyber(MobileSettings settings, Options options, string triple, string clang, string cxx,
		string archiver,
		string sysroot, string output, string intermediate) {
		var compiler = Compiler(options.Compiler);
		var arguments = new List<string> { compiler, "build", settings.Project,
			"--target-triple", triple, "--llvm-tool", clang, "--cxx-tool", cxx,
			"--archiver-tool", archiver, "--sysroot", sysroot,
			"--library-kind", "static", "--output", output, "--intermediate", intermediate };
		if (options.Locked) arguments.Add("--locked");
		if (options.Offline) arguments.Add("--offline");
		if (compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
			Run("dotnet", arguments, settings.ProjectDirectory, stage: "Compiling Cyber -> native library");
		else
			Run(compiler, arguments.Skip(1), settings.ProjectDirectory, stage: "Compiling Cyber -> native library");
		var header = Path.Combine(Path.GetDirectoryName(output)!, settings.Name + ".hpp");
		if (!File.Exists(header)) throw new BuildError(
			"cyberc produced the native library but no C++ export facade (" + header + "). " +
			"Use 'pub export fn OnStart() -> void', 'pub export fn OnTick(deltaTime: f32) -> void', " +
			"and 'pub export fn OnStop() -> void' in Cyber. 'pub' alone does not export a native symbol.");

		// A header with unrelated exports is insufficient for our fixed lifecycle ABI.
		var facade = File.ReadAllText(header);
		foreach (var signature in new[] {
            @"\binline\s+void\s+OnStart\s*\(\s*\)",
            @"\binline\s+void\s+OnTick\s*\(\s*float\s+arg0\s*\)",
            @"\binline\s+void\s+OnStop\s*\(\s*\)"
		})
			if (!Regex.IsMatch(facade, signature, RegexOptions.CultureInvariant))
				throw new BuildError(
					"Cyber native export facade does not provide the required launcher signature: " + signature +
					". Check 'pub export' and exact OnStart()/OnTick(f32)/OnStop() definitions in the project.");
	}
	public static void PrintPlan(string platform, MobileSettings settings, string triple, string output) {
		Console.WriteLine($"[plan] {platform}, project={settings.Project}, target={triple}");
		Console.WriteLine($"[plan] cyberc -> static Cyber library; native platform launcher -> application; package -> {output}");
		Console.WriteLine("[plan] No SDK, compiler, signing or device verification performed.");
	}
}
