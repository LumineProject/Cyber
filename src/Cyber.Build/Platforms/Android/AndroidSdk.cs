namespace Cyber.Build;

/// <summary>
/// Locates Android SDK/NDK installations, including Android Studio's default
/// per-user SDK location. Does not download tools or mutate user settings.
/// </summary>
internal static class AndroidSdk {
	public static string? FindSdk() {
		// Android SDK environment variables take precedence over defaults.
		var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var candidates = new List<string?> {
			Environment.GetEnvironmentVariable("ANDROID_HOME"),
			Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
			OperatingSystem.IsWindows() ? Path.Combine(local, "Android", "Sdk") : null,
			OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Android", "sdk") : null,
			OperatingSystem.IsLinux() ? Path.Combine(home, "Android", "Sdk") : null,
			OperatingSystem.IsLinux() ? Path.Combine(home, "Android", "sdk") : null,
		};
		foreach (var candidate in candidates)
			if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
				return Path.GetFullPath(candidate);
		return null;
	}

	public static string FindNdk(string? requested) {
		if (!string.IsNullOrWhiteSpace(requested)) {
			var full = Path.GetFullPath(requested);
			if (!IsUsableNdk(full))
				throw new BuildError("--ndk does not point to an installed Android NDK: " + full +
					". Expected toolchains/llvm/prebuilt/<host>/bin/clang.");
			return full;
		}

		foreach (var envName in new[] { "ANDROID_NDK_HOME", "ANDROID_NDK_ROOT" }) {
			var value = Environment.GetEnvironmentVariable(envName);
			if (!string.IsNullOrWhiteSpace(value) && IsUsableNdk(value))
				return Path.GetFullPath(value);
		}

		var sdk = FindSdk();
		if (sdk is not null) {
			var ndks = Path.Combine(sdk, "ndk");
			if (Directory.Exists(ndks)) {
				// NDK directory names are numeric (e.g. 27.2.12479018).
				// Sort by numeric version, not lexicographically.
				foreach (var candidate in Directory.GetDirectories(ndks)
					.OrderByDescending(p => NdkVersion(p)))
					if (IsUsableNdk(candidate)) return candidate;
			}
			var legacy = Path.Combine(sdk, "ndk-bundle");
			if (IsUsableNdk(legacy)) return legacy;
		}

		var searched = sdk is null ? "Android SDK was not found." : "Searched " + Path.Combine(sdk, "ndk");
		throw new BuildError("Android NDK not found. " + searched +
			". In Android Studio open SDK Manager > SDK Tools > NDK (Side by side) > Apply. " +
			"For a custom NDK directory, pass --ndk <directory>.");
	}

	private static Version NdkVersion(string path)
		=> Version.TryParse(Path.GetFileName(path), out var version) ? version : new Version(0, 0);

	private static bool IsUsableNdk(string path) {
		if (!Directory.Exists(path)) return false;
		var host = OperatingSystem.IsWindows() ? "windows-x86_64" :
			OperatingSystem.IsMacOS() ? "darwin-x86_64" : "linux-x86_64";
		var bin = Path.Combine(path, "toolchains", "llvm", "prebuilt", host, "bin");
		var ext = OperatingSystem.IsWindows() ? ".exe" : "";
		return File.Exists(Path.Combine(bin, "clang" + ext)) &&
			   File.Exists(Path.Combine(bin, "clang++" + ext)) &&
			   File.Exists(Path.Combine(bin, "llvm-ar" + ext));
	}
}
