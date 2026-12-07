using System.Text.Json;

namespace Lumine;

public static class LumineRuntimeInfo {
	public const string FrameworkName = "Lumine.Runtime";
	public static Version Version { get; } = new(typeof(LumineRuntimeInfo).Assembly.GetName().Version!.ToString(3));
	public static string InformationalVersion => Version.ToString(3);
	public static ushort AssemblyFormatVersion => LumineAssemblyFormat.FormatVersion;
}

/// <summary>
/// Minimal framework-dependent runtime configuration, intentionally similar in
/// purpose to .NET runtimeconfig.json. It is consumed by the installed Lumine
/// host, not by the apphost stub.
/// </summary>
public sealed record LumineRuntimeConfiguration(string Framework, Version Version, string RollForward) {
	public static LumineRuntimeConfiguration? LoadForAssembly(string assemblyPath) {
		var full = Path.GetFullPath(assemblyPath);
		var directory = Path.GetDirectoryName(full)!;
		var configPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(full) + ".runtimeconfig.json");
		if (!File.Exists(configPath))
			return null;

		try {
			using var stream = File.OpenRead(configPath);
			using var document = JsonDocument.Parse(stream, new JsonDocumentOptions {
				AllowTrailingCommas = true,
				CommentHandling = JsonCommentHandling.Skip
			});

			if (!document.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions) ||
				runtimeOptions.ValueKind != JsonValueKind.Object)
				throw new LumineLoadException($"Invalid runtime configuration '{configPath}': missing runtimeOptions object.");
			if (!runtimeOptions.TryGetProperty("framework", out var framework) ||
				framework.ValueKind != JsonValueKind.Object)
				throw new LumineLoadException($"Invalid runtime configuration '{configPath}': missing framework object.");

			var name = framework.TryGetProperty("name", out var nameValue) &&
				nameValue.ValueKind == JsonValueKind.String
				? nameValue.GetString()
				: null;
			var versionText = framework.TryGetProperty("version", out var versionValue) &&
				versionValue.ValueKind == JsonValueKind.String
				? versionValue.GetString()
				: null;
			var rollForward = runtimeOptions.TryGetProperty("rollForward", out var rollValue) &&
				rollValue.ValueKind == JsonValueKind.String
				? rollValue.GetString()
				: "latestPatch";

			if (string.IsNullOrWhiteSpace(name) || !Version.TryParse(versionText, out var version))
				throw new LumineLoadException($"Invalid runtime configuration '{configPath}': framework name/version is invalid.");

			var normalizedRoll = (rollForward ?? "latestPatch").Trim();
			if (normalizedRoll.ToLowerInvariant() is not ("disable" or "latestpatch" or "minor" or "major"))
				throw new LumineLoadException($"Invalid runtime configuration '{configPath}': unsupported rollForward '{normalizedRoll}'.");

			return new LumineRuntimeConfiguration(name!, version!, normalizedRoll);
		} catch (JsonException ex) {
			throw new LumineLoadException($"Invalid Lumine runtime configuration beside '{full}'.", ex);
		}
	}

	public void ValidateInstalledRuntime() {
		if (!string.Equals(Framework, LumineRuntimeInfo.FrameworkName, StringComparison.Ordinal))
			throw new LumineLoadException($"Application requires framework '{Framework}', but this host provides '{LumineRuntimeInfo.FrameworkName}'.");

		var installed = LumineRuntimeInfo.Version;
		var requested = Version;
		var compatible = RollForward.ToLowerInvariant() switch {
			"disable" => installed == requested,
			"latestpatch" => installed.Major == requested.Major && installed.Minor == requested.Minor &&
				installed >= requested,
			"minor" => installed.Major == requested.Major && installed >= requested,
			"major" => installed >= requested,
			_ => false
		};

		if (!compatible) {
			throw new LumineLoadException(
				$"This application requires {Framework} {requested} (rollForward={RollForward}), " +
				$"but installed runtime is {LumineRuntimeInfo.InformationalVersion}.");
		}
	}
}
