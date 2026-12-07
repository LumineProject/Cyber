using System.Text.Json;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;

namespace Cyber.Compiler.Compilation;

public sealed record CyberIdeParameter(string Name, string Type);
public sealed record CyberIdeSymbol(
	string Name,
	string Kind,
	string Signature,
	string? Container,
	string File,
	int Start,
	int Length,
	IReadOnlyList<CyberIdeParameter> Parameters,
	string? ReturnType,
	bool FromLibrary,
	string? LibraryModule,
	string? Documentation = null,
	IReadOnlyList<string>? Modifiers = null,
	bool IsStatic = false,
	string? SourceFile = null,
	int? SourceLine = null,
	int? SourceColumn = null,
	string? NativeName = null,
	string? NativeSignature = null);

public sealed record CyberIdeModel(string Project, IReadOnlyList<CyberIdeSymbol> Symbols);

public static class CyberIdeSymbolCollector {
	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase
	};

	public static CyberIdeModel Collect(CyberProject project) {
		var implicitImports = CyberStandardLibrary.GetImplicitSources(project);
		var graph = CyberSourceGraph.Load(project.RootSource, project.ProjectDirectory,
			CyberStandardLibrary.RootForProject(project), implicitImports, project: project);
		return Collect(project, graph);
	}

	public static CyberIdeModel Collect(CyberProject project, CyberSourceGraph graph) {
		var symbols = new List<CyberIdeSymbol>();
		foreach (var file in graph.Files) {
			var fromLibrary = file.Path.StartsWith("cylib://", StringComparison.Ordinal);
			var libraryModule = fromLibrary ? file.Path["cylib://".Length..] : null;
			foreach (var member in file.SyntaxTree.Root.Members)
				CollectMember(file.Path, file.Text, member, null, fromLibrary, libraryModule, symbols);
		}
		var stringType = project.Language.UsesZeroTerminatedStrings
			? (project.Language.StringType ?? "char8*")
			: project.Language.Strings == CyberStringSugarMode.Custom
				? project.Language.StringType
				: project.StringDefinition.TypeName;
		if (stringType is not null) {
			symbols.Add(new CyberIdeSymbol(
				"string",
				"typeAlias",
				$"type string = {stringType}",
				null,
				project.ProjectFile,
				0,
				0,
				[],
				stringType,
				false,
				null,
				"Project-level string syntax binding."));
		}
		return new CyberIdeModel(project.ProjectFile, symbols);
	}

	public static string ToJson(CyberIdeModel model) => JsonSerializer.Serialize(model, JsonOptions);

	private static void CollectMember(string file, string sourceText, MemberSyntax member, string? container,
		bool fromLibrary, string? libraryModule, List<CyberIdeSymbol> output) {
		switch (member) {
			case TypeAliasDeclarationSyntax alias:
				output.Add(new CyberIdeSymbol(
					alias.Name,
					"typeAlias",
					$"{RenderModifiers(alias.Modifiers)}type {alias.Name} = {RenderType(alias.TargetType)}",
					container,
					file,
					alias.Span.Start,
					alias.Span.Length,
					[],
					RenderType(alias.TargetType),
					fromLibrary,
					libraryModule,
					DocumentationBefore(sourceText, alias.Span.Start),
					alias.Modifiers.Select(modifier => modifier.Text).ToArray(),
					false));
				break;
			case FunctionDeclarationSyntax fn:
				var functionSource = SourceLocation(fn.Attributes);
				var nativeName = StringAttribute(fn.Attributes, "NativeImport");
				var nativeSignature = StringAttribute(fn.Attributes, "NativeSignature");
				output.Add(new CyberIdeSymbol(
					fn.Name,
					"function",
					RenderFunction(fn, container),
					container,
					file,
					fn.Span.Start,
					fn.Span.Length,
					fn.Parameters.Select(p => new CyberIdeParameter(p.Name, RenderType(p.Type))).ToArray(),
					RenderType(fn.ReturnType),
					fromLibrary,
					libraryModule,
					DocumentationBefore(sourceText, fn.Span.Start),
					fn.Modifiers.Select(modifier => modifier.Text).ToArray(),
					fn.Modifiers.Any(modifier => modifier.Kind == SyntaxKind.StaticKeyword),
					functionSource.File,
					functionSource.Line,
					functionSource.Column,
					nativeName,
					nativeSignature));
				break;
			case TypeDeclarationSyntax type:
				var typeSource = SourceLocation(type.Attributes);
				output.Add(new CyberIdeSymbol(type.Name, TypeKind(type), RenderTypeDeclaration(type), container, file,
					type.Span.Start, type.Span.Length, [], null, fromLibrary, libraryModule,
					DocumentationBefore(sourceText, type.Span.Start),
					type.Modifiers.Select(modifier => modifier.Text).ToArray(), false, typeSource.File,
					typeSource.Line, typeSource.Column));
				foreach (var child in type.Members)
					CollectMember(file, sourceText, child, type.Name, fromLibrary, libraryModule, output);
				break;
			case FieldDeclarationSyntax field:
				var fieldSource = SourceLocation(field.Attributes);
				output.Add(new CyberIdeSymbol(field.Name, "field", RenderField(field), container, file,
					field.Span.Start, field.Span.Length, [], field.Type is null ? null : RenderType(field.Type),
					fromLibrary, libraryModule, DocumentationBefore(sourceText, field.Span.Start),
					field.Modifiers.Select(modifier => modifier.Text).ToArray(),
					field.Modifiers.Any(modifier => modifier.Kind == SyntaxKind.StaticKeyword), fieldSource.File,
					fieldSource.Line, fieldSource.Column));
				break;
			case EnumVariantDeclarationSyntax variant:
				output.Add(new CyberIdeSymbol(variant.Name, "enumMember", variant.Fields.Count == 0 ? variant.Name : $"{variant.Name}({string.Join(", ", variant.Fields.Select(f => $"{f.Name}: {RenderType(f.Type)}"))})", container, file, variant.Span.Start, variant.Span.Length, variant.Fields.Select(f => new CyberIdeParameter(f.Name, RenderType(f.Type))).ToArray(), container, fromLibrary, libraryModule, DocumentationBefore(sourceText, variant.Span.Start)));
				break;
		}
	}

	private static string? StringAttribute(IReadOnlyList<AttributeSyntax> attributes, string name) {
		var attribute = attributes.FirstOrDefault(attribute => string.Equals(attribute.Name, name,
			StringComparison.Ordinal));
		return attribute?.Arguments.Count > 0 &&
			attribute.Arguments[0] is LiteralExpressionSyntax { Value: string value } &&
			!string.IsNullOrWhiteSpace(value)
			? value
			: null;
	}

	private static (string? File, int? Line, int? Column) SourceLocation(IReadOnlyList<AttributeSyntax> attributes) {
		var attribute = attributes.FirstOrDefault(attribute => string.Equals(attribute.Name, "SourceLocation",
			StringComparison.Ordinal));
		if (attribute is null || attribute.Arguments.Count < 1 ||
			attribute.Arguments[0] is not LiteralExpressionSyntax { Value: string file } ||
			string.IsNullOrWhiteSpace(file))
			return (null, null, null);
		static int? Integer(ExpressionSyntax expression) => expression is LiteralExpressionSyntax literal
			? literal.Value switch {
				int value => value,
				long value when value is > 0 and <= int.MaxValue => (int)value,
				uint value when value <= int.MaxValue => (int)value,
				ulong value when value is > 0 and <= int.MaxValue => (int)value,
				_ => int.TryParse(literal.Text, out var parsed) ? parsed : null
			}
			: null;
		return (file, attribute.Arguments.Count > 1 ? Integer(attribute.Arguments[1]) : 1,
			attribute.Arguments.Count > 2 ? Integer(attribute.Arguments[2]) : 1);
	}

	private static string RenderFunction(FunctionDeclarationSyntax fn, string? container) {
		var prefix = container is null ? "" : container + ".";
		var types = fn.TypeParameters.Count == 0 ? "" : $"<{string.Join(", ", fn.TypeParameters)}>";
		var modifiers = RenderModifiers(fn.Modifiers);
		var renderedReturnType = RenderType(fn.ReturnType);
		var returnSuffix = renderedReturnType == "void" ? string.Empty : " -> " + renderedReturnType;
		var text = $"{modifiers}fn {prefix}{fn.Name}{types}({string.Join(", ", fn.Parameters.Select(p => $"{p.Name}: {RenderType(p.Type)}"))}){returnSuffix}";
		if (fn.ThrowsType is not null) text += $" throws {RenderType(fn.ThrowsType)}";
		else if (fn.IsThrowable) text += " throwable";
		return text;
	}

	private static string RenderTypeDeclaration(TypeDeclarationSyntax type) {
		var typeParams = type.TypeParameters.Count == 0 ? "" : $"<{string.Join(", ", type.TypeParameters)}>";
		return $"{RenderModifiers(type.Modifiers)}{TypeKeyword(type)} {type.Name}{typeParams}";
	}

	private static string RenderField(FieldDeclarationSyntax field) =>
		$"{RenderModifiers(field.Modifiers)}{Binding(field.BindingKind)} {field.Name}: {(field.Type is null ? "?" : RenderType(field.Type))}";

	private static string RenderModifiers(IReadOnlyList<ModifierSyntax> modifiers) =>
		modifiers.Count == 0 ? string.Empty : string.Join(" ", modifiers.Select(modifier => modifier.Text)) + " ";

	public static string RenderType(TypeSyntax type) => RenderType(type, static name => name);

	public static string RenderType(TypeSyntax type, Func<string, string> mapNamedType) => type switch {
		NamedTypeSyntax n => n.TypeArguments.Count == 0
			? mapNamedType(n.Name)
			: $"{mapNamedType(n.Name)}<{string.Join(", ", n.TypeArguments.Select(argument => RenderType(argument, mapNamedType)))}>",
		PointerTypeSyntax p => RenderType(p.ElementType, mapNamedType) + "*",
		ReferenceTypeSyntax r => (r.Readonly ? "readonly " : "") + RenderType(r.ElementType, mapNamedType) + "&",
		NullableTypeSyntax n => RenderType(n.ElementType, mapNamedType) + "?",
		ArrayTypeSyntax a => RenderType(a.ElementType, mapNamedType) + (a.Length is null ? "[]" : $"[{RenderArrayLength(a.Length)}]"),
		FunctionTypeSyntax f => $"fn({RenderFunctionTypeParameters(f.Parameters, f.ParameterNames, mapNamedType)}) -> {RenderType(f.ReturnType, mapNamedType)}",
		FunctionPointerTypeSyntax f => $"fn*({RenderFunctionTypeParameters(f.Parameters, f.ParameterNames, mapNamedType)}) -> {RenderType(f.ReturnType, mapNamedType)}",
		_ => "?"
	};


	private static string RenderFunctionTypeParameters(
		IReadOnlyList<TypeSyntax> parameters,
		IReadOnlyList<string?>? parameterNames,
		Func<string, string> mapNamedType) {
		var rendered = new string[parameters.Count];
		for (var i = 0; i < parameters.Count; i++) {
			var type = RenderType(parameters[i], mapNamedType);
			var name = parameterNames is not null && i < parameterNames.Count ? parameterNames[i] : null;
			rendered[i] = string.IsNullOrWhiteSpace(name) ? type : $"{name}: {type}";
		}
		return string.Join(", ", rendered);
	}


	private static string RenderArrayLength(ExpressionSyntax expression) => expression switch {
		LiteralExpressionSyntax literal => literal.Value?.ToString() ?? "?",
		NameExpressionSyntax name => name.Name,
		_ => "?"
	};

	private static string TypeKind(TypeDeclarationSyntax type) => type.DeclarationKind switch {
		TypeDeclarationKind.Struct => "struct",
		TypeDeclarationKind.Union => "union",
		TypeDeclarationKind.RefStruct => "refStruct",
		TypeDeclarationKind.Class => "class",
		TypeDeclarationKind.RefClass => "refClass",
		TypeDeclarationKind.Interface => "interface",
		TypeDeclarationKind.Enum => "enum",
		_ => "type"
	};
	private static string TypeKeyword(TypeDeclarationSyntax type) => type.DeclarationKind switch {
		TypeDeclarationKind.RefStruct => "ref struct",
		TypeDeclarationKind.RefClass => "ref class",
		_ => type.DeclarationKind.ToString().ToLowerInvariant()
	};
	private static string? DocumentationBefore(string text, int start) {
		if (start <= 0 || start > text.Length) return null;
		var docs = new List<string>();
		var cursor = start;
		while (cursor > 0) {
			var lineEnd = cursor;
			while (lineEnd > 0 && (text[lineEnd - 1] == '\n' || text[lineEnd - 1] == '\r')) lineEnd--;
			var lineStart = lineEnd;
			while (lineStart > 0 && text[lineStart - 1] is not ('\n' or '\r')) lineStart--;
			var line = text.AsSpan(lineStart, lineEnd - lineStart).Trim();
			if (line.IsEmpty) {
				if (docs.Count != 0) break;
				cursor = lineStart;
				continue;
			}
			if (!line.StartsWith("///".AsSpan(), StringComparison.Ordinal)) break;
			docs.Add(line[3..].TrimStart().ToString());
			cursor = lineStart;
		}
		if (docs.Count == 0) return null;
		docs.Reverse();
		return string.Join("\n", docs);
	}

	private static string Binding(SyntaxKind kind) => kind switch { SyntaxKind.LetKeyword => "let",
		SyntaxKind.ConstKeyword => "const", _ => "var" };
}
