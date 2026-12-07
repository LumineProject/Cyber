namespace Cyber.Compiler.Syntax;

public abstract record AstNode(TextSpan Span);
public abstract record MemberSyntax(TextSpan Span) : AstNode(Span);
public abstract record StatementSyntax(TextSpan Span) : AstNode(Span);
public abstract record ExpressionSyntax(TextSpan Span) : AstNode(Span);
public abstract record TypeSyntax(TextSpan Span) : AstNode(Span);

public sealed record CompilationUnitSyntax(
	IReadOnlyList<MemberSyntax> Members,
	SyntaxToken EndOfFile,
	IReadOnlyList<Diagnostic> Diagnostics,
	TextSpan Span) : AstNode(Span);

public sealed record AttributeSyntax(string Name, IReadOnlyList<ExpressionSyntax> Arguments,
	TextSpan Span) : AstNode(Span);
public sealed record ModifierSyntax(SyntaxKind Kind, string Text, TextSpan Span) : AstNode(Span);

public sealed record ImportSyntax(
	string? Path,
	IReadOnlyList<string> Names,
	string? Alias,
	ExpressionSyntax? Condition,
	TextSpan Span) : MemberSyntax(Span);

public sealed record TypeAliasDeclarationSyntax(
	IReadOnlyList<ModifierSyntax> Modifiers,
	string Name,
	TypeSyntax TargetType,
	TextSpan Span) : MemberSyntax(Span);

public sealed record ConditionalMemberSyntax(
	ExpressionSyntax Condition,
	IReadOnlyList<MemberSyntax> WhenTrue,
	IReadOnlyList<MemberSyntax> WhenFalse,
	TextSpan Span) : MemberSyntax(Span);

public sealed record ParameterSyntax(string Name, TypeSyntax Type, SyntaxKind? PassingMode,
	TextSpan Span) : AstNode(Span);
public sealed record LambdaParameterSyntax(string Name, TypeSyntax? Type, TextSpan Span) : AstNode(Span);
public sealed record GenericConstraintSyntax(string TypeParameter, IReadOnlyList<TypeSyntax> Constraints,
	TextSpan Span) : AstNode(Span);

public sealed record FunctionDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	string Name,
	IReadOnlyList<string> TypeParameters,
	IReadOnlyList<ParameterSyntax> Parameters,
	IReadOnlyList<GenericConstraintSyntax> Constraints,
	TypeSyntax ReturnType,
	TypeSyntax? ThrowsType,
	bool IsThrowable,
	BlockStatementSyntax? Body,
	ExpressionSyntax? ExpressionBody,
	TextSpan Span) : MemberSyntax(Span);

public enum TypeDeclarationKind { Struct, Union, RefStruct, Class, RefClass, Interface, Enum }

public sealed record TypeDeclarationSyntax(
	TypeDeclarationKind DeclarationKind,
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	string Name,
	IReadOnlyList<string> TypeParameters,
	IReadOnlyList<TypeSyntax> BaseTypes,
	IReadOnlyList<GenericConstraintSyntax> Constraints,
	IReadOnlyList<MemberSyntax> Members,
	TextSpan Span) : MemberSyntax(Span);



public sealed record ImplDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	TypeSyntax TargetType,
	TypeSyntax? InterfaceType,
	IReadOnlyList<GenericConstraintSyntax> Constraints,
	IReadOnlyList<MemberSyntax> Members,
	TextSpan Span) : MemberSyntax(Span);

public sealed record PropertyDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	string Name,
	TypeSyntax Type,
	BlockStatementSyntax? Getter,
	BlockStatementSyntax? Setter,
	ExpressionSyntax? ExpressionBody,
	bool AutoGetter,
	bool AutoSetter,
	TextSpan Span) : MemberSyntax(Span);

public sealed record OperatorDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	string OperatorText,
	IReadOnlyList<ParameterSyntax> Parameters,
	TypeSyntax ReturnType,
	BlockStatementSyntax? Body,
	ExpressionSyntax? ExpressionBody,
	TextSpan Span) : MemberSyntax(Span);

public sealed record DelegateDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	string Name,
	IReadOnlyList<string> TypeParameters,
	IReadOnlyList<ParameterSyntax> Parameters,
	IReadOnlyList<GenericConstraintSyntax> Constraints,
	TypeSyntax ReturnType,
	TextSpan Span) : MemberSyntax(Span);

public sealed record EventDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	string Name,
	TypeSyntax Type,
	TextSpan Span) : MemberSyntax(Span);

public sealed record EnumVariantFieldSyntax(string Name, TypeSyntax Type, TextSpan Span) : AstNode(Span);

