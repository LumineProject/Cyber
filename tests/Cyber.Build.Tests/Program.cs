using System.Text.Json.Nodes;
using Cyber.Build;

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
var sourceProject = Path.Combine(root, "examples", "android", "ui-demo", "Game.cyberproj");
var source = File.ReadAllText(sourceProject);
var passed = 0;

void Check(bool ok, string name) {
	if (!ok) throw new Exception("FAILED: " + name);
	Console.WriteLine("PASS " + name);
	passed++;
}

void ExpectBuildError(Action action, string expectedFragment) {
	try {
		action();
	} catch (BuildError e) {
		Check(e.Message.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase),
			"error contains '" + expectedFragment + "'");
		return;
	}
	throw new Exception("FAILED: expected a BuildError containing " + expectedFragment);
}

// The unified CLI locates a project from nested source folders exactly as
// dotnet build resolves its nearest project, without silently picking one of
// multiple projects in the same directory.
var locateRoot = Path.Combine(Path.GetTempPath(), "cyber-cli-locate-" + Guid.NewGuid().ToString("N"));
try {
	var nested = Path.Combine(locateRoot, "src", "subdir");
	Directory.CreateDirectory(nested);
	var projectPath = Path.Combine(locateRoot, "Demo.cyberproj");
	File.WriteAllText(projectPath, "{}");
	Check(CompilerGateway.LocateProject(nested) == projectPath, "unified CLI resolves nearest project");
	Check(CompilerGateway.IsIdeCommand("ide-analyze") && CompilerGateway.IsIdeCommand("ide-capabilities")
		  && CompilerGateway.IsIdeCommand("ide-project"), "unified CLI forwards IDE JSON protocol");
	File.WriteAllText(Path.Combine(locateRoot, "Other.cyberproj"), "{}");
	ExpectBuildError(() => CompilerGateway.LocateProject(nested), "More than one");
} finally {
	if (Directory.Exists(locateRoot)) Directory.Delete(locateRoot, recursive: true);
}

var standard = MobileSettings.Load(sourceProject);
Check(Cyber.Build.Program.BuildId.Split('+')[0] == typeof(Cyber.Build.Program).Assembly.GetName().Version!.ToString(3),
	"CLI identity agrees with assembly version");
Check(standard.JavaVersion == 17, "sample requests JDK 17");
Check(standard.JavaHome is null, "example does not embed machine-specific JDK paths");
var (sampleBridge, sampleCustom) = Android.ResolveBridge(standard);
Check(sampleCustom && File.Exists(sampleBridge) && sampleBridge.EndsWith("bridge.cpp"),
	"sample uses its own Android UI launcher");

Check(Options.Parse(["--target", "android-arm64"]).JavaVersion is null, "CLI default auto Java");
Check(!Options.Parse([]).Verbose, "CLI defaults to concise output");
Check(Exec.IsBuildExecutable("cyber.exe") && Exec.IsBuildExecutable("cyber.dll") &&
	  !Exec.IsBuildExecutable("cyberc.dll") && !Exec.IsBuildExecutable("cyberc.exe"),
	  "Cyber.Build and Cyber.Compiler executable identities stay distinct");
ExpectBuildError(() => Exec.ValidateCompiler("cyber.exe", "--compiler"), "file not found");
var bogusBuildCli = Path.Combine(Path.GetTempPath(), "cyber.exe");
// Validate the identity after existence checks without launching an invalid child process.
if (!File.Exists(bogusBuildCli)) {
	try {
		File.WriteAllText(bogusBuildCli, "test");
		ExpectBuildError(() => Exec.ValidateCompiler(bogusBuildCli, "--compiler"), "not Cyber.Build");
	} finally {
		File.Delete(bogusBuildCli);
	}
}

