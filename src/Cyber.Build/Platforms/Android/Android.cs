using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Cyber.Build;

internal static class Android {
	public static void Build(MobileSettings settings, Options options) {
		var api = settings.AndroidMinSdk;
		var triple = $"aarch64-linux-android{api}";
		var build = Path.Combine(settings.OutputDirectory, "android-arm64");
		var library = Path.Combine(build, "native", "lib" + settings.Name + ".a");
		if (options.Plan) {
			Exec.PrintPlan("Android", settings, triple, options.Format == "apk" ? "APK" : "AAB");
			return;
		}
		var sdk = AndroidSdk.FindSdk() ?? throw new BuildError(
			"Android SDK not found. Install it from Android Studio > SDK Manager, or set ANDROID_HOME to its directory.");
		var ndk = AndroidSdk.FindNdk(options.Ndk);
		if (Exec.Verbose) {
			Console.WriteLine("[Cyber] Android SDK: " + sdk);
			Console.WriteLine("[Cyber] Android NDK: " + ndk);
		} else Console.WriteLine("[Cyber] Android ARM64 (NDK " + Path.GetFileName(ndk) + ")");
		var host = OperatingSystem.IsWindows() ? "windows-x86_64"
			: OperatingSystem.IsMacOS() ? "darwin-x86_64" : "linux-x86_64";
		var bin = Path.Combine(ndk, "toolchains", "llvm", "prebuilt", host, "bin");
		var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
		var clang = Path.Combine(bin, "clang" + suffix);
		var cpp = Path.Combine(bin, "clang++" + suffix);
		var ar = Path.Combine(bin, "llvm-ar" + suffix);
		var sysroot = Path.Combine(ndk, "toolchains", "llvm", "prebuilt", host, "sysroot");
		foreach (var required in new[] { clang, cpp, ar })
			if (!File.Exists(required)) throw new BuildError("Android NDK tool missing: " + required);
		// Resolve the application-owned bridge before compiling Cyber or the NDK objects.
		// This makes a misconfigured or stale platform launcher obvious before the long
		// native build, rather than reporting dozens of undefined CyberDemo* symbols.
		var (bridge, customBridge) = ResolveBridge(settings);
		Console.WriteLine("[Cyber] Android launcher: " +
			(customBridge ? Path.GetRelativePath(settings.ProjectDirectory, bridge) : "built-in NativeActivity"));
		if (!File.Exists(bridge)) throw new BuildError("Android launcher missing: " + bridge);
		Directory.CreateDirectory(Path.GetDirectoryName(library)!);
		Exec.CompileCyber(settings, options, triple, clang, cpp, ar, sysroot, library, Path.Combine(build, "obj"));

		// android_native_app_glue provides ANativeActivity_onCreate. Our android_main uses the
		// stable Cyber-generated C++ export facade, avoiding assumptions about symbol mangling.
		var glueDir = Path.Combine(ndk, "sources", "android", "native_app_glue");
		var glue = Path.Combine(glueDir, "android_native_app_glue.c");
		if (!File.Exists(glue)) throw new BuildError("NDK android_native_app_glue.c missing: " + glue);
		var glueObject = Path.Combine(build, "native", "glue.o");
		var bridgeObject = Path.Combine(build, "native", "bridge.o");
		var so = Path.Combine(build, "libcybergame.so");
		string[] common = ["--target=" + triple, "--sysroot=" + sysroot, "-fPIC", "-O2", "-DANDROID", "-I" + glueDir];
		Exec.Run(clang, [..common, "-c", glue, "-o", glueObject], settings.ProjectDirectory,
			stage: "Compiling Android native glue");
		Exec.Run(cpp, [..common, "-std=c++17", "-fno-exceptions", "-fno-rtti",
			"-I" + Path.GetDirectoryName(library)!, "-include", settings.Name + ".hpp", "-c", bridge, "-o", bridgeObject], settings.ProjectDirectory,
			stage: "Compiling Android launcher");
		// Application-owned renderers may use EGL/GLES and libc++ but the ordinary
		// Cyber native activity remains minimal. Static libc++ avoids depending on
		// an unpackaged libc++_shared.so at Android runtime.
		var platformLibs = !customBridge
			? new[] { "-landroid", "-llog" }
			: new[] { "-static-libstdc++", "-lEGL", "-lGLESv2", "-landroid", "-llog", "-lm" };
		Exec.Run(cpp, [..common, "-shared", "-Wl,--no-undefined", "-Wl,-z,relro,-z,now",
			glueObject, bridgeObject, "-Wl,--whole-archive", library, "-Wl,--no-whole-archive",
			..platformLibs, "-o", so], settings.ProjectDirectory,
			stage: "Linking libcybergame.so");

		var gradleRoot = Path.Combine(build, "gradle");
		GenerateGradle(settings, gradleRoot, so, sdk);
		// CLI > CYBER_JAVA_HOME > project-local path > system discovery.
		// An explicit version is a hard constraint, never silently downgraded.
		var requestedHome = options.JavaHome ?? Environment.GetEnvironmentVariable("CYBER_JAVA_HOME") ?? settings.JavaHome;
		var requestedVersion = options.JavaVersion ?? settings.JavaVersion;
		var gradle = GradleBootstrap.Resolve(gradleRoot, options.Gradle, requestedHome, requestedVersion);
		// Debug APK gets a development signature from the Android plugin; release is deliberately
		// unsigned until the developer configures an actual Play upload keystore.
		var task = options.Format == "aab"
			? options.Release ? "bundleRelease" : "bundleDebug"
			: options.Release ? "assembleRelease" : "assembleDebug";
		gradle.Run(task, gradleRoot);
		var variant = options.Release ? "release" : "debug";
		var extension = options.Format == "aab" ? "aab" : "apk";
		var folder = options.Format == "aab" ? "bundle" : "apk";
		var basePath = Path.Combine(gradleRoot, "app", "build", "outputs", folder, variant);
		var products = Directory.Exists(basePath) ? Directory.GetFiles(basePath, "*." + extension) : [];
		if (products.Length != 1) throw new BuildError("Expected a single Gradle output at " + basePath);
		var package = Path.Combine(build, settings.Name + "-" + variant + "." + extension);
		File.Copy(products[0], package, true);
		Console.WriteLine("Android output: " + package);
		if (options.Release) Console.WriteLine("WARNING: Release output requires your own release/upload signing before publishing.");
	}

