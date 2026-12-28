using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using Stryker.Abstractions;
using Stryker.Configuration.Options;
using Stryker.Core.Compiling;
using Stryker.Core.InjectedHelpers;
using Stryker.Core.Mutants;
using Stryker.Core.UnitTest.Compiling;

namespace Stryker.Core.UnitTest;

[TestClass]
public class MutateAndCompileTests: TestBase
{
    private readonly CodeInjection _injector = new();

    [TestMethod]
    public void RollbackShouldPreserveDirectives()
    {
        const string source = @"using System.Diagnostics.CodeAnalysis;
namespace Lib;

[Experimental(""MYEXP001"")]
public static class Experimental
{
    public static string? Find(string key) => key == ""alpha"" ? key : null;
}

public static class Consumer
{
    public static int Get(string key)
    {
#pragma warning disable MYEXP001
        // Using out var forces block-level IfInstrumentationEngine mutation on this 1-statement BlockSyntax
        // so rollback unwraps down to the block and exercises directive preservation (commit f74b4cef) rather than failing with MYEXP001.
        return int.TryParse(Experimental.Find(key), out var found) ? found : 0;
#pragma warning restore MYEXP001
    }
}";

        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp14);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        Type[] typeToLoad = [typeof(object), typeof(List<>), typeof(Enumerable), typeof(Nullable<>), typeof(MemoryMappedFile),
            typeof(ExperimentalAttribute), typeof(MemoryMappedViewAccessor)];
        var syntaxTrees = new List<SyntaxTree> { syntaxTree };
        syntaxTrees.AddRange(_injector.GetHelpersSyntaxTreesToInject(parseOptions));
        var mutator = new CsharpMutantOrchestrator(new MutantPlacer(_injector), options: new StrykerOptions
        {
            MutationLevel = MutationLevel.Complete,
        });