// Versioned SDK discovery works for projects outside the compiler source tree.
var installedSdk = Path.Combine(Path.GetTempPath(), "cyber-installed-sdk-" + Guid.NewGuid().ToString("N"));
var installedCompiler = Path.Combine(installedSdk, "versions", "1.0.0", "compiler", "cyberc.dll");
var oldSdkRoot = Environment.GetEnvironmentVariable("CYBER_SDK_ROOT");
var oldSdkVersion = Environment.GetEnvironmentVariable("CYBER_VERSION");
var oldCompilerOverride = Environment.GetEnvironmentVariable("CYBER_COMPILER");
var oldCompilerDllOverride = Environment.GetEnvironmentVariable("CYBERC_DLL");
try {
	Directory.CreateDirectory(Path.GetDirectoryName(installedCompiler)!);
	File.WriteAllBytes(installedCompiler, Array.Empty<byte>());
	Environment.SetEnvironmentVariable("CYBER_SDK_ROOT", installedSdk);
	Environment.SetEnvironmentVariable("CYBER_VERSION", "1.0.0");
	Environment.SetEnvironmentVariable("CYBER_COMPILER", null);
	Environment.SetEnvironmentVariable("CYBERC_DLL", null);
	Check(Exec.Compiler(null) == installedCompiler,
		"Cyber.Build auto-selects the installed SDK compiler without --compiler");
} finally {
	Environment.SetEnvironmentVariable("CYBER_SDK_ROOT", oldSdkRoot);
	Environment.SetEnvironmentVariable("CYBER_VERSION", oldSdkVersion);
	Environment.SetEnvironmentVariable("CYBER_COMPILER", oldCompilerOverride);
	Environment.SetEnvironmentVariable("CYBERC_DLL", oldCompilerDllOverride);
	if (Directory.Exists(installedSdk)) Directory.Delete(installedSdk, recursive: true);
}

Check(Options.Parse(["--verbose"]).Verbose, "CLI accepts --verbose diagnostics");
Check(Options.Parse(["-c", "Release"]).Release && Options.Parse(["-c", "Release"]).Configuration == "Release",
	"CLI accepts dotnet-style -c Release");
Check(!Options.Parse(["--configuration", "Debug"]).Release, "CLI accepts explicit Debug configuration");
ExpectBuildError(() => Options.Parse(["--release", "-c", "Debug"]), "only one");
ExpectBuildError(() => Options.Parse(["-c", "Fast"]), "Debug or Release");
Check(Options.Parse(["--java-version", "21"]).JavaVersion == 21, "CLI explicit JDK version");
ExpectBuildError(() => Options.Parse(["--java-version", "25"]), "17 and 22");
ExpectBuildError(() => Options.Parse(["--java-version", "not-a-number"]), "17 and 22");

// Verify default output remains readable, while command failures still include
// diagnostics. These checks run through the real process runner.
var oldOutput = Console.Out;
var captured = new StringWriter();
try {
	Console.SetOut(captured);
	Exec.Verbose = false;
	Exec.Run("dotnet", ["--version"], root, stage: "Checking SDK");
} finally {
	Console.SetOut(oldOutput);
}
Check(captured.ToString().Contains("[Cyber] Checking SDK") &&
	  !captured.ToString().Contains("$ dotnet"), "normal output shows stage only");
ExpectBuildError(() => Exec.Run("dotnet", ["--this-option-does-not-exist-999"], root,
	stage: "Expected diagnostic"), "Retry with --verbose");