public sealed record EnumVariantDeclarationSyntax(
	string Name,
	IReadOnlyList<EnumVariantFieldSyntax> Fields,
	ExpressionSyntax? ExplicitValue,
	TextSpan Span) : MemberSyntax(Span);

public sealed record FieldDeclarationSyntax(
	IReadOnlyList<AttributeSyntax> Attributes,
	IReadOnlyList<ModifierSyntax> Modifiers,
	SyntaxKind BindingKind,
	string Name,
	TypeSyntax? Type,
	ExpressionSyntax? Initializer,
	TextSpan Span) : MemberSyntax(Span);

public sealed record ConstructorInitializerSyntax(
	string Target,
	IReadOnlyList<ExpressionSyntax> Arguments,
	TextSpan Span) : AstNode(Span);

public sealed record ConstructorDeclarationSyntax(
	IReadOnlyList<ModifierSyntax> Modifiers,
	IReadOnlyList<ParameterSyntax> Parameters,
	ConstructorInitializerSyntax? Initializer,
	TypeSyntax? ThrowsType,
	bool IsThrowable,
	BlockStatementSyntax Body,
	TextSpan Span) : MemberSyntax(Span);

public sealed record FinallyDeclarationSyntax(BlockStatementSyntax Body, TextSpan Span) : MemberSyntax(Span);

public sealed record GlobalStatementSyntax(StatementSyntax Statement, TextSpan Span) : MemberSyntax(Span);
public sealed record ErrorMemberSyntax(string Message, TextSpan Span) : MemberSyntax(Span);

public sealed record NamedTypeSyntax(string Name, IReadOnlyList<TypeSyntax> TypeArguments,
	TextSpan Span) : TypeSyntax(Span);
public sealed record PointerTypeSyntax(TypeSyntax ElementType, TextSpan Span) : TypeSyntax(Span);
public sealed record ReferenceTypeSyntax(TypeSyntax ElementType, bool Readonly, TextSpan Span) : TypeSyntax(Span);
public sealed record NullableTypeSyntax(TypeSyntax ElementType, TextSpan Span) : TypeSyntax(Span);
public sealed record ArrayTypeSyntax(TypeSyntax ElementType, ExpressionSyntax? Length,
	TextSpan Span) : TypeSyntax(Span);
public sealed record FunctionTypeSyntax(
	IReadOnlyList<TypeSyntax> Parameters,
	TypeSyntax ReturnType,
	TextSpan Span,
	IReadOnlyList<string?>? ParameterNames = null) : TypeSyntax(Span);

public sealed record FunctionPointerTypeSyntax(
	IReadOnlyList<TypeSyntax> Parameters,
	TypeSyntax ReturnType,
	TextSpan Span,
	IReadOnlyList<string?>? ParameterNames = null) : TypeSyntax(Span);

public sealed record BlockStatementSyntax(IReadOnlyList<StatementSyntax> Statements,
	TextSpan Span) : StatementSyntax(Span);
public sealed record VariableDeclarationStatementSyntax(SyntaxKind BindingKind, string Name, TypeSyntax? Type,
	ExpressionSyntax? Initializer, TextSpan Span) : StatementSyntax(Span);
public sealed record UsingVariableDeclarationStatementSyntax(VariableDeclarationStatementSyntax Declaration,
	TextSpan Span) : StatementSyntax(Span);
// Compiler-synthesized only: emits the deterministic cleanup registered by a using declaration.
public sealed record UsingCleanupStatementSyntax(string Name, TextSpan Span) : StatementSyntax(Span);
public sealed record ExpressionStatementSyntax(ExpressionSyntax Expression, TextSpan Span) : StatementSyntax(Span);
public sealed record ReturnStatementSyntax(ExpressionSyntax? Expression, TextSpan Span) : StatementSyntax(Span);
public sealed record ThrowStatementSyntax(ExpressionSyntax Expression, TextSpan Span) : StatementSyntax(Span);
public sealed record BreakStatementSyntax(TextSpan Span) : StatementSyntax(Span);
public sealed record ContinueStatementSyntax(TextSpan Span) : StatementSyntax(Span);
public sealed record IfStatementSyntax(ExpressionSyntax Condition, StatementSyntax Then, StatementSyntax? Else,
	TextSpan Span) : StatementSyntax(Span);

/// <summary>
/// Compile-time conditional statement. CyberSourceGraph eliminates this node for the
/// active project target before semantic binding/lowering, so symbols in inactive
/// platform branches are intentionally invisible to later compiler stages.
/// </summary>
public sealed record ConditionalStatementSyntax(
	ExpressionSyntax Condition,
	StatementSyntax WhenTrue,
	StatementSyntax? WhenFalse,
	TextSpan Span) : StatementSyntax(Span);

