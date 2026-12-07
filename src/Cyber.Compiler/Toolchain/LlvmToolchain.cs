using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Cyber.Compiler.Project;
using Cyber.Compiler.Infrastructure;

namespace Cyber.Compiler.Toolchain;

public sealed record LlvmToolchainResult(bool Success, int ExitCode, string Tool, string StandardOutput,
	string StandardError);

/// <summary>
/// Native LLVM toolchain driver. Cyber emits LLVM IR; clang performs target
/// code generation and final linking while llvm-ar/ar creates static archives.
/// The driver deliberately keeps all platform/linker choices in .cyberproj so
/// freestanding and hosted builds use the same frontend and Low IR pipeline.
/// </summary>
public static class LlvmToolchain {
	public static LlvmToolchainResult Compile(CyberProject project, string llvmIrPath,
		IReadOnlyList<string>? packageLinkInputs = null, CancellationToken cancellationToken = default) =>
		Compile(project, new[] { llvmIrPath }, packageLinkInputs, cancellationToken);

	public static LlvmToolchainResult Compile(CyberProject project, IReadOnlyList<string> llvmIrPaths,
		IReadOnlyList<string>? packageLinkInputs = null, CancellationToken cancellationToken = default) {
		if (llvmIrPaths.Count == 0)
			throw new ArgumentException("At least one Cyber LLVM compilation unit is required.", nameof(llvmIrPaths));
		if (!project.Target.IsNativeLlvm)
			throw new InvalidOperationException("LLVM toolchain can only compile native/llvm targets.");

		Directory.CreateDirectory(Path.GetDirectoryName(project.OutputPath)!);
		Directory.CreateDirectory(project.IntermediateDirectory);
		if (project.Link.MapFile is not null)
			Directory.CreateDirectory(Path.GetDirectoryName(project.Link.MapFile)!);

		var clang = project.Target.LlvmTool
			?? Environment.GetEnvironmentVariable("CYBER_LLVM_TOOL")
			?? "clang";

		var assembly = CompileAssemblySources(project, clang, cancellationToken);
		if (!assembly.Result.Success) return assembly.Result;

		var interop = CompileCInteropSources(project, clang, cancellationToken);
		if (!interop.Result.Success)
			return interop.Result with {
				StandardOutput = JoinOutput(assembly.Result.StandardOutput, interop.Result.StandardOutput),
				StandardError = JoinOutput(assembly.Result.StandardError, interop.Result.StandardError)
			};

		// Compile each Cyber LLVM translation unit to a separately cached object. This is the
		// native incremental boundary for Cyber source files: changing src/a.cyber does not
		// make clang regenerate machine code for unchanged src/b.cyber.
		var cyberObjectsArray = new CachedObjectResult[llvmIrPaths.Count];
		var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1,
			Math.Min(Environment.ProcessorCount, 8)), CancellationToken = cancellationToken };
		Parallel.For(0, llvmIrPaths.Count, parallelOptions, i =>
			cyberObjectsArray[i] = CompileCyberLlvmObject(project, llvmIrPaths[i], clang, i, cancellationToken));
		var cyberObjects = cyberObjectsArray.ToList();
		var cyberStdout = string.Join(Environment.NewLine,
			cyberObjects.Select(item => item.Result.StandardOutput).Where(text => !string.IsNullOrWhiteSpace(text)));
		var cyberStderr = string.Join(Environment.NewLine,
			cyberObjects.Select(item => item.Result.StandardError).Where(text => !string.IsNullOrWhiteSpace(text)));
		var failedCyber = cyberObjects.FirstOrDefault(item => !item.Result.Success);
		if (failedCyber is not null)
			return failedCyber.Result with {
				StandardOutput = JoinOutput(JoinOutput(assembly.Result.StandardOutput, interop.Result.StandardOutput),
					cyberStdout),
				StandardError = JoinOutput(JoinOutput(assembly.Result.StandardError, interop.Result.StandardError),
					cyberStderr)
			};

		var additionalNativeObjects = assembly.Objects.Concat(interop.Objects).ToArray();
		var allObjects = cyberObjects.Select(item => item.ObjectPath).Concat(additionalNativeObjects).ToArray();
		var prebuildStdout = JoinOutput(JoinOutput(assembly.Result.StandardOutput, interop.Result.StandardOutput),
			cyberStdout);
		var prebuildStderr = JoinOutput(JoinOutput(assembly.Result.StandardError, interop.Result.StandardError),
			cyberStderr);

		if (project.OutputType == CyberOutputType.Library &&
			project.Target.NativeLibraryKind == CyberNativeLibraryKind.Object) {
			if (additionalNativeObjects.Length != 0 || cyberObjects.Count != 1) {
				return new LlvmToolchainResult(
					false,
					-1,
					clang,
					prebuildStdout,
					"Native object-library output requires exactly one Cyber LLVM unit and no additional assembly/C/C++ sources. Use libraryKind='static'/'shared' for multi-file incremental projects.");
			}

			CopyIfChanged(cyberObjects[0].ObjectPath, project.OutputPath);
			return new LlvmToolchainResult(true, 0, clang,
				JoinOutput(prebuildStdout, cyberObjects[0].Reused ? "[incremental] object output unchanged" : string.Empty),
				prebuildStderr);
		}

		if (project.OutputType == CyberOutputType.Library &&
			project.Target.NativeLibraryKind == CyberNativeLibraryKind.Static) {
			var staticResult = ArchiveStaticLibrary(project, clang, allObjects, cancellationToken);
			return staticResult with {
				StandardOutput = JoinOutput(prebuildStdout, staticResult.StandardOutput),
				StandardError = JoinOutput(prebuildStderr, staticResult.StandardError)
			};
		}

		var directLink = project.Link.Driver == "direct";
		var linker = project.Link.Tool ?? (directLink ? "ld.lld"
			: project.CInterop.Sources.Any(IsCppSource)
				? project.CInterop.ClangCppTool ?? Environment.GetEnvironmentVariable("CYBER_CXX_TOOL") ?? "clang++"
				: clang);
		var arguments = directLink ? new List<string>() : BuildClangPrefix(project);
		if (!directLink) {
			arguments.Add("-x");
			arguments.Add("none");
		}
		arguments.AddRange(allObjects);

		if (project.OutputType == CyberOutputType.Library &&
			project.Target.NativeLibraryKind == CyberNativeLibraryKind.Shared) {
			arguments.Add(directLink ? "-shared" : IsMacTarget(project.Target) ? "-dynamiclib" : "-shared");
			if (!directLink) AppendWindowsImportLibraryOption(project, arguments);
		}

		if (!directLink && (project.Link.NoStandardLibrary ?? project.Target.Freestanding))
			arguments.Add("-nostdlib");

		AppendLinkOptions(project, arguments, packageLinkInputs, directLink);
		if (project.Optimization == CyberOptimizationLevel.Debug && UsesCodeViewDebug(project.Target))
			arguments.Add("-Wl,/DEBUG:FULL");

		arguments.Add("-o");
		arguments.Add(project.OutputPath);

		var linkFingerprint = BuildLinkFingerprint(linker, arguments, allObjects, packageLinkInputs, project);
		var linkFingerprintPath = Path.Combine(project.IntermediateDirectory, project.Name + ".link.fingerprint");
		LlvmToolchainResult final;
		if (CacheMatches(linkFingerprintPath, linkFingerprint) && File.Exists(project.OutputPath)) {
			final = new LlvmToolchainResult(true, 0, linker, "[incremental] link output reused", string.Empty);
		} else {
			final = Run(linker, arguments, "LLVM/clang", cancellationToken);
			if (final.Success) WriteFingerprint(linkFingerprintPath, linkFingerprint);
		}
		if (final.Success && project.Link.Formats.Count != 0) {
			var images = ConvertFirmwareImages(project, cancellationToken);
			final = final with {
				Success = images.Success,
				ExitCode = images.Success ? final.ExitCode : images.ExitCode,
				StandardOutput = JoinOutput(final.StandardOutput, images.StandardOutput),
				StandardError = JoinOutput(final.StandardError, images.StandardError)
			};
		}
		return final with {
			StandardOutput = JoinOutput(prebuildStdout, final.StandardOutput),
			StandardError = JoinOutput(prebuildStderr, final.StandardError)
		};
	}

	private static LlvmToolchainResult ConvertFirmwareImages(CyberProject project,
		CancellationToken cancellationToken) {
		if (!project.OutputPath.EndsWith(".elf", StringComparison.OrdinalIgnoreCase))
			return new(false, -1, "objcopy", string.Empty,
				"Firmware output conversion requires the native executable output path to end in .elf.");
		var tool = project.Link.ObjcopyTool ?? "llvm-objcopy";
		foreach (var format in project.Link.Formats) {
			if (format == "elf") continue;
			var converted = Path.ChangeExtension(project.OutputPath, "." + format);
			if (File.Exists(converted) && File.GetLastWriteTimeUtc(converted) >= File.GetLastWriteTimeUtc(project.OutputPath))
				continue;
			var result = Run(tool, ["-O", format == "bin" ? "binary" : "ihex", project.OutputPath, converted],
				"firmware objcopy", cancellationToken);
			if (!result.Success) return result;
			if (!File.Exists(converted))
				return new(false, -1, tool, result.StandardOutput, $"objcopy did not create {converted}");
		}
		return new(true, 0, tool, string.Empty, string.Empty);
	}

	private sealed record CachedObjectResult(LlvmToolchainResult Result, string ObjectPath, bool Reused);

	private static CachedObjectResult CompileCyberLlvmObject(CyberProject project, string llvmIrPath, string clang,
		int unitIndex, CancellationToken cancellationToken) {
		var objectExtension = IsWindowsTarget(project.Target) ? ".obj" : ".o";
		var stem = new string(Path.GetFileNameWithoutExtension(llvmIrPath).Select(ch => char.IsAsciiLetterOrDigit(ch) ||
			ch is '_' or '-' ? ch : '_').ToArray());
		if (string.IsNullOrWhiteSpace(stem)) stem = project.Name + ".cyber" + unitIndex.ToString("D3",
			CultureInfo.InvariantCulture);
		var objectPath = Path.Combine(project.IntermediateDirectory, stem + objectExtension);
		var fingerprintPath = objectPath + ".fingerprint";
		var arguments = BuildClangPrefix(project);
		arguments.Add("-x");
		arguments.Add("ir");
		arguments.Add(llvmIrPath);
		arguments.Add("-c");
		if (project.OutputType == CyberOutputType.Library
			&& !IsWindowsTarget(project.Target))
			arguments.Add("-fPIC");
		arguments.Add("-o");
		arguments.Add(objectPath);

		var fingerprint = FingerprintText("cyber-llvm-object-v2", CyberToolIdentity.Get(clang), string.Join("\0",
			arguments), HashFile(llvmIrPath));
		if (File.Exists(objectPath) && CacheMatches(fingerprintPath, fingerprint))
			return new CachedObjectResult(new LlvmToolchainResult(true, 0, clang,
				"[incremental] Cyber LLVM object reused", string.Empty), objectPath, true);

		var result = Run(clang, arguments, "LLVM/clang", cancellationToken);
		if (result.Success) WriteFingerprint(fingerprintPath, fingerprint);
		return new CachedObjectResult(result, objectPath, false);
	}

	private static LlvmToolchainResult ArchiveStaticLibrary(CyberProject project, string clang,
		IReadOnlyList<string> objects, CancellationToken cancellationToken) {
		var archiver = project.Target.ArchiverTool
			?? Environment.GetEnvironmentVariable("CYBER_LLVM_AR")
			?? "llvm-ar";
		var archiveArgs = new List<string> { "rcs", project.OutputPath };
		archiveArgs.AddRange(objects);
		var fingerprint = FingerprintText(
			"cyber-static-link-v2",
			CyberToolIdentity.Get(archiver),
			string.Join("\0", archiveArgs),
			string.Join("|", objects.Select(FileStamp)));
		var fingerprintPath = Path.Combine(project.IntermediateDirectory, project.Name + ".archive.fingerprint");
		if (File.Exists(project.OutputPath) && CacheMatches(fingerprintPath, fingerprint))
			return new LlvmToolchainResult(true, 0, archiver, "[incremental] static archive reused", string.Empty);

		var archiveResult = Run(archiver, archiveArgs, "LLVM archiver", cancellationToken);
		if (archiveResult.Success) WriteFingerprint(fingerprintPath, fingerprint);
		return archiveResult with { Tool = $"{clang} + {archiver}" };
	}

	private static (LlvmToolchainResult Result,
		IReadOnlyList<string> Objects) CompileCInteropSources(CyberProject project, string clang,
		CancellationToken cancellationToken) {
		if (project.CInterop.Sources.Count == 0)
			return (new LlvmToolchainResult(true, 0, clang, string.Empty, string.Empty), Array.Empty<string>());

		Directory.CreateDirectory(project.IntermediateDirectory);
		var objects = new List<string>();
		var stdout = string.Empty;
		var stderr = string.Empty;
		var objectExtension = IsWindowsTarget(project.Target) ? ".obj" : ".o";

		for (var i = 0; i < project.CInterop.Sources.Count; i++) {
			var source = project.CInterop.Sources[i];
			var cpp = IsCppSource(source);
			var tool = cpp
				? project.CInterop.ClangCppTool ?? Environment.GetEnvironmentVariable("CYBER_CXX_TOOL") ?? "clang++"
				: project.CInterop.ClangTool ?? project.Target.LlvmTool ?? Environment.GetEnvironmentVariable("CYBER_LLVM_TOOL") ?? clang;
			var args = BuildClangPrefix(project);
			args.Add("-x");
			args.Add(cpp ? "c++" : "c");
			args.Add("-std=" + (cpp ? project.CInterop.CppStandard : project.CInterop.CStandard));
			foreach (var includePath in EffectiveInteropIncludePaths(project)) {
				args.Add("-I");
				args.Add(includePath);
			}
			foreach (var define in project.CInterop.Defines)
				args.Add("-D" + define);
			args.AddRange(project.CInterop.Arguments);
			if (project.OutputType == CyberOutputType.Library
				&& !IsWindowsTarget(project.Target))
				args.Add("-fPIC");
			var stem = new string(Path.GetFileNameWithoutExtension(source).Select(ch => char.IsAsciiLetterOrDigit(ch) ||
				ch == '_' ? ch : '_').ToArray());
			var output = Path.Combine(project.IntermediateDirectory, $"cinterop-{i:D2}-{stem}{objectExtension}");
			var dependencyPath = output + ".d";
			args.Add("-MMD");
			args.Add("-MF");
			args.Add(dependencyPath);
			args.Add(source);
			args.Add("-c");
			args.Add("-o");
			args.Add(output);

			var fingerprintPath = output + ".fingerprint";
			var fingerprint = FingerprintText("cinterop-object-v2", CyberToolIdentity.Get(tool), string.Join("\0",
				args), HashFile(source));
			if (File.Exists(output) && CacheMatches(fingerprintPath, fingerprint) &&
				DependenciesAreFresh(dependencyPath, output, project.ProjectDirectory)) {
				stdout = JoinOutput(stdout, $"[incremental] C/C++ object reused: {Path.GetFileName(source)}");
				objects.Add(output);
				continue;
			}

			var compile = Run(tool, args, cpp ? "C++/clang" : "C/clang", cancellationToken);
			stdout = JoinOutput(stdout, compile.StandardOutput);
			stderr = JoinOutput(stderr, compile.StandardError);
			if (!compile.Success)
				return (compile with { StandardOutput = stdout, StandardError = stderr }, objects);
			WriteFingerprint(fingerprintPath, fingerprint);
			objects.Add(output);
		}

		return (new LlvmToolchainResult(true, 0, clang, stdout, stderr), objects);
	}

	private static IEnumerable<string> EffectiveInteropIncludePaths(CyberProject project) {
		var seen = new HashSet<string>(CyberPath.Comparer);
		foreach (var includePath in project.CInterop.IncludePaths)
			if (Directory.Exists(includePath) && seen.Add(Path.GetFullPath(includePath)))
				yield return Path.GetFullPath(includePath);
		var vulkanSdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
		if (!string.IsNullOrWhiteSpace(vulkanSdk)) {
			var include = Path.Combine(vulkanSdk, "Include");
			if (Directory.Exists(include) && seen.Add(Path.GetFullPath(include)))
				yield return Path.GetFullPath(include);
		}
	}

	private static bool IsCppSource(string path) => Path.GetExtension(path).ToLowerInvariant() is ".cc" or ".cpp" or ".cxx" or ".c++";

	private static (LlvmToolchainResult Result,
		IReadOnlyList<string> Objects) CompileAssemblySources(CyberProject project, string clang,
		CancellationToken cancellationToken) {
		if (project.Link.AssemblySources.Count == 0)
			return (new LlvmToolchainResult(true, 0, clang, string.Empty, string.Empty), Array.Empty<string>());

		Directory.CreateDirectory(project.IntermediateDirectory);
		var objects = new List<string>();
		var stdout = string.Empty;
		var stderr = string.Empty;
		var objectExtension = IsWindowsTarget(project.Target) ? ".obj" : ".o";
		for (var i = 0; i < project.Link.AssemblySources.Count; i++) {
			var source = project.Link.AssemblySources[i];
			if (!AssemblySourceApplies(project, source))
				continue;

			var args = BuildClangPrefix(project);
			var extension = Path.GetExtension(source.Path);
			args.Add("-x");
			args.Add(string.Equals(extension, ".S", StringComparison.Ordinal)
				? "assembler-with-cpp"
				: "assembler");
			args.AddRange(source.Arguments);
			if (project.OutputType == CyberOutputType.Library
				&& !IsWindowsTarget(project.Target))
				args.Add("-fPIC");
			args.Add(source.Path);
			args.Add("-c");
			var stem = new string(Path.GetFileNameWithoutExtension(source.Path).Select(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());
			var output = Path.Combine(project.IntermediateDirectory, $"asm-{i:D2}-{stem}{objectExtension}");
			args.Add("-o");
			args.Add(output);
			var fingerprintPath = output + ".fingerprint";
			var fingerprint = FingerprintText("assembly-object-v2", CyberToolIdentity.Get(clang), string.Join("\0",
				args), HashFile(source.Path));
			if (File.Exists(output) && CacheMatches(fingerprintPath, fingerprint)) {
				stdout = JoinOutput(stdout, $"[incremental] assembly object reused: {Path.GetFileName(source.Path)}");
				objects.Add(output);
				continue;
			}
			var compile = Run(clang, args, "LLVM assembler", cancellationToken);
			stdout = JoinOutput(stdout, compile.StandardOutput);
			stderr = JoinOutput(stderr, compile.StandardError);
			if (!compile.Success)
				return (compile with { StandardOutput = stdout, StandardError = stderr }, objects);
			WriteFingerprint(fingerprintPath, fingerprint);
			objects.Add(output);
		}

		return (new LlvmToolchainResult(true, 0, clang, stdout, stderr), objects);
	}

	private static bool AssemblySourceApplies(CyberProject project, CyberAssemblySource source) {
		var target = CyberTargetDataModel.Resolve(project.Target);
		var arch = target.Architecture;
		var cpu = target.Cpu;
		var os = target.OperatingSystem;

		if (source.Architectures.Count != 0
			&& !source.Architectures.Any(requested => TargetSelectorMatches(requested, arch, cpu)))
			return false;
		if (source.OperatingSystems.Count != 0
			&& !source.OperatingSystems.Any(requested => OperatingSystemSelectorMatches(requested, os)))
			return false;
		if (!string.IsNullOrWhiteSpace(source.Cpu)
			&& !string.Equals(NormalizeTargetName(source.Cpu!), cpu, StringComparison.OrdinalIgnoreCase))
			return false;
		if (!string.IsNullOrWhiteSpace(source.MinimumCpu)
			&& !MinimumCpuSatisfied(source.MinimumCpu!, arch, cpu))
			return false;
		if (source.RequiredTargetFeatures.Any(feature => !target.FeatureEnabled(feature)))
			return false;
		if (source.RequiredProjectFeatures.Any(feature => !project.FeatureEnabled(feature)))
			return false;
		return true;
	}

	private static bool OperatingSystemSelectorMatches(string requested, string actual) {
		var value = NormalizeTargetName(requested);
		if (value is "none" or "baremetal" or "bare_metal") value = "freestanding";
		return string.Equals(value, actual, StringComparison.OrdinalIgnoreCase);
	}

	private static bool TargetSelectorMatches(string requested, string arch, string cpu) {
		var value = NormalizeTargetName(requested);
		if (value is "i386" or "i486" or "i586" or "i686" or "x86_64_v2" or "x86_64_v3" or "x86_64_v4")
			return string.Equals(value, cpu, StringComparison.OrdinalIgnoreCase);
		value = value switch {
			"x86_64" or "amd64" => "x64",
			"aarch64" => "arm64",
			_ => value
		};
		return string.Equals(value, arch, StringComparison.OrdinalIgnoreCase);
	}

	private static bool MinimumCpuSatisfied(string requested, string arch, string cpu) {
		var need = CpuRank(requested);
		var actual = CpuRank(cpu);
		if (need >= 0 && actual >= 0) return actual >= need;
		if (need >= 0 && arch == "x64" && need <= 64) return true;
		return string.Equals(NormalizeTargetName(requested), cpu, StringComparison.OrdinalIgnoreCase);
	}

	private static int CpuRank(string value) => NormalizeTargetName(value) switch {
		"i386" => 3,
		"i486" => 4,
		"i586" => 5,
		"i686" => 6,
		"x86_64" or "x64" or "amd64" => 64,
		"x86_64_v2" => 65,
		"x86_64_v3" => 66,
		"x86_64_v4" => 67,
		_ => -1
	};

	private static string NormalizeTargetName(string value) =>
		value.Trim().TrimStart('.').Replace('-', '_').ToLowerInvariant();

	private static List<string> BuildClangPrefix(CyberProject project) {
		var arguments = new List<string>();
		if (!string.IsNullOrWhiteSpace(project.Target.Sysroot)) {
			arguments.Add("--sysroot=" + project.Target.Sysroot);
		}
		if (!string.IsNullOrWhiteSpace(project.Target.Triple)) {
			arguments.Add("-target");
			arguments.Add(project.Target.Triple!);
		}
		if (!string.IsNullOrWhiteSpace(project.Target.Cpu)) {
			arguments.Add("-Xclang");
			arguments.Add("-target-cpu");
			arguments.Add("-Xclang");
			arguments.Add(project.Target.Cpu!);
		}
		if (!string.IsNullOrWhiteSpace(project.Target.Features)) {
			foreach (var feature in project.Target.Features!.Split(',',
				StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
				var normalizedFeature = feature.StartsWith('+') || feature.StartsWith('-') ? feature : "+" + feature;
				arguments.Add("-Xclang");
				arguments.Add("-target-feature");
				arguments.Add("-Xclang");
				arguments.Add(normalizedFeature);
			}
		}

		arguments.Add("-Wno-override-module");
		arguments.Add(project.Optimization == CyberOptimizationLevel.Release ? "-O2" : "-O0");
		if (project.Optimization == CyberOptimizationLevel.Debug) {
			arguments.Add("-g");
			arguments.Add("-fno-omit-frame-pointer");
			arguments.Add("-fstandalone-debug");
			if (UsesCodeViewDebug(project.Target))
				arguments.Add("-gcodeview");
		}
		if (project.Target.Freestanding)
			arguments.Add("-ffreestanding");
		var codegen = project.Target.Codegen;
		if (codegen.NoRedZone) arguments.Add("-mno-red-zone");
		if (codegen.FramePointer && project.Optimization != CyberOptimizationLevel.Debug) arguments.Add("-fno-omit-frame-pointer");
		if (codegen.NoBuiltins) arguments.Add("-fno-builtin");
		if (codegen.CodeModel != "default") arguments.Add("-mcmodel=" + codegen.CodeModel);
		switch (codegen.RelocationModel) {
			case "static": arguments.Add("-fno-pic");
			break;
			case "pic": arguments.Add("-fPIC");
			break;
			case "pie": arguments.Add("-fPIE");
			break;
		}
		if (codegen.FunctionSections) arguments.Add("-ffunction-sections");
		if (codegen.DataSections) arguments.Add("-fdata-sections");
		switch (codegen.StackProtector) {
			case "default":
				if (project.Target.Freestanding) arguments.Add("-fno-stack-protector");
				break;
			case "off": arguments.Add("-fno-stack-protector");
			break;
			case "basic": arguments.Add("-fstack-protector");
			break;
			case "strong": arguments.Add("-fstack-protector-strong");
			break;
			case "all": arguments.Add("-fstack-protector-all");
			break;
		}
		if (codegen.NoUnwindTables) {
			arguments.Add("-fno-unwind-tables");
			arguments.Add("-fno-asynchronous-unwind-tables");
		}
		return arguments;
	}

	private static void AppendLinkOptions(CyberProject project, List<string> arguments,
		IReadOnlyList<string>? packageLinkInputs, bool directLink) {
		if (packageLinkInputs is not null)
			arguments.AddRange(packageLinkInputs);

		foreach (var searchPath in project.Link.SearchPaths) {
			arguments.Add("-L");
			arguments.Add(searchPath);
		}

		foreach (var library in project.Link.Libraries) {
			if (LooksLikeLibraryPath(library)) {
				var path = Path.IsPathRooted(library)
					? library
					: Path.GetFullPath(Path.Combine(project.ProjectDirectory, library));
				arguments.Add(path);
			} else {
				arguments.Add("-l" + library);
			}
		}

		if (project.Target.Freestanding) {
			var entrySymbol = project.Link.EntrySymbol ?? project.Target.EntrySymbol;
			if (directLink) {
				arguments.Add("-e");
				arguments.Add(entrySymbol);
			} else arguments.Add("-Wl,-e," + entrySymbol);
		}

		var scriptText = project.Link.Script ?? project.Target.LinkerScript;
		if (!string.IsNullOrWhiteSpace(scriptText)) {
			var script = Path.IsPathRooted(scriptText)
				? scriptText
				: Path.GetFullPath(Path.Combine(project.ProjectDirectory, scriptText));
			if (directLink) {
				arguments.Add("-T");
				arguments.Add(script);
			} else arguments.Add("-Wl,-T," + script);
		}
		if (project.Link.MapFile is not null) {
			if (directLink) arguments.Add("-Map=" + project.Link.MapFile);
			else arguments.Add("-Wl,-Map," + project.Link.MapFile);
		}
		arguments.AddRange(project.Link.Arguments);
	}

	private static bool LooksLikeLibraryPath(string value) {
		if (value.Contains('/') || value.Contains('\\')) return true;
		var extension = Path.GetExtension(value);
		return extension.Equals(".a", StringComparison.OrdinalIgnoreCase)
			|| extension.Equals(".lib", StringComparison.OrdinalIgnoreCase)
			|| extension.Equals(".so", StringComparison.OrdinalIgnoreCase)
			|| extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase)
			|| extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
			|| extension.Equals(".o", StringComparison.OrdinalIgnoreCase)
			|| extension.Equals(".obj", StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsWindowsTarget(CyberTargetOptions target) =>
		target.Triple?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
		|| (target.Triple is null && OperatingSystem.IsWindows());

	private static bool IsMacTarget(CyberTargetOptions target) =>
		target.Triple?.Contains("darwin", StringComparison.OrdinalIgnoreCase) == true
		|| target.Triple?.Contains("apple", StringComparison.OrdinalIgnoreCase) == true
		|| (target.Triple is null && OperatingSystem.IsMacOS());

	private static void AppendWindowsImportLibraryOption(CyberProject project, List<string> arguments) {
		if (!IsWindowsTarget(project.Target) || project.Target.NativeLibraryKind != CyberNativeLibraryKind.Shared)
			return;
		var directory = Path.GetDirectoryName(project.OutputPath)!;
		var importLibrary = Path.Combine(directory, project.Name + ".lib");
		var triple = project.Target.Triple?.ToLowerInvariant() ?? string.Empty;
		if (triple.Contains("mingw", StringComparison.Ordinal) || triple.Contains("windows-gnu",
			StringComparison.Ordinal))
			arguments.Add("-Wl,--out-implib," + importLibrary);
		else
			arguments.Add("-Wl,/implib:" + importLibrary);
	}

	private static bool UsesCodeViewDebug(CyberTargetOptions target) {
		if (!IsWindowsTarget(target)) return false;
		var triple = target.Triple?.ToLowerInvariant();
		return triple is null || (!triple.Contains("mingw", StringComparison.Ordinal) && !triple.Contains("windows-gnu",
			StringComparison.Ordinal));
	}

	private static string BuildLinkFingerprint(
		string linker,
		IReadOnlyList<string> arguments,
		IReadOnlyList<string> objects,
		IReadOnlyList<string>? packageLinkInputs,
		CyberProject project) {
		var inputs = new List<string>();
		inputs.AddRange(objects.Select(FileStamp));
		if (packageLinkInputs is not null) inputs.AddRange(packageLinkInputs.Select(FileStamp));
		foreach (var library in project.Link.Libraries) {
			if (!LooksLikeLibraryPath(library)) continue;
			var path = Path.IsPathRooted(library)
				? library
				: Path.GetFullPath(Path.Combine(project.ProjectDirectory, library));
			inputs.Add(FileStamp(path));
		}
		var script = project.Link.Script ?? project.Target.LinkerScript;
		if (!string.IsNullOrWhiteSpace(script))
			inputs.Add(FileStamp(Path.IsPathRooted(script) ? script : Path.Combine(project.ProjectDirectory, script)));
		return FingerprintText("cyber-link-v3", CyberToolIdentity.Get(linker), string.Join("\0", arguments),
			string.Join("|", inputs));
	}

	private static string FingerprintText(params string[] parts) {
		var bytes = Encoding.UTF8.GetBytes(string.Join("\u001f", parts));
		return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
	}

	private static string HashFile(string path) {
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
	}

	private static string FileStamp(string path) {
		try {
			var full = Path.GetFullPath(path);
			return $"{full}|{HashFile(full)}";
		} catch {
			return Path.GetFullPath(path) + "|missing";
		}
	}

	private static bool CacheMatches(string path, string fingerprint) {
		try {
			return File.Exists(path)
				&& string.Equals(File.ReadAllText(path).Trim(), fingerprint, StringComparison.Ordinal);
		} catch (IOException) {
			return false;
		}
	}

	private static void WriteFingerprint(string path, string fingerprint) {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, fingerprint + Environment.NewLine);
		} catch (IOException) {
			// Incremental metadata is an optimization only. A successful build must not
			// become a failure because a sidecar cache file could not be written.
		}
	}

	private static void CopyIfChanged(string source, string destination) {
		Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
		if (File.Exists(destination)) {
			try {
				var sourceInfo = new FileInfo(source);
				var destinationInfo = new FileInfo(destination);
				if (sourceInfo.Length == destinationInfo.Length
					&& string.Equals(HashFile(source), HashFile(destination), StringComparison.Ordinal))
					return;
			} catch (IOException) {
			}
		}
		File.Copy(source, destination, overwrite: true);
	}

	private static bool DependenciesAreFresh(string dependencyFile, string objectFile, string baseDirectory) {
		if (!File.Exists(dependencyFile) || !File.Exists(objectFile)) return false;
		DateTime objectTime;
		try {
			objectTime = File.GetLastWriteTimeUtc(objectFile);
		} catch (IOException) {
			return false;
		}

		string text;
		try {
			text = File.ReadAllText(dependencyFile);
		} catch (IOException) {
			return false;
		}
		text = text.Replace("\\\r\n", " ", StringComparison.Ordinal)
				   .Replace("\\\n", " ", StringComparison.Ordinal);
		var separator = text.IndexOf(": ", StringComparison.Ordinal);
		if (separator < 0) separator = text.IndexOf(":\t", StringComparison.Ordinal);
		if (separator < 0) return false;
		var dependencies = SplitMakeDependencyWords(text[(separator + 1)..]);
		if (dependencies.Count == 0) return false;
		foreach (var dependency in dependencies) {
			var candidate = Path.IsPathRooted(dependency)
				? dependency
				: Path.GetFullPath(Path.Combine(baseDirectory, dependency));
			try {
				if (!File.Exists(candidate) || File.GetLastWriteTimeUtc(candidate) > objectTime)
					return false;
			} catch (IOException) {
				return false;
			}
		}
		return true;
	}

	private static List<string> SplitMakeDependencyWords(string text) {
		var result = new List<string>();
		var current = new StringBuilder();
		var escaped = false;
		foreach (var ch in text) {
			if (escaped) {
				// Make dependency files escape spaces, '#', and backslashes with '\\'.
				// Preserve a Windows path separator when it is not escaping whitespace.
				if (char.IsWhiteSpace(ch) || ch is '#' or '\\') current.Append(ch);
				else {
					current.Append('\\');
					current.Append(ch);
				}
				escaped = false;
				continue;
			}
			if (ch == '\\') {
				escaped = true;
				continue;
			}
			if (char.IsWhiteSpace(ch)) {
				if (current.Length != 0) {
					result.Add(current.ToString());
					current.Clear();
				}
				continue;
			}
			current.Append(ch);
		}
		if (escaped) current.Append('\\');
		if (current.Length != 0) result.Add(current.ToString());
		return result;
	}

	private static LlvmToolchainResult Run(string tool, IEnumerable<string> arguments, string role,
		CancellationToken cancellationToken) {
		try {
			var result = CyberProcessRunner.Run(tool, arguments, Environment.CurrentDirectory, TimeSpan.FromMinutes(10),
				cancellationToken: cancellationToken);
			if (result.TimedOut)
				return new LlvmToolchainResult(false, -1, tool, result.StandardOutput,
					$"{role} '{tool}' timed out after 10 minutes.\n{result.StandardError}".Trim());
			return new LlvmToolchainResult(result.ExitCode == 0, result.ExitCode, tool, result.StandardOutput,
				result.StandardError);
		} catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) {
			return new LlvmToolchainResult(false, -1, tool, string.Empty,
				$"{role} '{tool}' was not found or could not be started: {ex.Message}. Configure target.llvmTool/target.archiverTool or CYBER_LLVM_TOOL/CYBER_LLVM_AR.");
		}
	}

	private static string JoinOutput(string first, string second) {
		if (string.IsNullOrWhiteSpace(first)) return second;
		if (string.IsNullOrWhiteSpace(second)) return first;
		return first.TrimEnd() + Environment.NewLine + second;
	}
}
