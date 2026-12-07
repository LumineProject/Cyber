using System.Globalization;
using System.Text;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;

namespace Cyber.Compiler.Interop;

/// <summary>
/// Emits a stable native bridge plus a C++ overload facade for exported Cyber functions.
/// The physical linker symbols are deliberately unique C-compatible bridge names, while
/// C++ consumers call the original Cyber source names and let the C++ compiler overload-resolve.
/// </summary>
public static class CyberNativeExportHeaderGenerator {
	public static IReadOnlyList<string> Emit(CyberProject project, CyberLowModule module) {
		if (project.OutputType != CyberOutputType.Library || !project.Target.IsNativeLlvm)
			return Array.Empty<string>();

		var exports = module.Functions.Where(function => function.IsExported).ToArray();
		var outputDirectory = Path.GetDirectoryName(project.OutputPath)!;
		Directory.CreateDirectory(outputDirectory);
		var cPath = Path.Combine(outputDirectory, project.Name + ".h");
		var cppPath = Path.Combine(outputDirectory, project.Name + ".hpp");
		// Avoid reusing outdated headers if exports were removed since the last build.
		// In particular, a stale facade must never make mobile packaging appear valid.
		if (exports.Length == 0) {
			if (File.Exists(cPath)) File.Delete(cPath);
			if (File.Exists(cppPath)) File.Delete(cppPath);
			return Array.Empty<string>();
		}
		WriteIfChanged(cPath, BuildCHeader(project, exports));
		WriteIfChanged(cppPath, BuildCppHeader(project, exports));
		return new[] { cPath, cppPath };
	}

	private static string BuildCHeader(CyberProject project, IReadOnlyList<CyberLowFunction> exports) {
		var sb = new StringBuilder();
		sb.AppendLine("#pragma once");
		sb.AppendLine("#include <stdint.h>");
		sb.AppendLine("#include <stddef.h>");
		sb.AppendLine();
		EmitApiMacro(sb, project);
		sb.AppendLine();
		sb.AppendLine("#ifdef __cplusplus");
		sb.AppendLine("extern \"C\" {");
		sb.AppendLine("#endif");
		sb.AppendLine();
		foreach (var function in exports)
			EmitRawDeclaration(sb, function);
		sb.AppendLine();
		sb.AppendLine("#ifdef __cplusplus");
		sb.AppendLine("}");
		sb.AppendLine("#endif");
		return sb.ToString();
	}

	private static string BuildCppHeader(CyberProject project, IReadOnlyList<CyberLowFunction> exports) {
		var sb = new StringBuilder();
		sb.AppendLine("#pragma once");
		sb.AppendLine(CultureInfo.InvariantCulture, $"#include \"{project.Name}.h\"");
		sb.AppendLine();
		sb.AppendLine("// C++ source-level facade. These wrappers preserve Cyber names and overloads;");
		sb.AppendLine("// the unique __cyber_export_* bridge symbols remain an implementation detail.");
		sb.AppendLine();

		foreach (var function in exports) {
			var sourceName = function.DebugInfo?.DisplayName;
			if (string.IsNullOrWhiteSpace(sourceName)) continue;
			var parts = sourceName!.Split('.', StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0 || parts.Any(part => !IsCppIdentifier(part))) continue;

			for (var i = 0; i + 1 < parts.Length; i++)
				sb.AppendLine(CultureInfo.InvariantCulture, $"namespace {parts[i]} {{");

			var cppName = parts[^1];
			var parameters = string.Join(", ", function.ParameterTypes.Select((type, index) => $"{CppType(type)} arg{index}"));
			sb.Append(CultureInfo.InvariantCulture,
				$"inline {CppType(function.ReturnType)} {cppName}({parameters}) noexcept {{ ");
			var call = $"{function.Name}({string.Join(", ", Enumerable.Range(0, function.ParameterTypes.Length).Select(i => $"arg{i}"))})";
			if (function.ReturnType == CyberLowType.Void) sb.Append(call).Append("; }");
			else sb.Append("return ").Append(call).Append("; }");
			sb.AppendLine();

			for (var i = parts.Length - 2; i >= 0; i--)
				sb.AppendLine(CultureInfo.InvariantCulture, $"}} // namespace {parts[i]}");
			sb.AppendLine();
		}
		return sb.ToString();
	}

	private static void EmitApiMacro(StringBuilder sb, CyberProject project) {
		if (project.Target.NativeLibraryKind != CyberNativeLibraryKind.Shared) {
			sb.AppendLine("#define CYBER_NATIVE_API");
			return;
		}

		sb.AppendLine("#if defined(_WIN32) || defined(__CYGWIN__)");
		sb.AppendLine("#  if defined(CYBER_NATIVE_BUILD)");
		sb.AppendLine("#    define CYBER_NATIVE_API __declspec(dllexport)");
		sb.AppendLine("#  else");
		sb.AppendLine("#    define CYBER_NATIVE_API __declspec(dllimport)");
		sb.AppendLine("#  endif");
		sb.AppendLine("#elif defined(__GNUC__) || defined(__clang__)");
		sb.AppendLine("#  define CYBER_NATIVE_API __attribute__((visibility(\"default\")))");
		sb.AppendLine("#else");
		sb.AppendLine("#  define CYBER_NATIVE_API");
		sb.AppendLine("#endif");
	}

	private static void EmitRawDeclaration(StringBuilder sb, CyberLowFunction function) {
		var parameters = function.ParameterTypes.Length == 0
			? "void"
			: string.Join(", ", function.ParameterTypes.Select((type, index) => $"{CType(type)} arg{index}"));
		sb.AppendLine(CultureInfo.InvariantCulture,
			$"CYBER_NATIVE_API {CType(function.ReturnType)} {function.Name}({parameters});");
	}

	private static string CType(CyberLowType type) => type switch {
		CyberLowType.Void => "void",
		CyberLowType.Bool => "uint8_t",
		CyberLowType.I8 => "int8_t",
		CyberLowType.I16 => "int16_t",
		CyberLowType.I32 => "int32_t",
		CyberLowType.I64 => "int64_t",
		CyberLowType.U8 => "uint8_t",
		CyberLowType.U16 => "uint16_t",
		CyberLowType.U32 => "uint32_t",
		CyberLowType.U64 => "uint64_t",
		CyberLowType.F32 => "float",
		CyberLowType.F64 => "double",
		CyberLowType.Isize => "intptr_t",
		CyberLowType.Usize => "uintptr_t",
		CyberLowType.Ptr => "void*",
		_ => "void*"
	};

	private static string CppType(CyberLowType type) => CType(type);

	private static bool IsCppIdentifier(string value) {
		if (value.Length == 0 || !(value[0] == '_' || char.IsLetter(value[0]))) return false;
		return value.Skip(1).All(ch => ch == '_' || char.IsLetterOrDigit(ch));
	}

	private static void WriteIfChanged(string path, string content) {
		if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal)) return;
		File.WriteAllText(path, content);
	}
}
