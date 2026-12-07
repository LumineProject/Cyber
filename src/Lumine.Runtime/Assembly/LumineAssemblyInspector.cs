using System.Text;

namespace Lumine;

public static class LumineAssemblyInspector {
	public static string Inspect(LumineAssembly assembly) {
		var sb = new StringBuilder();
		sb.AppendLine($"{assembly.Name}, Version={assembly.Version}, Kind={assembly.Kind}");
		sb.AppendLine($"ABI: ptr={assembly.Abi.PointerSize * 8}-bit, endian={assembly.Abi.Endian}, layout=v{assembly.Abi.LayoutVersion}");
		sb.AppendLine($"     string={assembly.Abi.StringAbi}, gc={assembly.Abi.GcAbi}, error={assembly.Abi.ErrorAbi}, call={assembly.Abi.CallingConvention}");
		sb.AppendLine($"Location: {assembly.Location ?? "<memory>"}");
		sb.AppendLine($"Entry: {(assembly.EntryFunction == LumineAssembly.NoEntryPoint ? "<none>" : $"#{assembly.EntryFunction} {assembly.Functions[assembly.EntryFunction].Name}")}");

		sb.AppendLine("References:");
		if (assembly.References.Length == 0) sb.AppendLine("  <none>");
		foreach (var reference in assembly.References)
			sb.AppendLine($"  {reference.Name}, Version={reference.Version}");

		sb.AppendLine("Function imports:");
		if (assembly.FunctionImports.Length == 0) sb.AppendLine("  <none>");
		foreach (var import in assembly.FunctionImports)
			sb.AppendLine($"  {import.AssemblyName}::{import.FunctionName}{FormatParameters(import.ParameterTypes)} -> {import.ReturnType}");

		sb.AppendLine("Host imports:");
		if (assembly.HostImports.Length == 0) sb.AppendLine("  <none>");
		foreach (var import in assembly.HostImports)
			sb.AppendLine($"  host::{import.Name}{FormatParameters(import.ParameterTypes)} -> {import.ReturnType}");

		sb.AppendLine("Functions:");
		for (var i = 0; i < assembly.Functions.Length; i++) {
			var function = assembly.Functions[i];
			var export = function.IsExported ? " export" : string.Empty;
			sb.AppendLine($"  #{i}{export} {function.Name}{FormatParameters(function.ParameterTypes)} -> {function.ReturnType} [{function.RegisterTypes.Length} regs, {function.Code.Length} ins]");
		}

		sb.AppendLine("Reflection types:");
		if (assembly.Types.Length == 0) sb.AppendLine("  <none>");
		foreach (var type in assembly.Types) {
			var managed = type.IsManaged ? " managed" : string.Empty;
			var baseText = type.BaseTypeId == 0 ? string.Empty : $" base=0x{type.BaseTypeId:x16}";
			sb.AppendLine($"  0x{type.Id:x16} {type.Kind}{managed} {type.Name} size={type.Size}{baseText}");
			foreach (var member in type.Members)
				sb.AppendLine($"    0x{member.Id:x16} {member.Kind} {member.Name}: {member.Signature} offset={member.Offset}");
		}

		return sb.ToString();
	}

	private static string FormatParameters(IReadOnlyList<LType> types) => $"({string.Join(", ", types)})";
}
