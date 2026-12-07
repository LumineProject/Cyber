using System.Runtime.InteropServices;

namespace Cyber.Compiler.Project;

/// <summary>
/// Compiler-authoritative target data model. Every frontend/backend subsystem must use
/// this helper for architecture/pointer-sized language and ABI decisions instead of
/// independently guessing from the build host.
/// </summary>
public static class CyberTargetDataModel {
	public static int PointerBits(CyberTargetOptions target) => Resolve(target).PointerBits;

	public static int PointerBytes(CyberTargetOptions target) => Resolve(target).PointerBytes;

	public static CyberTargetInfo Resolve(CyberTargetOptions target) {
		var architecture = ArchitectureName(target.Triple);
		var rawArchitecture = RawArchitecture(target.Triple ?? architecture);
		var cpu = !string.IsNullOrWhiteSpace(target.Cpu)
			? NormalizeName(target.Cpu!)
			: rawArchitecture is "i386" or "i486" or "i586" or "i686"
				? rawArchitecture
				: architecture == "x64" ? "x86_64" : architecture;
		var os = OperatingSystemName(target);
		var pointerBits = target.PointerBitsOverride ?? PointerBits(target.Triple);
		var endian = EndianName(target, architecture);
		var triple = target.Triple?.ToLowerInvariant();
		var windowsAbi = triple?.Contains("windows", StringComparison.Ordinal) == true
			|| triple?.Contains("msvc", StringComparison.Ordinal) == true
			|| triple?.Contains("mingw", StringComparison.Ordinal) == true
			|| (triple is null && OperatingSystem.IsWindows());
		var features = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
		if (!string.IsNullOrWhiteSpace(target.Features))
			foreach (var item in target.Features!.Split(',',
				StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
				var name = NormalizeName(item.TrimStart('+', '-'));
				if (name.Length != 0) features[name] = !item.StartsWith('-');
			}
		return new CyberTargetInfo(architecture, cpu, os, pointerBits, endian, windowsAbi, features);
	}

	public static string ArchitectureName(CyberTargetOptions target) => ArchitectureName(target.Triple);

	public static string ArchitectureName(string? triple) {
		if (string.IsNullOrWhiteSpace(triple)) {
			return RuntimeInformation.ProcessArchitecture switch {
				Architecture.X64 => "x64",
				Architecture.X86 => "x86",
				Architecture.Arm64 => "arm64",
				Architecture.Arm => "arm",
				_ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
			};
		}

		var arch = RawArchitecture(triple);
		return arch switch {
			"x86_64" or "x86_64h" or "amd64" => "x64",
			"i386" or "i486" or "i586" or "i686" or "x86" => "x86",
			"aarch64" or "arm64" or "arm64e" => "arm64",
			"arm" or "armv6" or "armv7" or "armv7a" or "armv7l" or
			"thumb" or "thumbv6" or "thumbv6m" or "thumbv7" or "thumbv7a" or "thumbv7m" or "thumbv7em" or "thumbv8m.base" or "thumbv8m.main" => "arm",
			"riscv32" => "riscv32",
			"riscv64" => "riscv64",
			"wasm32" => "wasm32",
			"wasm64" => "wasm64",
			"loongarch32" => "loongarch32",
			"loongarch64" => "loongarch64",
			"mips" or "mipsel" => "mips",
			"mips64" or "mips64el" => "mips64",
			"powerpc" or "powerpcle" or "ppc" or "ppcle" => "ppc",
			"powerpc64" or "powerpc64le" or "ppc64" or "ppc64le" => "ppc64",
			"s390" => "s390",
			"s390x" => "s390x",
			"sparc" => "sparc",
			"sparc64" => "sparc64",
			_ => arch
		};
	}

	public static int PointerBits(string? triple) {
		if (string.IsNullOrWhiteSpace(triple))
			return IntPtr.Size * 8;

		var arch = RawArchitecture(triple);
		if (arch is "x86_64" or "x86_64h" or "amd64" or
			"aarch64" or "arm64" or "arm64e" or
			"riscv64" or "wasm64" or "loongarch64" or
			"mips64" or "mips64el" or
			"powerpc64" or "powerpc64le" or "ppc64" or "ppc64le" or
			"s390x" or "sparc64")
			return 64;

		if (arch is "i386" or "i486" or "i586" or "i686" or "x86" or
			"arm" or "armv6" or "armv7" or "armv7a" or "armv7l" or
			"thumb" or "thumbv6" or "thumbv6m" or "thumbv7" or "thumbv7a" or "thumbv7m" or "thumbv7em" or "thumbv8m.base" or "thumbv8m.main" or
			"riscv32" or "wasm32" or "loongarch32" or
			"mips" or "mipsel" or
			"powerpc" or "powerpcle" or "ppc" or "ppcle" or
			"s390" or "sparc")
			return 32;

		throw new InvalidDataException(
			$"Cannot determine Cyber pointer width for target architecture '{arch}' from LLVM triple '{triple}'. " +
			"Add the architecture to CyberTargetDataModel before compiling so sizeof(usize), arrays, strings and native ABI layout cannot silently use the wrong width.");
	}


	public static string OperatingSystemName(CyberTargetOptions target) {
		var triple = target.Triple?.ToLowerInvariant();
		if (!string.IsNullOrWhiteSpace(triple)) {
			if (triple.Contains("windows") || triple.Contains("mingw") || triple.Contains("msvc")) return "windows";
			// Ordered before linux/apple: both mobile triples contain those substrings.
			if (triple.Contains("android")) return "android";
			if (triple.Contains("-ios") || triple.Contains("-iphoneos") ||
				triple.Contains("-iossimulator")) return "ios";
			if (triple.Contains("linux")) return "linux";
			if (triple.Contains("darwin") || triple.Contains("apple")) return "macos";
			if (triple.Contains("freebsd")) return "freebsd";
			var parts = triple.Split('-', StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length >= 3 && parts[2] is not ("unknown" or "none" or "elf")) return NormalizeName(parts[2]);
			if (parts.Any(part => part is "none" or "elf")) return "freestanding";
		}
		if (target.Freestanding) return "freestanding";
		if (OperatingSystem.IsWindows()) return "windows";
		if (OperatingSystem.IsLinux()) return "linux";
		if (OperatingSystem.IsMacOS()) return "macos";
		if (OperatingSystem.IsFreeBSD()) return "freebsd";
		return "unknown";
	}

	public static string EndianName(CyberTargetOptions target) => EndianName(target, ArchitectureName(target.Triple));

	private static string EndianName(CyberTargetOptions target, string architecture) {
		if (target.Endian is "little" or "big") return target.Endian;
		var raw = string.IsNullOrWhiteSpace(target.Triple) ? architecture : RawArchitecture(target.Triple!);
		if (raw.EndsWith("el", StringComparison.OrdinalIgnoreCase) || raw.EndsWith("le",
			StringComparison.OrdinalIgnoreCase)) return "little";
		if (raw is "s390" or "s390x" or "sparc" or "sparc64" or "mips" or "mips64" or "powerpc" or "powerpc64" or "ppc" or "ppc64") return "big";
		if (architecture is "x64" or "x86" or "arm" or "arm64" or "riscv32" or "riscv64" or "wasm32" or "wasm64" or "loongarch32" or "loongarch64") return "little";
		if (target.Triple is null) return BitConverter.IsLittleEndian ? "little" : "big";
		throw new InvalidDataException($"Cannot infer target endian for architecture '{architecture}'; set target.endian explicitly.");
	}

	internal static string NormalizeName(string value) => value.Trim().TrimStart('.').Replace('-',
		'_').ToLowerInvariant();

	internal static int CpuRank(string value) => NormalizeName(value) switch {
		"i386" => 3, "i486" => 4, "i586" => 5, "i686" => 6,
		"x86_64" => 64, "x86_64_v2" => 65, "x86_64_v3" => 66, "x86_64_v4" => 67,
		_ => -1
	};
	private static string RawArchitecture(string triple) =>
		triple.Trim().ToLowerInvariant().Split('-', StringSplitOptions.RemoveEmptyEntries)[0];
}

/// <summary>Canonical immutable target facts derived once from <see cref="CyberTargetOptions"/>.</summary>
public sealed record CyberTargetInfo(
	string Architecture,
	string Cpu,
	string OperatingSystem,
	int PointerBits,
	string Endian,
	bool UsesWindowsAbi,
	IReadOnlyDictionary<string, bool> ExplicitFeatures) {
	public int PointerBytes => PointerBits / 8;

	public bool FeatureEnabled(string requested) {
		var feature = CyberTargetDataModel.NormalizeName(requested);
		if (ExplicitFeatures.TryGetValue(feature, out var explicitEnabled)) return explicitEnabled;
		if (Architecture == "x64" && feature is "sse" or "sse2") return true;
		if (Architecture == "arm64" && feature is "neon" or "asimd") return true;
		var rank = CyberTargetDataModel.CpuRank(Cpu);
		if (rank >= 65 && feature is "sse3" or "ssse3" or "sse4_1" or "sse4_2" or "popcnt" or "cx16") return true;
		if (rank >= 66 && feature is "avx" or "avx2" or "bmi1" or "bmi2" or "f16c" or "fma" or "lzcnt" or "movbe") return true;
		if (rank >= 67 && feature is "avx512f" or "avx512bw" or "avx512cd" or "avx512dq" or "avx512vl") return true;
		return false;
	}
}