public sealed record WhileStatementSyntax(ExpressionSyntax Condition, StatementSyntax Body,
	TextSpan Span) : StatementSyntax(Span);
public sealed record DoWhileStatementSyntax(StatementSyntax Body, ExpressionSyntax Condition,
	TextSpan Span) : StatementSyntax(Span);
public sealed record ForStatementSyntax(StatementSyntax? Initializer, ExpressionSyntax? Condition,
	ExpressionSyntax? Iterator, StatementSyntax Body, TextSpan Span) : StatementSyntax(Span);
public sealed record ForEachStatementSyntax(SyntaxKind? BindingKind, string VariableName, ExpressionSyntax Iterable,
	StatementSyntax Body, TextSpan Span) : StatementSyntax(Span);
public sealed record LoopStatementSyntax(StatementSyntax Body, TextSpan Span) : StatementSyntax(Span);
public sealed record DeferStatementSyntax(BlockStatementSyntax Body, TextSpan Span) : StatementSyntax(Span);
public sealed record UnsafeStatementSyntax(BlockStatementSyntax Body, TextSpan Span) : StatementSyntax(Span);
/// <summary>A lexical arithmetic overflow policy scope.</summary>
public sealed record OverflowModeStatementSyntax(bool Checked, BlockStatementSyntax Body,
	TextSpan Span) : StatementSyntax(Span);

public enum AsmOperandDirection : byte { In, Out, InOut }

public sealed record AsmOperandSyntax(
	AsmOperandDirection Direction,
	string Constraint,
	string Placeholder,
	ExpressionSyntax Expression,
	TextSpan Span) : AstNode(Span);

public sealed record AsmStatementSyntax(
	ExpressionSyntax? Condition,
	IReadOnlyList<string> Architectures,
	string? Cpu,
	string? MinimumCpu,
	string Syntax,
	IReadOnlyList<string> RequiredFeatures,
	IReadOnlyList<string> Options,
	IReadOnlyList<string> Templates,
	IReadOnlyList<AsmOperandSyntax> Operands,
	IReadOnlyList<string> Clobbers,
	TextSpan Span) : StatementSyntax(Span);
public sealed record DeleteStatementSyntax(ExpressionSyntax Expression, TextSpan Span) : StatementSyntax(Span);
public sealed record YieldStatementSyntax(ExpressionSyntax? Expression, TextSpan Span) : StatementSyntax(Span);
public sealed record DestructuringVariableDeclarationStatementSyntax(SyntaxKind BindingKind, MatchPatternSyntax Pattern,
	ExpressionSyntax Initializer, TextSpan Span) : StatementSyntax(Span);
public sealed record ErrorStatementSyntax(string Message, TextSpan Span) : StatementSyntax(Span);

public sealed record CatchClauseSyntax(string Name, TypeSyntax Type, BlockStatementSyntax Body,
	TextSpan Span) : AstNode(Span);
public sealed record TryStatementSyntax(BlockStatementSyntax Body, IReadOnlyList<CatchClauseSyntax> Catches,
	BlockStatementSyntax? Finally, TextSpan Span) : StatementSyntax(Span);

public abstract record MatchPatternSyntax(TextSpan Span) : AstNode(Span);
public sealed record WildcardMatchPatternSyntax(TextSpan Span) : MatchPatternSyntax(Span);
public sealed record EnumVariantMatchPatternSyntax(string Variant, IReadOnlyList<string> Bindings,
	TextSpan Span) : MatchPatternSyntax(Span);
public sealed record LiteralMatchPatternSyntax(ExpressionSyntax Literal, TextSpan Span) : MatchPatternSyntax(Span);
public sealed record RangeMatchPatternSyntax(ExpressionSyntax Start, ExpressionSyntax End, bool Inclusive,
	TextSpan Span) : MatchPatternSyntax(Span);
public sealed record OrMatchPatternSyntax(IReadOnlyList<MatchPatternSyntax> Alternatives,
	TextSpan Span) : MatchPatternSyntax(Span);
public sealed record TupleMatchPatternSyntax(IReadOnlyList<MatchPatternSyntax> Elements,
	TextSpan Span) : MatchPatternSyntax(Span);
public sealed record BindingMatchPatternSyntax(string Name, TextSpan Span) : MatchPatternSyntax(Span);
public sealed record MatchArmSyntax(MatchPatternSyntax Pattern, ExpressionSyntax? Guard, StatementSyntax Body,
	TextSpan Span) : AstNode(Span);
public sealed record MatchStatementSyntax(ExpressionSyntax Expression, IReadOnlyList<MatchArmSyntax> Arms,
	TextSpan Span) : StatementSyntax(Span);