        List<MetadataReference> metadataReferences = [.. typeToLoad.Select(t => t.Assembly.Location).Distinct().
            Select(l => MetadataReference.CreateFromFile(l))];
        Assembly.GetAssembly(typeof(MemoryMappedViewAccessor)).GetReferencedAssemblies().Select(Assembly.Load).Select(a => a.Location).
            Distinct().Select(l => MetadataReference.CreateFromFile(l)).ToList().ForEach(metadataReferences.Add);
        var compilation = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: syntaxTrees,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(NullableContextOptions.Enable),
            references: metadataReferences
        );
        var actualNode = mutator.Mutate(syntaxTree, compilation.GetSemanticModel(syntaxTree));

        compilation = compilation.ReplaceSyntaxTree(syntaxTree, actualNode);
        var target = new CSharpRollbackProcess();
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);

        compileResult.Success.ShouldBeFalse();
        var compilerWrapper = new CompilerWrapper(compilation);

        target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        var rollbackedResult = compilerWrapper.Emit(ms);

        rollbackedResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [TestMethod]
    [DataRow("{ continue; }")]
    [DataRow("continue;")]
    [DataRow("{ break; }")]
    public void RollbackShouldRecoverIsNotPatternGuardLoopWithoutSafeMode(string guardBody)
    {
        var source = $$"""
            using System;
            namespace Lib;

            public static class Consumer
            {
                public static int Sum(int?[] items, bool throwSkip, bool skip, bool flag)
                {
                    var total = 0;
                    foreach (var item in items)
                    {
                        if (item is not { } value) {{guardBody}}
                        if (throwSkip) throw new InvalidOperationException();
                        if (skip) continue;
                        if (flag) { total += 10; }
                        total += value + 1;
                    }
                    return total;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);
        compileResult.Success.ShouldBeFalse();
        compileResult.Diagnostics.ShouldContain(d => d.Id == "CS0165");

        var expectedJump = guardBody.Contains("break", StringComparison.Ordinal) ? "break;" : "continue;";
        var guardStatementMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == expectedJump
            && IsInsideIf(m.Mutation.OriginalNode, c => c.Contains("is not", StringComparison.Ordinal)));
        List<int> expectedGuardIds = [guardStatementMutant.Id];
        if (guardBody.StartsWith('{'))
        {
            var guardBlockMutant = mutator.Mutants.Single(m =>
                m.Mutation.Type == Mutator.Block
                && m.Mutation.OriginalNode.ToString() == guardBody
                && IsInsideIf(m.Mutation.OriginalNode, c => c.Contains("is not", StringComparison.Ordinal)));
            expectedGuardIds.Add(guardBlockMutant.Id);
        }
        expectedGuardIds.Sort();

        mutator.Mutants.ShouldContain(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "throw new InvalidOperationException();"
            && IsInsideIf(m.Mutation.OriginalNode, c => c == "throwSkip"));
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "continue;"
            && IsInsideIf(m.Mutation.OriginalNode, c => c == "skip"));
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.Type == Mutator.Block
            && m.Mutation.OriginalNode.ToString() == "{ total += 10; }"
            && IsInsideIf(m.Mutation.OriginalNode, c => c == "flag"));
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.OriginalNode.ToString() == "value + 1" && m.Mutation.ReplacementNode.ToString() == "value - 1");

        var (finalResult, rolledBackIds) = RollbackUntilCompiled(compilation, compileResult, ICSharpRollbackProcess.Mode.Normal);
        finalResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        rolledBackIds.OrderBy(id => id).ShouldBe(expectedGuardIds);
    }

    [TestMethod]
    [DataRow(ICSharpRollbackProcess.Mode.Normal)]
    [DataRow(ICSharpRollbackProcess.Mode.Aggressive)]
    public void RollbackShouldHandleMultipleVariablesFromOneTuplePatternGuard(ICSharpRollbackProcess.Mode mode)
    {
        const string source = """
            namespace Lib;

            public static class Consumer
            {
                public static int Sum((int?, int?)[] items)
                {
                    var total = 0;
                    foreach (var item in items)
                    {
                        if (item is not ({ } a, { } b)) continue;
                        total += a + b;
                    }
                    return total;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);
        compileResult.Success.ShouldBeFalse();

        var cs0165Messages = compileResult.Diagnostics
            .Where(d => d.Id == "CS0165")
            .Select(d => d.GetMessage())
            .ToList();
        cs0165Messages.ShouldContain(m => m.Contains("'a'", StringComparison.Ordinal));
        cs0165Messages.ShouldContain(m => m.Contains("'b'", StringComparison.Ordinal));

        var continueMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement && m.Mutation.OriginalNode.ToString() == "continue;");
        mutator.Mutants.Any(m =>
            m.Mutation.Type == Mutator.Block
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ForEachStatementSyntax foreachStmt
            && foreachStmt.Statement == m.Mutation.OriginalNode).ShouldBeTrue("Expected enclosing foreach body block mutant.");
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.OriginalNode.ToString() == "a + b" && m.Mutation.ReplacementNode.ToString() == "a - b");

        var (finalResult, rolledBackIds) = RollbackUntilCompiled(compilation, compileResult, mode);
        finalResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        rolledBackIds.ShouldBe([continueMutant.Id]);
    }

    [TestMethod]
    [DataRow(ICSharpRollbackProcess.Mode.Normal)]
    [DataRow(ICSharpRollbackProcess.Mode.Aggressive)]
    public void RollbackShouldPreserveAssignedBranchJumpsWhenElseIsGuard(ICSharpRollbackProcess.Mode mode)
    {
        const string source = """
            namespace Lib;

            public static class Consumer
            {
                public static int Sum(int?[] items, bool skip)
                {
                    var total = 0;
                    foreach (var item in items)
                    {
                        if (item is { } value)
                        {
                            if (skip) continue;
                            total += value;
                        }
                        else continue;
                        total += value + 1;
                    }
                    return total;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);
        compileResult.Success.ShouldBeFalse();
        compileResult.Diagnostics.ShouldContain(d => d.Id == "CS0165");

        var elseContinueMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "continue;"
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ElseClauseSyntax);
        mutator.Mutants.Any(m =>
            m.Mutation.Type == Mutator.Block
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax ifStmt
            && ifStmt.Statement == m.Mutation.OriginalNode).ShouldBeTrue("Expected positive-branch block mutant.");
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "continue;"
            && IsInsideIf(m.Mutation.OriginalNode, c => c == "skip"));
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.OriginalNode.ToString() == "value + 1" && m.Mutation.ReplacementNode.ToString() == "value - 1");

        var (finalResult, rolledBackIds) = RollbackUntilCompiled(compilation, compileResult, mode);
        finalResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        rolledBackIds.ShouldBe([elseContinueMutant.Id]);
    }

    [TestMethod]
    public void RollbackShouldPreserveAssignedBranchJumpsForCompoundConditionGuard()
    {
        const string source = """
            namespace Lib;

            public static class Consumer
            {
                public static int Sum(int?[] items, bool skip)
                {
                    var total = 0;
                    foreach (var item in items)
                    {
                        if (item is { } value && value > 0)
                        {
                            if (skip) continue;
                            total += value;
                        }
                        else continue;
                        total += value + 1;
                    }
                    return total;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);
        compileResult.Success.ShouldBeFalse();
        compileResult.Diagnostics.ShouldContain(d => d.Id == "CS0165");

        var elseContinueMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "continue;"
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ElseClauseSyntax);
        var thenBlockMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Block
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax ifStmt
            && ifStmt.Statement == m.Mutation.OriginalNode);
        var skipContinueMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "continue;"
            && IsInsideIf(m.Mutation.OriginalNode, c => c == "skip"));
        var valuePlusOneMutant = mutator.Mutants.Single(m =>
            m.Mutation.OriginalNode.ToString() == "value + 1" && m.Mutation.ReplacementNode.ToString() == "value - 1");

        var (finalResult, rolledBackIds) = RollbackUntilCompiled(compilation, compileResult, ICSharpRollbackProcess.Mode.Normal);
        finalResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        rolledBackIds.ShouldContain(elseContinueMutant.Id);
        rolledBackIds.ShouldNotContain(thenBlockMutant.Id);
        rolledBackIds.ShouldNotContain(skipContinueMutant.Id);
        rolledBackIds.ShouldNotContain(valuePlusOneMutant.Id);
    }

    [TestMethod]
    public void RollbackShouldNotBlameElseGuardWhenDiagnosticIsInsideThenBranch()
    {
        const string source = """
            namespace Lib;

            public static class Consumer
            {
                public static int Sum(int?[] items)
                {
                    var total = 0;
                    foreach (var item in items)
                    {
                        if (item is { } value && items.Length > 0)
                        {
                            total += value;
                        }
                        else
                        {
                            continue;
                        }
                    }
                    return total;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);
        compileResult.Success.ShouldBeFalse();

        var mutatedRoot = compilation.SyntaxTrees.First().GetRoot();
        var guardIf = mutatedRoot.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax>()
            .Single(i => MutantPlacer.FindAnnotations(i).Engine is null);
        compileResult.Diagnostics.Any(d =>
            d.Id == "CS0165"
            && guardIf.Statement.Contains(mutatedRoot.FindNode(d.Location.SourceSpan)))
            .ShouldBeTrue("Expected a CS0165 diagnostic inside the then branch.");

        var elseContinueMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement
            && m.Mutation.OriginalNode.ToString() == "continue;");
        var elseBlockMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Block
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ElseClauseSyntax);

        var (finalResult, rolledBackIds) = RollbackUntilCompiled(compilation, compileResult, ICSharpRollbackProcess.Mode.Normal);
        finalResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        rolledBackIds.ShouldNotContain(elseContinueMutant.Id);
        rolledBackIds.ShouldNotContain(elseBlockMutant.Id);
    }

    [TestMethod]
    public void RollbackShouldNotBlameSiblingBlockGuardWithSameLocalName()
    {
        const string source = """
            using System;
            namespace Lib;

            public static class Consumer
            {
                public static int Sum(int?[] items)
                {
                    var total = 0;
                    foreach (var item in items)
                    {
                        {
                            if (item is not { } value) continue;
                            total += value;
                        }
                        {
                            if (item is not { } value) throw new InvalidOperationException();
                            total += value;
                        }
                    }
                    return total;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);
        compileResult.Success.ShouldBeFalse();
        compileResult.Diagnostics.Count(d => d.Id == "CS0165").ShouldBe(2);

        var firstContinueMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement && m.Mutation.OriginalNode.ToString() == "continue;");
        var secondThrowMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Statement && m.Mutation.OriginalNode.ToString() == "throw new InvalidOperationException();");
        var firstBlockMutant = mutator.Mutants.Single(m =>
            m.Mutation.Type == Mutator.Block
            && m.Mutation.OriginalNode.ToString().Contains("continue;", StringComparison.Ordinal)
            && m.Mutation.OriginalNode.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax parentBlock
            && parentBlock.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ForEachStatementSyntax);

        var (finalResult, rolledBackIds) = RollbackUntilCompiled(compilation, compileResult, ICSharpRollbackProcess.Mode.Normal);
        finalResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        rolledBackIds.OrderBy(id => id).ShouldBe(new[] { firstContinueMutant.Id, secondThrowMutant.Id }.OrderBy(id => id));
        rolledBackIds.ShouldNotContain(firstBlockMutant.Id);
    }

    [TestMethod]
    public void MutateAndCompileShouldPreservePositivePatternBodyMutations()
    {
        const string source = """
            namespace Lib;

            public static class Consumer
            {
                public static int Compute(int? value, int fallback)
                {
                    if (value is { } v) return v + 1;
                    return fallback * 2;
                }
            }
            """;

        var (compilation, mutator) = MutateSource(source);
        using var ms = new MemoryStream();
        var compileResult = compilation.Emit(ms);

        compileResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        mutator.Mutants.ShouldContain(m =>
            m.Mutation.OriginalNode.ToString() == "v + 1" && m.Mutation.ReplacementNode.ToString() == "v - 1");
        mutator.Mutants.ShouldNotContain(m =>
            m.Mutation.ReplacementNode.ToString().Contains("is not", StringComparison.Ordinal));
    }

    private (CSharpCompilation Compilation, CsharpMutantOrchestrator Mutator) MutateSource(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp14);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        Type[] typeToLoad = [typeof(object), typeof(List<>), typeof(Enumerable), typeof(Nullable<>), typeof(MemoryMappedFile),
            typeof(ExperimentalAttribute), typeof(MemoryMappedViewAccessor)];
        var syntaxTrees = new List<SyntaxTree> { syntaxTree };
        syntaxTrees.AddRange(_injector.GetHelpersSyntaxTreesToInject(parseOptions));
        var mutator = new CsharpMutantOrchestrator(new MutantPlacer(_injector), options: new StrykerOptions
        {
            MutationLevel = MutationLevel.Complete,
        });

        List<MetadataReference> metadataReferences = [.. typeToLoad.Select(t => t.Assembly.Location).Distinct().
            Select(l => MetadataReference.CreateFromFile(l))];
        Assembly.GetAssembly(typeof(MemoryMappedViewAccessor)).GetReferencedAssemblies().Select(Assembly.Load).Select(a => a.Location).
            Distinct().Select(l => MetadataReference.CreateFromFile(l)).ToList().ForEach(metadataReferences.Add);
        var compilation = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: syntaxTrees,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithNullableContextOptions(NullableContextOptions.Enable),
            references: metadataReferences
        );
        var mutatedTree = mutator.Mutate(syntaxTree, compilation.GetSemanticModel(syntaxTree));

        return (compilation.ReplaceSyntaxTree(syntaxTree, mutatedTree), mutator);
    }

    private static bool IsInsideIf(SyntaxNode node, Func<string, bool> conditionPredicate) =>
        node.Ancestors()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax>()
            .Any(i => conditionPredicate(i.Condition.ToString()));

    private static (Microsoft.CodeAnalysis.Emit.EmitResult Result, List<int> RolledBackIds) RollbackUntilCompiled(
        CSharpCompilation compilation,
        Microsoft.CodeAnalysis.Emit.EmitResult currentResult,
        ICSharpRollbackProcess.Mode mode)
    {
        var target = new CSharpRollbackProcess();
        var compilerWrapper = new CompilerWrapper(compilation);
        List<int> rolledBackIds = [];

        for (var attempt = 0; attempt < 5 && !currentResult.Success; attempt++)
        {
            var ids = target.RollbackMutationsInError(compilerWrapper, currentResult.Diagnostics, mode, false);
            ids.ShouldNotBeNull();
            rolledBackIds = ids.ToList();
            using var reemitStream = new MemoryStream();
            currentResult = compilerWrapper.Emit(reemitStream);
        }

        return (currentResult, rolledBackIds);
    }
}
