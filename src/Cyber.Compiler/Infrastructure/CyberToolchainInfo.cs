namespace Cyber.Compiler.Infrastructure;

/// <summary>Independent compatibility/version identities used in cache keys and artifact manifests.</summary>
public static class CyberToolchainInfo {
	public const string DefaultPackageVersion = "0.1.0";
	public const string MinimumLumineRuntimeVersion = "0.1.0";
	public const int GeneratorProtocolVersion = 1;
	public const int DebugInfoVersion = 1;

	public static string CompilerIdentity {
		get {
			var assembly = typeof(CyberToolchainInfo).Assembly.GetName();
			return $"{assembly.Name}/{assembly.Version}";
		}
	}
}
