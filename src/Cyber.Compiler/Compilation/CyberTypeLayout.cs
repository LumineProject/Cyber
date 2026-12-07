using System.Globalization;
using System.Text;
using System.Text.Json;
using Cyber.Compiler.Project;

namespace Cyber.Compiler.Compilation;

public enum CyberTypeLayoutKind {
	Class,
	RefClass,
	Struct,
	RefStruct,
	Interface,
	CStruct,
	CUnion,
	CEnum
}

public sealed record CyberFieldLayout(
	string Name,
	string Type,
	int Offset,
	int Size,
	int Alignment,
	string DeclaringType,
	bool Inherited = false,
	bool Mutable = false,
	int InlineArrayLength = 0);

public sealed record CyberPaddingLayout(int Offset, int Size);

/// <summary>
/// Compiler-authoritative physical layout of one non-generic Cyber aggregate.
/// Offsets/sizes are the exact values used by the current lowering ABI rather than
/// an IDE-side approximation.
/// </summary>
public sealed record CyberTypeLayout(
	string Name,
	CyberTypeLayoutKind Kind,
	int Size,
	int Alignment,
	int HeaderSize,
	string? BaseType,
	ulong? TypeId,
	string? EnumUnderlyingType,
	string SourcePath,
	IReadOnlyList<CyberFieldLayout> Fields,
	IReadOnlyList<CyberPaddingLayout> Padding) {
	public string DisplayKind => Kind switch {
		CyberTypeLayoutKind.RefClass => "ref class",
		CyberTypeLayoutKind.RefStruct => "ref struct",
		CyberTypeLayoutKind.CStruct => "C struct",
		CyberTypeLayoutKind.CUnion => "C union",
		CyberTypeLayoutKind.CEnum => "C enum",
		_ => Kind.ToString().ToLowerInvariant()
	};
}

public sealed record CyberTypeLayoutAnalysisResult(
	CyberProject Project,
	CyberSourceGraph SourceGraph,
	IReadOnlyList<CyberTypeLayout> Layouts,
	IReadOnlyList<CyberCompilationDiagnostic> Diagnostics) {
	public bool Success => Diagnostics.All(d => d.Severity != CyberDiagnosticSeverity.Error);
}

public static class CyberTypeLayoutFormatter {
	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

	public static string ToJson(IReadOnlyList<CyberTypeLayout> layouts) {
		var model = layouts.Select(layout => new {
			layout.Name,
			Kind = layout.Kind.ToString(),
			layout.Size,
			layout.Alignment,
			layout.HeaderSize,
			layout.BaseType,
			TypeId = layout.TypeId is { } typeId ? $"0x{typeId:x16}" : null,
			layout.EnumUnderlyingType,
			layout.SourcePath,
			layout.Fields,
			layout.Padding
		});
		return JsonSerializer.Serialize(model, JsonOptions);
	}

	public static string Format(CyberTypeLayout layout) {
		var sb = new StringBuilder();
		sb.AppendLine(CultureInfo.InvariantCulture, $"Cyber memory layout · {layout.Name}");
		sb.AppendLine(new string('=', Math.Max(24, 22 + layout.Name.Length)));
		sb.AppendLine(CultureInfo.InvariantCulture, $"kind:      {layout.DisplayKind}");
		sb.AppendLine(CultureInfo.InvariantCulture, $"size:      {layout.Size} B");
		sb.AppendLine(CultureInfo.InvariantCulture, $"alignment: {layout.Alignment} B");
		if (layout.BaseType is not null) sb.AppendLine(CultureInfo.InvariantCulture, $"base:      {layout.BaseType}");
		if (layout.TypeId is { } typeId) sb.AppendLine(CultureInfo.InvariantCulture, $"type-id:   0x{typeId:x16}");
		if (layout.EnumUnderlyingType is not null) sb.AppendLine(CultureInfo.InvariantCulture,
			$"underlying:{layout.EnumUnderlyingType}");
		sb.AppendLine(CultureInfo.InvariantCulture, $"source:    {layout.SourcePath}");
		sb.AppendLine();

		if (layout.HeaderSize > 0)
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"0x{0:X4}  {layout.HeaderSize,4} B  {layout.HeaderSize,5}  <object header / dynamic type-id>");

		if (layout.Kind == CyberTypeLayoutKind.CEnum) {
			sb.AppendLine(CultureInfo.InvariantCulture, $"0x{0:X4}  {layout.Size,4} B  {layout.Alignment,5}  <enum storage: {layout.EnumUnderlyingType ?? "unknown"}>");
		} else if (layout.Kind == CyberTypeLayoutKind.CUnion) {
			foreach (var field in layout.Fields.OrderBy(f => f.Name, StringComparer.Ordinal))
				AppendField(sb, field);
			foreach (var pad in layout.Padding.OrderBy(p => p.Offset))
				sb.AppendLine(CultureInfo.InvariantCulture, $"0x{pad.Offset:X4}  {pad.Size,4} B  {"-",5}  <tail padding>");
		} else {
			var rows = new List<(int Offset, int Order, CyberFieldLayout? Field, CyberPaddingLayout? Padding)>();
			rows.AddRange(layout.Fields.Select(field => (field.Offset, 1, (CyberFieldLayout?)field,
				(CyberPaddingLayout?)null)));
			rows.AddRange(layout.Padding.Select(padding => (padding.Offset, 0, (CyberFieldLayout?)null,
				(CyberPaddingLayout?)padding)));
			foreach (var row in rows.OrderBy(row => row.Offset).ThenBy(row => row.Order)) {
				if (row.Field is not null) AppendField(sb, row.Field);
				else if (row.Padding is not null)
					sb.AppendLine(CultureInfo.InvariantCulture, $"0x{row.Padding.Offset:X4}  {row.Padding.Size,4} B  {"-",5}  <padding>");
			}
		}

		if (layout.Fields.Count == 0 && layout.HeaderSize == 0 && layout.Kind != CyberTypeLayoutKind.CEnum)
			sb.AppendLine("<no instance fields>");

		sb.AppendLine();
		sb.AppendLine("Columns: offset · size · alignment · field");
		return sb.ToString();
	}

	private static void AppendField(StringBuilder sb, CyberFieldLayout field) {
		var inherited = field.Inherited ? $"  [base:{field.DeclaringType}]" : string.Empty;
		var array = field.InlineArrayLength > 0 ? $"  [inline x{field.InlineArrayLength}]" : string.Empty;
		sb.AppendLine(CultureInfo.InvariantCulture,
			$"0x{field.Offset:X4}  {field.Size,4} B  {field.Alignment,5}  {field.Name}: {field.Type}{inherited}{array}");
	}
}
