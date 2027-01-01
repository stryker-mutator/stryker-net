using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.ProjectComponents;

namespace Stryker.Core.MutantFilters;

/// <summary>
/// Checks if the mutants are part of ignored method calls.
/// </summary>
/// <seealso cref="IMutantFilter" />
public sealed class IgnoredMethodMutantFilter : IMutantFilter
{
    public MutantFilter Type => MutantFilter.IgnoreMethod;

    public string DisplayName => "method filter";

    private readonly SyntaxTriviaRemover _triviaRemover = new();

    public bool Init(IStrykerOptions options) => true;

    public IEnumerable<IMutant> FilterMutants(IEnumerable<IMutant> mutants, IReadOnlyFileLeaf file, IStrykerOptions options) =>
            options.IgnoredMethods.Any() ?
                    mutants.Where(m => !IsPartOfIgnoredMethodCall(m.Mutation.OriginalNode, options)) :
                    mutants;

    private bool IsPartOfIgnoredMethodCall(SyntaxNode syntaxNode, IStrykerOptions options, bool canGoUp = true) => syntaxNode switch
    {
        // Check if the current node is an invocation. This will also ignore invokable properties like `Func<bool> MyProp { get;}`
        // follow the invocation chain to see if it ends with a filtered one
        InvocationExpressionSyntax invocation => MatchesAnIgnoredMethod(
                                                     _triviaRemover.Visit(invocation.Expression).ToString(),
                                                     options)
                                                 || (invocation.Parent is MemberAccessExpressionSyntax &&
                                                     invocation.Parent.Parent is InvocationExpressionSyntax &&
                                                     IsPartOfIgnoredMethodCall(invocation.Parent.Parent, options,
                                                         false)) || (canGoUp &&
                                                                     IsPartOfIgnoredMethodCall(invocation.Parent,
                                                                         options)),

        // Check if the current node is an object creation syntax (constructor invocation).
        // An object built as an argument of an ignored call (e.g. a dictionary passed to a logger) is part of that call.
        ObjectCreationExpressionSyntax creation => MatchesAnIgnoredMethod(
                                                       _triviaRemover.Visit(creation.Type) + ".ctor", options)
                                                   || (canGoUp && IsPartOfIgnoredMethodCall(creation.Parent, options)),

        ImplicitObjectCreationExpressionSyntax creation => (creation.FirstAncestorOrSelf<VariableDeclarationSyntax>() != null
                                                               && MatchesAnIgnoredMethod(
                                                                   _triviaRemover.Visit(creation.FirstAncestorOrSelf<VariableDeclarationSyntax>().Type) + ".ctor", options))
                                                           || (canGoUp && IsPartOfIgnoredMethodCall(creation.Parent, options)),

        ConditionalAccessExpressionSyntax conditional => IsPartOfIgnoredMethodCall(conditional.WhenNotNull, options,
            false),

        ConditionalExpressionSyntax conditionalExpression =>
            (IsPartOfIgnoredMethodCall(conditionalExpression.WhenTrue, options, false) &&
             IsPartOfIgnoredMethodCall(conditionalExpression.WhenFalse, options, false))
            || (canGoUp && IsPartOfIgnoredMethodCall(conditionalExpression.Parent, options)),

        ExpressionStatementSyntax expressionStatement => IsPartOfIgnoredMethodCall(expressionStatement.Expression,
            options, false),

        AssignmentExpressionSyntax assignmentExpression => IsPartOfIgnoredMethodCall(assignmentExpression.Right,
                                                                options, false)
                                                            || (canGoUp && assignmentExpression.Parent is InitializerExpressionSyntax
                                                                && IsPartOfIgnoredMethodCall(assignmentExpression.Parent, options)),

        AwaitExpressionSyntax awaitExpression => IsPartOfIgnoredMethodCall(awaitExpression.Expression, options,
            false),

        LocalDeclarationStatementSyntax localDeclaration => localDeclaration.Declaration.Variables.All(v =>
            IsPartOfIgnoredMethodCall(v.Initializer?.Value, options, false)),

        BlockSyntax { Statements.Count: > 0 } block => block.Statements.All(s =>
            IsPartOfIgnoredMethodCall(s, options, false)),

        ConstructorInitializerSyntax constructorInitializer => MatchesAnIgnoredMethod(
            GetInitializedTypeName(constructorInitializer) + ".ctor", options),

        PrimaryConstructorBaseTypeSyntax primaryConstructorBase => MatchesAnIgnoredMethod(
            _triviaRemover.Visit(primaryConstructorBase.Type) + ".ctor", options),

        MemberDeclarationSyntax => false,

        // Traverse the tree upwards.
        { Parent: not null } => canGoUp && IsPartOfIgnoredMethodCall(syntaxNode.Parent, options),
        _ => false,
    };

    private string GetInitializedTypeName(ConstructorInitializerSyntax constructorInitializer)
    {
        var declaringType = constructorInitializer.FirstAncestorOrSelf<TypeDeclarationSyntax>();

        // There is no semantic model here, so a base class declared only in another partial declaration is not found.
        return constructorInitializer.IsKind(SyntaxKind.ThisConstructorInitializer)
            ? declaringType?.Identifier.ValueText + _triviaRemover.Visit(declaringType?.TypeParameterList)
            : _triviaRemover.Visit(declaringType?.BaseList?.Types.FirstOrDefault()?.Type)?.ToString();
    }

    private static bool MatchesAnIgnoredMethod(string expressionString, IStrykerOptions options) => options.IgnoredMethods.Any(r => r.IsMatch(expressionString));

    /// <summary>
    /// Removes comments, whitespace, and other junk from a syntax tree.
    /// </summary>
    private sealed class SyntaxTriviaRemover : CSharpSyntaxRewriter
    {
        public override SyntaxTrivia VisitTrivia(SyntaxTrivia trivia) => default;
    }
}
