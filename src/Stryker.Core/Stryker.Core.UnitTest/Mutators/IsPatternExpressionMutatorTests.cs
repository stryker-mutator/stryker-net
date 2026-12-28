using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using Stryker.Core.Mutators;

namespace Stryker.Core.UnitTest.Mutators;

[TestClass]
public class IsPatternExpressionMutatorTests : TestBase
{
    [TestMethod]
    public void ShouldMutateIsToIsNot()
    {
        var target = new IsPatternExpressionMutator();

        var expression = GenerateSimpleConstantPattern(false);

        var mutation = target.ApplyMutations(expression, null).First();

        mutation.OriginalNode.ToString().ShouldBe("1 is 1");
        mutation.ReplacementNode.ToString().ShouldBe("1 is not 1");
        mutation.DisplayName.ShouldBe("Equality mutation");
    }

    [TestMethod]
    public void ShouldMutateIsNotToIs()
    {
        var target = new IsPatternExpressionMutator();

        var expression = GenerateSimpleConstantPattern(true);

        var mutation = target.ApplyMutations(expression, null).First();

        mutation.OriginalNode.ToString().ShouldBe("1 is not 1");
        mutation.ReplacementNode.ToString().ShouldBe("1 is 1");
        mutation.DisplayName.ShouldBe("Equality mutation");
    }

    [TestMethod]
    [DynamicData(nameof(GenerateParenthesizedPatterns))]
    public void ShouldOnlyInvertRootParenthesizedPatterns(IsPatternExpressionSyntax expression, string expectedReplacement)
    {
        var target = new IsPatternExpressionMutator();

        var result = target.ApplyMutations(expression, null).ToList();

        var mutation = result.ShouldHaveSingleItem();
        mutation.ReplacementNode.ToString().ShouldBe(expectedReplacement);
        mutation.DisplayName.ShouldBe("Equality mutation");
    }

    [TestMethod]
    [DataRow("x is not { } v")]
    [DataRow("x is { } v")]
    [DataRow("x is int v")]
    [DataRow("x is not int v")]
    [DataRow("x is var v")]
    [DataRow("x is var (a, b)")]
    [DataRow("x is { Prop: var p }")]
    [DataRow("x is [var first, ..]")]
    [DataRow("1 is (int b)")]
    public void ShouldNotMutateVariableDeclaringPatterns(string patternExpression)
    {
        var target = new IsPatternExpressionMutator();
        var expression = ParseIsPatternExpression(patternExpression);

        var result = target.ApplyMutations(expression, null).ToList();

        result.ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow("x is not null", "x is null")]
    [DataRow("x is { Length: > 0 }", "x is not { Length: > 0 }")]
    [DataRow("x is not int", "x is int")]
    [DataRow("x is { } _", "x is not { } _")]
    [DataRow("TryGet(out var y) is not null", "TryGet(out var y) is null")]
    public void ShouldMutateNonDeclaringAndDiscardPatterns(string patternExpression, string expectedReplacement)
    {
        var target = new IsPatternExpressionMutator();
        var expression = ParseIsPatternExpression(patternExpression);

        var mutation = target.ApplyMutations(expression, null).ShouldHaveSingleItem();

        mutation.OriginalNode.ToString().ShouldBe(patternExpression);
        mutation.ReplacementNode.ToString().ShouldBe(expectedReplacement);
        mutation.DisplayName.ShouldBe("Equality mutation");
    }

    private IsPatternExpressionSyntax GenerateSimpleConstantPattern(bool isNotPattern)
    {
        return ParseIsPatternExpression($"1 is{(isNotPattern ? " not" : string.Empty)} 1");
    }

    private static IsPatternExpressionSyntax ParseIsPatternExpression(string patternExpression)
    {
        var tree = CSharpSyntaxTree.ParseText($@"
using System;

namespace TestApplication
{{
    class Program
    {{
        static void Main(string[] args)
        {{
            var a = {patternExpression};
        }}
    }}
}}");

        return tree.GetRoot()
            .DescendantNodes()
            .OfType<IsPatternExpressionSyntax>()
            .Single();
    }

    public static IEnumerable<object[]> GenerateParenthesizedPatterns
    {
        get
        {
            yield return [ParseIsPatternExpression("1 is (1)"), "1 is not (1)"];
            yield return [ParseIsPatternExpression("1 is (int)"), "1 is not (int)"];
            yield return [ParseIsPatternExpression("\"test\" is ({ Length: 1 })"), "\"test\" is not ({ Length: 1 })"];
            yield return [ParseIsPatternExpression("new[] { 1, 2 } is ([1, _])"), "new[] { 1, 2 } is not ([1, _])"];
        }
    }
}