var temp = Path.Combine(Path.GetTempPath(), "cyber-jdk-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
// The sample project points to a project-local launcher. Copy a tiny stand-in
// so project-loader validation runs against a real file in the temp directory.
Directory.CreateDirectory(Path.Combine(temp, "native", "android"));
File.WriteAllText(Path.Combine(temp, "native", "android", "bridge.cpp"), "// test Android bridge");
try {
	string WriteConfig(object? version, object? home) {
		var json = JsonNode.Parse(source)!.AsObject();
		var mobile = json["mobile"]!.AsObject();
		mobile["assets"] = "";
		var java = new JsonObject();
		java["version"] = JsonSerializerValue(version);
		java["home"] = JsonSerializerValue(home);
		mobile["java"] = java;
		var configPath = Path.Combine(temp, "Game.cyberproj");
		File.WriteAllText(configPath, json.ToJsonString());
		return configPath;
	}

	static JsonNode? JsonSerializerValue(object? value) => value switch {
		null => null,
		int i => JsonValue.Create(i),
		string s => JsonValue.Create(s),
		_ => throw new ArgumentOutOfRangeException(nameof(value))
	};

	var withRelativeHome = MobileSettings.Load(WriteConfig(21, "jdk21"));
	Check(withRelativeHome.JavaVersion == 21, "project JDK 21 parsed");
	Check(withRelativeHome.JavaHome == Path.GetFullPath(Path.Combine(temp, "jdk21")), "project-relative JDK home");
	var auto = MobileSettings.Load(WriteConfig(null, null));
	Check(auto.JavaVersion is null && auto.JavaHome is null, "project automatic fallback");
	var projectJson = JsonNode.Parse(File.ReadAllText(Path.Combine(temp, "Game.cyberproj")))!.AsObject();
	projectJson["mobile"]!.AsObject().Remove("androidBridge");
	File.WriteAllText(Path.Combine(temp, "Game.cyberproj"), projectJson.ToJsonString());
	var legacy = MobileSettings.Load(Path.Combine(temp, "Game.cyberproj"));
	var (legacyBridge, legacyCustom) = Android.ResolveBridge(legacy);
	Check(legacyCustom && legacyBridge == Path.GetFullPath(Path.Combine(temp, "native", "android", "bridge.cpp")),
		"legacy project auto-discovers native/android/bridge.cpp");
	File.Delete(Path.Combine(temp, "native", "android", "bridge.cpp"));
	var (_, builtinCustom) = Android.ResolveBridge(legacy);
	Check(!builtinCustom, "projects without a custom launcher use built-in NativeActivity");
	File.WriteAllText(Path.Combine(temp, "native", "android", "bridge.cpp"), "// test Android bridge");
	ExpectBuildError(() => MobileSettings.Load(WriteConfig(25, null)), "17 and 22");
	ExpectBuildError(() => MobileSettings.Load(WriteConfig("17", null)), "integer");
	ExpectBuildError(() => MobileSettings.Load(WriteConfig(17, 42)), "string");

	// Fake Java binary on Unix validates the version filter without needing an installed JDK.
	if (!OperatingSystem.IsWindows()) {
		var fakeBin = Path.Combine(temp, "fakejdk17", "bin");
		Directory.CreateDirectory(fakeBin);
		var javaExe = Path.Combine(fakeBin, "java");
		var javacExe = Path.Combine(fakeBin, "javac");
		File.WriteAllText(javaExe, "#!/bin/sh\necho 'openjdk version \"17.0.12\"' >&2\n");
		File.WriteAllText(javacExe, "#!/bin/sh\nexit 0\n");
		var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
		File.SetUnixFileMode(javaExe, mode);
		File.SetUnixFileMode(javacExe, mode);
		var mockHome = Path.GetDirectoryName(fakeBin)!;
		Check(GradleBootstrap.JavaDiagnostic(mockHome, 17).Contains("JDK 17;"),
			"mock JDK 17 accepted");
		Check(GradleBootstrap.JavaDiagnostic(mockHome, 21).Contains("project requires JDK 21"),
			"mock JDK 17 rejected for a JDK 21 project");
	}
} finally {
	Directory.Delete(temp, recursive: true);
}

Console.WriteLine($"Cyber.Build Java selection: {passed}/{passed} checks passed");

// Project scaffolding must stay independent of Android SDK, Xcode and global Java setup.
var scaffoldRoot = Path.Combine(Path.GetTempPath(), "cyber-new-" + Guid.NewGuid().ToString("N"));
try {
	var output = Path.Combine(scaffoldRoot, "MyApp");
	Check(DeveloperCommands.New(["MyApp", "--dir", output, "--runtime", "lumine"]) == 0,
		"new creates Lumine project");
	Check(File.Exists(Path.Combine(output, "MyApp.cyberproj"))
		&& File.Exists(Path.Combine(output, "src", "main.cyber")), "new writes source and project");
	var template = JsonNode.Parse(File.ReadAllText(Path.Combine(output, "MyApp.cyberproj")))!.AsObject();
	Check((string?)template["root"] == "src/main.cyber"
		&& (string?)template["target"] == "lumine"
		&& (string?)template["language"] == "script", "new uses Lumine script profile defaults");
	ExpectBuildError(() => DeveloperCommands.New(["MyApp", "--dir", output]), "not empty");
	var lib = Path.Combine(scaffoldRoot, "NativeLib");
	DeveloperCommands.New(["NativeLib", "--runtime", "native", "--kind", "library", "--dir", lib]);
	var nativeConfig = JsonNode.Parse(File.ReadAllText(Path.Combine(lib, "NativeLib.cyberproj")))!.AsObject();
	Check((string?)nativeConfig["target"]?["backend"] == "llvm"
		&& (string?)nativeConfig["language"] == "standard"
		&& (string?)nativeConfig["outputType"] == "library", "new supports standard native library template");
	var firmware = Path.Combine(scaffoldRoot, "Firmware");
	DeveloperCommands.New(["Firmware", "--runtime", "native", "--profile", "freestanding", "--dir", firmware]);
	var firmwareConfig = JsonNode.Parse(File.ReadAllText(Path.Combine(firmware, "Firmware.cyberproj")))!.AsObject();
	Check((string?)firmwareConfig["language"] == "freestanding"
		&& (bool?)firmwareConfig["target"]?["freestanding"] == true, "new supports freestanding native profile");
} finally {
	if (Directory.Exists(scaffoldRoot)) Directory.Delete(scaffoldRoot, recursive: true);
}
