using System.Globalization;
using System.Reflection;
using System.Text;

namespace Cyber.Compiler.Syntax;

public static class AstPrinter {
	public static string Print(AstNode node) {
		var sb = new StringBuilder();
		WriteNode(sb, node, string.Empty, true, null);
		return sb.ToString();
	}

	private static void WriteNode(StringBuilder sb, object? value, string indent, bool isLast, string? label) {
		var marker = isLast ? "└──" : "├──";
		sb.Append(indent).Append(marker);
		if (label is not null) sb.Append(label).Append(": ");

		if (value is null) {
			sb.AppendLine("null");
			return;
		}

		if (value is AstNode node) {
			sb.Append(node.GetType().Name.Replace("Syntax", string.Empty, StringComparison.Ordinal));
			AppendSummary(sb, node);
			sb.Append(" @ ").Append(node.Span).AppendLine();

			var properties = node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
				.Where(p => p.Name != nameof(AstNode.Span) && p.Name != "Diagnostics" &&
					IsChildProperty(p.PropertyType))
				.ToArray();
			for (var i = 0; i < properties.Length; i++) {
				var prop = properties[i];
				var propValue = prop.GetValue(node);
				WriteProperty(sb, propValue, indent + (isLast ? "   " : "│  "), i == properties.Length - 1, prop.Name);
			}
			return;
		}

		sb.AppendLine(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null");
	}

	private static void WriteProperty(StringBuilder sb, object? value, string indent, bool isLast, string label) {
		if (value is System.Collections.IEnumerable enumerable && value is not string) {
			var items = enumerable.Cast<object?>().ToArray();
			var marker = isLast ? "└──" : "├──";
			sb.Append(indent).Append(marker).Append(label).Append(" [").Append(items.Length).AppendLine("]");
			var childIndent = indent + (isLast ? "   " : "│  ");
			for (var i = 0; i < items.Length; i++)
				WriteNode(sb, items[i], childIndent, i == items.Length - 1, null);
		} else {
			WriteNode(sb, value, indent, isLast, label);
		}
	}

	private static bool IsChildProperty(Type type) {
		if (typeof(AstNode).IsAssignableFrom(type)) return true;
		if (!type.IsGenericType) return false;
		var generic = type.GetGenericArguments().FirstOrDefault();
		return generic is not null && typeof(AstNode).IsAssignableFrom(generic);
	}

	private static void AppendSummary(StringBuilder sb, AstNode node) {
		switch (node) {
			case FunctionDeclarationSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case TypeDeclarationSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.DeclarationKind} {x.Name}");
			break;
			case EnumVariantDeclarationSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case EnumVariantFieldSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case CatchClauseSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case EnumVariantMatchPatternSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Variant}");
			break;
			case WildcardMatchPatternSyntax _: sb.Append(" _");
			break;
			case FieldDeclarationSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.BindingKind} {x.Name}");
			break;
			case VariableDeclarationStatementSyntax x: sb.Append(CultureInfo.InvariantCulture,
				$" {x.BindingKind} {x.Name}");
			break;
			case ParameterSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case NameExpressionSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case ContextualNameExpressionSyntax x: sb.Append(CultureInfo.InvariantCulture, $" .{x.Name}");
			break;
			case ObjectInitializerMemberSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case LiteralExpressionSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Text}");
			break;
			case OverflowModeExpressionSyntax x: sb.Append(x.Checked ? " checked" : " unchecked");
			break;
			case OverflowModeStatementSyntax x: sb.Append(x.Checked ? " checked" : " unchecked");
			break;
			case CStringLiteralExpressionSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Text}");
			break;
			case ArrayLiteralExpressionSyntax x: sb.Append(CultureInfo.InvariantCulture, $" [{x.Elements.Count}]");
			break;
			case NamedTypeSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case ModifierSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Text}");
			break;
			case AttributeSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Name}");
			break;
			case ImportSyntax x: sb.Append(CultureInfo.InvariantCulture, $" {x.Path}");
			break;
		}
	}
}