	// Prefer the explicit per-project launcher. For projects created before the
	// androidBridge setting existed, use the conventional app-owned source, if
	// present, instead of accidentally linking the generic launcher. This matters
	// when Cyber imports app-specific C ABI functions (e.g. CyberDemoRect).
	// The fallback affects only projects which actually contain that .cpp file.
	internal static (string Path, bool Custom) ResolveBridge(MobileSettings settings) {
		if (settings.AndroidBridge is not null)
			return (settings.AndroidBridge, true);
		var conventional = Path.Combine(settings.ProjectDirectory, "native", "android", "bridge.cpp");
		if (File.Exists(conventional))
			return (Path.GetFullPath(conventional), true);
		return (Exec.Support(Path.Combine("android", "bridge.cpp")), false);
	}

	private static void GenerateGradle(MobileSettings settings, string gradleRoot, string so, string sdk) {
		var main = Path.Combine(gradleRoot, "app", "src", "main");
		var jni = Path.Combine(main, "jniLibs", "arm64-v8a");
		Directory.CreateDirectory(jni);
		File.Copy(so, Path.Combine(jni, "libcybergame.so"), true);
		var targetAssets = Path.Combine(main, "assets");
		if (Directory.Exists(targetAssets)) Directory.Delete(targetAssets, recursive: true);
		if (settings.Assets is not null) Exec.CopyTree(settings.Assets, targetAssets);
		var manifest = new XElement("manifest",
			new XAttribute(XNamespace.Xmlns + "android", "http://schemas.android.com/apk/res/android"),
			new XElement("application",
				new XAttribute(XName.Get("hasCode", "http://schemas.android.com/apk/res/android"), "false"),
				new XAttribute(XName.Get("label", "http://schemas.android.com/apk/res/android"), settings.DisplayName),
				new XElement("activity",
					new XAttribute(XName.Get("name", "http://schemas.android.com/apk/res/android"), "android.app.NativeActivity"),
					new XAttribute(XName.Get("exported", "http://schemas.android.com/apk/res/android"), "true"),
					new XAttribute(XName.Get("screenOrientation", "http://schemas.android.com/apk/res/android"), settings.AndroidOrientation ?? "unspecified"),
					new XAttribute(XName.Get("configChanges", "http://schemas.android.com/apk/res/android"), "orientation|keyboardHidden|screenSize"),
					new XElement("meta-data",
						new XAttribute(XName.Get("name", "http://schemas.android.com/apk/res/android"), "android.app.lib_name"),
						new XAttribute(XName.Get("value", "http://schemas.android.com/apk/res/android"), "cybergame")),
					new XElement("intent-filter",
						new XElement("action", new XAttribute(XName.Get("name", "http://schemas.android.com/apk/res/android"), "android.intent.action.MAIN")),
						new XElement("category", new XAttribute(XName.Get("name", "http://schemas.android.com/apk/res/android"), "android.intent.category.LAUNCHER"))))));
		Directory.CreateDirectory(main);
		new XDocument(new XDeclaration("1.0", "utf-8", null), manifest).Save(Path.Combine(main, "AndroidManifest.xml"));
		var namespaceId = settings.AppId;
        File.WriteAllText(Path.Combine(gradleRoot, "settings.gradle"), """
            pluginManagement { repositories { google(); mavenCentral(); gradlePluginPortal() } }
            dependencyResolutionManagement { repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS); repositories { google(); mavenCentral() } }
            rootProject.name = 'CyberMobile'
            include ':app'
            """);
		File.WriteAllText(Path.Combine(gradleRoot, "build.gradle"), "plugins { id 'com.android.application' version '8.7.3' apply false }\n");
		// appId is validated so interpolating it into Groovy literals cannot inject statements.
		var version = settings.VersionName.Replace("\\", "\\\\").Replace("'", "\\'");
        File.WriteAllText(Path.Combine(gradleRoot, "app", "build.gradle"), $$"""
            plugins { id 'com.android.application' }
            android {
                namespace '{{namespaceId}}'
                compileSdk {{settings.AndroidTargetSdk}}
                defaultConfig {
                    applicationId '{{namespaceId}}'
                    minSdk {{settings.AndroidMinSdk}}
                    targetSdk {{settings.AndroidTargetSdk}}
                    versionCode {{settings.VersionCode}}
                    versionName '{{version}}'
                    ndk { abiFilters 'arm64-v8a' }
                }
                buildTypes { release { minifyEnabled false } }
                sourceSets { main { jniLibs.srcDirs = ['src/main/jniLibs'] } }
            }
            """);
		File.WriteAllText(Path.Combine(gradleRoot, "gradle.properties"), "org.gradle.jvmargs=-Xmx2048m -Dfile.encoding=UTF-8\nandroid.useAndroidX=true\n");
		// Gradle finds the same SDK as cyberc even without ANDROID_HOME.
		// Use Java .properties escaping for Windows drive separators and whitespace.
		var sdkProperty = sdk.Replace("\\", "/").Replace(":", "\\:").Replace(" ", "\\ ");
		File.WriteAllText(Path.Combine(gradleRoot, "local.properties"), "sdk.dir=" + sdkProperty + "\n");
	}
}