public sealed record NameExpressionSyntax(string Name, TextSpan Span) : ExpressionSyntax(Span);
public sealed record ContextualNameExpressionSyntax(string Name, TextSpan Span) : ExpressionSyntax(Span);
public sealed record LiteralExpressionSyntax(object? Value, string Text, TextSpan Span) : ExpressionSyntax(Span);

public abstract record InterpolatedStringPartSyntax(TextSpan Span);
public sealed record InterpolatedStringTextPartSyntax(string Text, TextSpan Span) : InterpolatedStringPartSyntax(Span);
public sealed record InterpolatedStringExpressionPartSyntax(ExpressionSyntax Expression,
	TextSpan Span) : InterpolatedStringPartSyntax(Span);
public sealed record InterpolatedStringExpressionSyntax(
	IReadOnlyList<InterpolatedStringPartSyntax> Parts,
	TextSpan Span) : ExpressionSyntax(Span);
/// <summary>
/// Immutable UTF-8, NUL-terminated C string literal (`c"..."`).
/// The native backends materialize this as static-lifetime read-only storage.
/// </summary>
public sealed record CStringLiteralExpressionSyntax(string Value, string Text, TextSpan Span) : ExpressionSyntax(Span);
public sealed record UnaryExpressionSyntax(SyntaxKind OperatorKind, ExpressionSyntax Operand,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record BinaryExpressionSyntax(ExpressionSyntax Left, SyntaxKind OperatorKind, ExpressionSyntax Right,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record CastExpressionSyntax(
	ExpressionSyntax Expression,
	TypeSyntax TargetType,
	bool Checked,
	bool ExplicitLossy,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record AssignmentExpressionSyntax(ExpressionSyntax Target, SyntaxKind OperatorKind,
	ExpressionSyntax Value, TextSpan Span) : ExpressionSyntax(Span);
public sealed record ConditionalExpressionSyntax(ExpressionSyntax Condition, ExpressionSyntax WhenTrue,
	ExpressionSyntax WhenFalse, TextSpan Span) : ExpressionSyntax(Span);
public sealed record ParenthesizedExpressionSyntax(ExpressionSyntax Expression, TextSpan Span) : ExpressionSyntax(Span);
/// <summary>Arithmetic overflow policy for one expression, as in checked(a + b).</summary>
public sealed record OverflowModeExpressionSyntax(bool Checked, ExpressionSyntax Expression,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record PassingArgumentExpressionSyntax(SyntaxKind PassingMode, ExpressionSyntax Expression,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record CallExpressionSyntax(
	ExpressionSyntax Target,
	IReadOnlyList<ExpressionSyntax> Arguments,
	TextSpan Span,
	IReadOnlyList<TypeSyntax>? TypeArguments = null) : ExpressionSyntax(Span);
public sealed record MemberAccessExpressionSyntax(ExpressionSyntax Target, string Member, bool NullConditional,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record IndexExpressionSyntax(ExpressionSyntax Target, IReadOnlyList<ExpressionSyntax> Arguments,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record PostfixExpressionSyntax(ExpressionSyntax Operand, SyntaxKind OperatorKind,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record ObjectInitializerMemberSyntax(string Name, ExpressionSyntax Value, TextSpan Span) : AstNode(Span);
public sealed record NewExpressionSyntax(
	TypeSyntax Type,
	IReadOnlyList<ExpressionSyntax> Arguments,
	IReadOnlyList<ObjectInitializerMemberSyntax> Initializers,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record LambdaExpressionSyntax(IReadOnlyList<LambdaParameterSyntax> Parameters,
	ExpressionSyntax? ExpressionBody, BlockStatementSyntax? BlockBody, TextSpan Span) : ExpressionSyntax(Span);
public sealed record TypeOfExpressionSyntax(TypeSyntax Type, TextSpan Span) : ExpressionSyntax(Span);
public sealed record TupleExpressionSyntax(IReadOnlyList<ExpressionSyntax> Elements,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record ArrayLiteralExpressionSyntax(IReadOnlyList<ExpressionSyntax> Elements,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record MatchExpressionArmSyntax(MatchPatternSyntax Pattern, ExpressionSyntax? Guard,
	ExpressionSyntax Value, TextSpan Span) : AstNode(Span);
public sealed record MatchExpressionSyntax(ExpressionSyntax Expression, IReadOnlyList<MatchExpressionArmSyntax> Arms,
	TextSpan Span) : ExpressionSyntax(Span);
public sealed record ErrorExpressionSyntax(string Message, TextSpan Span) : ExpressionSyntax(Span);
