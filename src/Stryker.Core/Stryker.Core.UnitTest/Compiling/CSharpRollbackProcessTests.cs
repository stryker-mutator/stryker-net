using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Shouldly;
using Stryker.Abstractions;
using Stryker.Abstractions.Exceptions;
using Stryker.Configuration.Options;
using Stryker.Core.Compiling;
using Stryker.Core.InjectedHelpers;
using Stryker.Core.Mutants;
using Stryker.Core.MutationTest;
using Stryker.Core.ProjectComponents.SourceProjects;

namespace Stryker.Core.UnitTest.Compiling;

internal class CompilerWrapper(CSharpCompilation compilation) : ICompilationContent
{
    private CSharpCompilation _compilation = compilation;

    public IEnumerable<SyntaxTree> SyntaxTrees => _compilation.SyntaxTrees;

    public void ReplaceSyntaxTree(SyntaxTree original, SyntaxTree updated) => _compilation = _compilation.ReplaceSyntaxTree(original, updated);

    public EmitResult Emit(Stream stream) => _compilation.Emit(stream);
}

[TestClass]
public class CSharpRollbackProcessTests : TestBase
{
    private readonly SyntaxAnnotation _ifEngineMarker = new("Injector", "IfInstrumentationEngine");
    private readonly SyntaxAnnotation _conditionalEngineMarker = new("Injector", "ConditionalInstrumentationEngine");

    private SyntaxAnnotation GetMutationIdMarker(int id) => new("MutationId", id.ToString());

    private SyntaxAnnotation GetMutationTypeMarker(Mutator type) => new("MutationType", type.ToString());

    private static Diagnostic CreateErrorDiagnostic(string id, SyntaxNode node) =>
        Diagnostic.Create(new DiagnosticDescriptor(id, id, id, "Compiler", DiagnosticSeverity.Error, true), node.GetLocation());

    [TestMethod]
    public void RollbackProcess_ShouldRollbackError_RollbackedCompilationShouldCompile()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;

            namespace ExampleProject
            {
                public class Calculator
                {
                    public int ActiveMutation = 1;

                    public string Subtract(string first, string second)
                    {
                        if(ActiveMutation == 1) {
                            return first - second; // this will not compile

                        } else {
                            return first + second;
                        }
                    }
                }
            }
            """);
        var ifStatement = syntaxTree
            .GetRoot()
            .DescendantNodes()
            .First(x => x is IfStatementSyntax);
        var annotatedSyntaxTree = syntaxTree.GetRoot()
            .ReplaceNode(
                ifStatement,
                ifStatement.WithAdditionalAnnotations(GetMutationIdMarker(1), _ifEngineMarker)
            ).SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);
        target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        var rolledBackResult = compilerWrapper.Emit(ms);

        rolledBackResult.Success.ShouldBeTrue();
    }

    [TestMethod]
    public void ShouldRollbackIssueInExpression()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """

            using System;
            using System.Collections.Generic;
            using System.Linq;

            namespace ExampleProject
            {
                public class Test
                {
                    public void SomeLinq()
                    {
                        var list = new List<List<double>>();
                        int[] listProjected = list.Select(l => l.Count()).ToArray();
                    }
                }
            }
            """);
        var options = new StrykerOptions
        {
            MutationLevel = MutationLevel.Complete,
            DiagMode = true
        };
        var codeInjection = new CodeInjection();
        var placer = new MutantPlacer(codeInjection);
        var mutator = new CsharpMutantOrchestrator(placer, options: options);
        var helpers = new List<SyntaxTree>();
        foreach (var (name, code) in codeInjection.MutantHelpers)
        {
            helpers.Add(CSharpSyntaxTree.ParseText(code, path: name, encoding: Encoding.UTF32));
        }

        var mutant = mutator.Mutate(syntaxTree, null);
        helpers.Add(mutant);

        var references = new List<string> {
            typeof(object).Assembly.Location,
            typeof(List<string>).Assembly.Location,
            typeof(Enumerable).Assembly.Location,
            typeof(MemoryMappedFile).Assembly.Location,
            // MutantControl maps the mutant-id file via MemoryMappedFile (MTP runner). ReadInt32 comes from
            // UnmanagedMemoryAccessor, whose reference identity is System.Runtime.InteropServices (loaded by
            // name because the runtime type is forwarded to CoreLib).
            Assembly.Load("System.Runtime.InteropServices").Location,
        };
        Assembly.GetEntryAssembly().GetReferencedAssemblies().ToList().ForEach(a => references.Add(Assembly.Load(a).Location));

        var analyzerResult = TestHelper.SetupProjectAnalyzerResult(
            properties: new Dictionary<string, string>
            {
                { "TargetDir", "" },
                { "AssemblyName", "AssemblyName"},
                { "TargetFileName", "TargetFileName.dll"},
                { "SignAssembly", "true" },
                { "AssemblyOriginatorKeyFile", Path.GetFullPath(Path.Combine("TestResources", "StrongNameKeyFile.snk")) }
            },
            projectFilePath: "TestResources",
            // add a reference to system so the example code can compile
            references: references.ToArray()
        ).Object;

        var rollbackProcess = new CSharpRollbackProcess();
        var input = new MutationTestInput()
        {
            SourceProjectInfo = new SourceProjectInfo(analyzerResult, null)
        };

        var target = new CsharpCompilingProcess(input, rollbackProcess, options, syntaxTrees: helpers);

        using var ms = new MemoryStream();
        var result = target.Compile(ms, null);
        result.RolledbackIds.Count().ShouldBe(2); // should actually be 1 but thanks to issue #1745 rollback doesn't work
    }

    [TestMethod]
    public void ShouldRollbackAllMutationsInsideAExpressionBodyMethod()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            namespace ExampleProject
            {
                class Fake
                {
                    public string DisplayValue { get; set; }
                    public event Action ValueChanged;
                }

                public class Test
                {
                    private Fake AccountNumber = new Fake();
                    // this line triggers a compilation error on purpose
                    protected override void Random() =>
                        AccountNumber.ValueChanged += RefreshAccountNumber;

                    private void RefreshAccountNumber()
                    {
                    }
                }
            }
            """);
        var options = new StrykerOptions
        {
            MutationLevel = MutationLevel.Complete,
            DiagMode = true
        };
        var codeInjection = new CodeInjection();
        var placer = new MutantPlacer(codeInjection);
        var mutator = new CsharpMutantOrchestrator(placer, options: options);
        var helpers = new List<SyntaxTree>();
        foreach (var (name, code) in codeInjection.MutantHelpers)
        {
            helpers.Add(CSharpSyntaxTree.ParseText(code, path: name, encoding: Encoding.UTF32));
        }

        var mutant = mutator.Mutate(syntaxTree, null);

        helpers.Add(mutant);

        var references = new List<string> {
            typeof(object).Assembly.Location,
            typeof(List<string>).Assembly.Location,
            typeof(Enumerable).Assembly.Location,
            // MutantControl maps the mutant-id file via MemoryMappedFile (MTP runner). ReadInt32 comes from
            // UnmanagedMemoryAccessor, whose reference identity is System.Runtime.InteropServices (loaded by
            // name because the runtime type is forwarded to CoreLib).
            typeof(System.IO.MemoryMappedFiles.MemoryMappedFile).Assembly.Location,
            Assembly.Load("System.Runtime.InteropServices").Location,
        };
        Assembly.GetEntryAssembly().GetReferencedAssemblies().ToList().ForEach(a => references.Add(Assembly.Load(a).Location));

        var analyzerResult = TestHelper.SetupProjectAnalyzerResult(
            properties: new Dictionary<string, string>()
            {
                { "TargetDir", "" },
                { "AssemblyName", "AssemblyName"},
                { "TargetFileName", "TargetFileName.dll"},
                { "SignAssembly", "true" },
                { "AssemblyOriginatorKeyFile", Path.GetFullPath(Path.Combine("TestResources", "StrongNameKeyFile.snk")) }
            },
            projectFilePath: "TestResources",
            // add a reference to system so the example code can compile
            references: references.ToArray()
        ).Object;

        var rollbackProcess = new CSharpRollbackProcess();
        var input = new MutationTestInput()
        {
            SourceProjectInfo = new SourceProjectInfo(analyzerResult, null)
        };

        var target = new CsharpCompilingProcess(input, rollbackProcess, options, helpers);

        using var ms = new MemoryStream();

        Action test = () => target.Compile(ms, null);
        test.ShouldThrow<CompilationException>();
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackAllCompileErrors()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;
            namespace ExampleProject
            {
                public class Calculator
                {
                    public int ActiveMutation = 1;

                    public string Subtract(string first, string second)
                    {
                        if (ActiveMutation == 6) {
                            while (first.Length > 2)
                            {
                                return first - second;
                            }
                            while (first.Length < 2)
                            {
                                return second + first;
                            }
                            return null;
                        } else {
                            while (first.Length > 2)
                            {
                                return first + second;
                            }
                            while (first.Length < 2)
                            {
                                return (ActiveMutation == 7 ? second - first : second + first);
                            }
                            return null;
                        }
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();

        var mutantIf = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf,
            mutantIf.WithAdditionalAnnotations(GetMutationIdMarker(6), _ifEngineMarker)
        );
        var y = root.DescendantNodes().OfType<ParenthesizedExpressionSyntax>();
        var mutantCondition = root.DescendantNodes().OfType<ParenthesizedExpressionSyntax>().First(x => x.Expression is ConditionalExpressionSyntax);
        root = root.ReplaceNode(
            mutantCondition,
            mutantCondition.WithAdditionalAnnotations(GetMutationIdMarker(7), _conditionalEngineMarker)
        );

        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);

        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        var rollbackedResult = compilerWrapper.Emit(ms);

        rollbackedResult.Success.ShouldBeTrue();
        ids.ShouldBe(new Collection<int> { 6, 7 });
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackErrorsAndKeepTheRest()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;

            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string AddTwoStrings(string first, string second)
                    {
                        if(ActiveMutation == 8){
                            while (first.Length > 2)
                            {
                                return first - second;
                            }
                            while (first.Length < 2)
                            {
                                return second + first;
                            }
                            return null;
                        }else{if(ActiveMutation == 7){
                            while (first.Length > 2)
                            {
                                return first + second;
                            }
                            while (first.Length < 2)
                            {
                                return second - first;
                            }
                            return null;
                        }else{if(ActiveMutation == 6){
                            while (first.Length == 2)
                            {
                                return first + second;
                            }
                            while (first.Length < 2)
                            {
                                return second + first;
                            }
                            return null;
                        }else{
                            while (first.Length == 2)
                            {
                                return first + second;
                            }
                            while (first.Length < 2)
                            {
                                return second + first;
                            }
                            return null;
                        }}}
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(8), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(7), _ifEngineMarker)
        );

        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        var rollbackedResult = compilerWrapper.Emit(ms);

        rollbackedResult.Success.ShouldBeTrue();
        // validate that only mutation 8 and 7 were rollbacked
        ids.ShouldBe(new Collection<int> { 8, 7 });
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackBlockMutationWhenLocalRollbackFails()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """

            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string this[string key]
                    {
                        get
                        {
                            if (ActiveMutation == 1) { ; } else {
                                if (ActiveMutation == 2) {
                                    return key; // some mutation
                                } else {
                                    return key + key;
                                }
                            }
                        }
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(1), GetMutationTypeMarker(Mutator.Block), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(2), GetMutationTypeMarker(Mutator.String), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);

        compileResult.Success.ShouldBeFalse();
        compileResult.Diagnostics.ShouldHaveSingleItem();
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        var rollbackedResult = compilerWrapper.Emit(ms);

        rollbackedResult.Success.ShouldBeTrue();
        // validate that only the block mutation was rolled back
        ids.ShouldBe(new Collection<int> { 1 });
    }

    [TestMethod]
    public void RollbackProcess_ShouldPreferBlockMutationsWhenSafeModeFindsMixedMutationTypes()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string Value()
                    {
                        if (ActiveMutation == 1) { } else { }
                        if (ActiveMutation == 2) { } else { }
                        var broken = "a" - "b";
                        return broken;
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();
        var blockMutation = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            blockMutation,
            blockMutation.WithAdditionalAnnotations(GetMutationIdMarker(1), GetMutationTypeMarker(Mutator.Block), _ifEngineMarker));
        var stringMutation = root.DescendantNodes().OfType<IfStatementSyntax>().Last();
        root = root.ReplaceNode(
            stringMutation,
            stringMutation.WithAdditionalAnnotations(GetMutationIdMarker(2), GetMutationTypeMarker(Mutator.String), _ifEngineMarker));

        var annotatedSyntaxTree = root.SyntaxTree;
        var brokenStatement = annotatedSyntaxTree.GetRoot().DescendantNodes().OfType<LocalDeclarationStatementSyntax>().Single();
        var compiler = CSharpCompilation.Create("TestCompilation", syntaxTrees: [annotatedSyntaxTree]);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            [CreateErrorDiagnostic("TEST0001", brokenStatement)],
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([1]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RollbackProcess_ShouldOnlyScanChildMutationsForExpressionDiagnostics(bool diagnosticOnExpression)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string Value()
                    {
                        var first = (ActiveMutation == 1 ? "first" : "fallback") + "";
                        var second = (ActiveMutation == 2 ? "second" : "fallback") + "";
                        return first + second;
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();
        var firstMutation = root.DescendantNodes().OfType<ParenthesizedExpressionSyntax>().First();
        root = root.ReplaceNode(
            firstMutation,
            firstMutation.WithAdditionalAnnotations(GetMutationIdMarker(1), _conditionalEngineMarker));
        var secondMutation = root.DescendantNodes().OfType<ParenthesizedExpressionSyntax>().Last();
        root = root.ReplaceNode(
            secondMutation,
            secondMutation.WithAdditionalAnnotations(GetMutationIdMarker(2), _conditionalEngineMarker));

        var annotatedSyntaxTree = root.SyntaxTree;
        var secondDeclaration = annotatedSyntaxTree.GetRoot().DescendantNodes().OfType<LocalDeclarationStatementSyntax>().Last();
        SyntaxNode diagnosticNode = diagnosticOnExpression
            ? secondDeclaration.Declaration.Variables.Single().Initializer!.Value
            : secondDeclaration;
        var compiler = CSharpCompilation.Create("TestCompilation", syntaxTrees: [annotatedSyntaxTree]);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            ImmutableArray.Create(CreateErrorDiagnostic("TEST0002", diagnosticNode)),
            ICSharpRollbackProcess.Mode.Normal,
            false);

        var expectedIds = diagnosticOnExpression ? new[] { 2 } : new[] { 1, 2 };
        ids.OrderBy(id => id).ShouldBe(expectedIds);
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackNearestMutationErasingAssignment()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string Value()
                    {
                        string result;
                        if (ActiveMutation == 1) { } else { result = "first"; }
                        if (ActiveMutation == 2) { } else { result = "second"; }
                        return result;
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();
        var firstMutation = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(firstMutation, firstMutation.WithAdditionalAnnotations(GetMutationIdMarker(1), _ifEngineMarker));
        var secondMutation = root.DescendantNodes().OfType<IfStatementSyntax>().Last();
        root = root.ReplaceNode(secondMutation, secondMutation.WithAdditionalAnnotations(GetMutationIdMarker(2), _ifEngineMarker));

        var annotatedSyntaxTree = root.SyntaxTree;
        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: [annotatedSyntaxTree],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var compilerWrapper = new CompilerWrapper(compiler);
        using var initialStream = new MemoryStream();
        var diagnostic = compiler.Emit(initialStream).Diagnostics.Single(item => item.Id == "CS0165");

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            ImmutableArray.Create(diagnostic),
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([2]);
        using var stream = new MemoryStream();
        compilerWrapper.Emit(stream).Success.ShouldBeTrue();
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackNearestMutationErasingReturn()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string Value()
                    {
                        if (ActiveMutation == 1) { } else { return "first"; }
                        if (ActiveMutation == 2) { } else { return "second"; }
                        var marker = 0;
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();
        var firstMutation = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(firstMutation, firstMutation.WithAdditionalAnnotations(GetMutationIdMarker(1), _ifEngineMarker));
        var secondMutation = root.DescendantNodes().OfType<IfStatementSyntax>().Last();
        root = root.ReplaceNode(secondMutation, secondMutation.WithAdditionalAnnotations(GetMutationIdMarker(2), _ifEngineMarker));

        var annotatedSyntaxTree = root.SyntaxTree;
        var method = annotatedSyntaxTree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: [annotatedSyntaxTree],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            ImmutableArray.Create(CreateErrorDiagnostic("CS0161", method)),
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([2]);
        using var stream = new MemoryStream();
        compilerWrapper.Emit(stream).Success.ShouldBeTrue();
    }

    [TestMethod]
    [Ignore("Not relevant, need to identify a new pattern that triggers safe mode.")]
    public void RollbackProcess_ShouldRollbackMethodWhenLocalRollbackFailsAndNoBlockMutationsFound()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;
            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;
                    public string AddTwoStrings(string first, string second, out string third)
                    {
                        var dummy = "";
                        if(ActiveMutation == 8){
                            while (first.Length > 2)
                            {
                                dummy = first + second;
                            }
                            while (first.Length < 2)
                            {
                                dummy =  second - first;
                            }
                        }else{if(ActiveMutation == 7){
                            while (first.Length > 2)
                            {
                                dummy =  first + second;
                            }
                            while (first.Length < 2)
                            {
                                dummy =  second - first;
                            }
                        }else{if(ActiveMutation == 6){
                            while (first.Length == 2)
                            {
                                dummy =  first + second;
                            }
                            while (first.Length < 2)
                            {
                                dummy =  second + first;
                            }
                        }else{
                            third = "good";
                            while (first.Length == 2)
                            {
                                dummy =  first + second;
                            }
                            while (first.Length < 2)
                            {
                                    dummy =  second + first;
                            }
                            return null;
                        }}}
                    }
                }
            }
            """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(8), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(7), _ifEngineMarker)
        );
        var mutantIf3 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[2];
        root = root.ReplaceNode(
            mutantIf3,
            mutantIf3.WithAdditionalAnnotations(GetMutationIdMarker(6), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        var result = compilerWrapper.Emit(ms);

        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldHaveSingleItem();
        ids = target.RollbackMutationsInError(compilerWrapper, result.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);

        result = compilerWrapper.Emit(ms);
        result.Success.ShouldBeTrue();
        // validate that all mutations are rolled back
        ids.ShouldBe(new Collection<int> { 8, 7, 6 });
    }

    [TestMethod]
    [DataRow("third = \"good\";")]
    [DataRow("(third, _) = (\"good\", 2);")]
    public void RollbackProcess_ShouldRollbackMutationsErasingAssignment(string assignment)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            $$"""
                using System;
                namespace ExampleProject
                {
                    public class StringMagic
                    {
                        public int ActiveMutation = 1;

                        public string AddTwoStrings
                        {
                            get
                            {
                                string first = string.Empty;
                                string second = string.Empty;
                                string third;
                                var dummy = "";
                                if(ActiveMutation == 8){
                                    while (first.Length > 2)
                                    {
                                        dummy = first + second;
                                    }
                                }else{if(ActiveMutation == 7){
                                while (first.Length > 2)
                                    {
                                        dummy =  first + second;
                                    }
                                }else{if(ActiveMutation == 6){
                                   {{assignment}}
                                while (first.Length == 2)
                                    {
                                        dummy =  first + second;
                                    }
                                    while (first.Length < 2)
                                    {
                                        dummy =  second + first;
                                    }
                                }else{
                                   {{assignment}}
                                    while (first.Length == 2)
                                    {
                                        dummy =  first + second;
                                    }
                                    while (first.Length < 2)
                                    {
                                        dummy =  second + first;
                                    }
                                }
                                }
                                }
                                return third;
                            }
                        }
                    }
                }
                """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(8), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(7), _ifEngineMarker)
        );
        var mutantIf3 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[2];
        root = root.ReplaceNode(
            mutantIf3,
            mutantIf3.WithAdditionalAnnotations(GetMutationIdMarker(6), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree> { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference> {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);
        var rollbackResult = compilerWrapper.Emit(ms);
        rollbackResult.Success.ShouldBeFalse();
        // rollback a single assignment erasing mutation
        ids.ShouldBe(new Collection<int> {8});

        ids = target.RollbackMutationsInError(compilerWrapper, rollbackResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);
        rollbackResult = compilerWrapper.Emit(ms);
        rollbackResult.Success.ShouldBeTrue();
        // validate that mutations 8 and 7 were rolled back
        ids.ShouldBe(new Collection<int> { 8, 7 });
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackMutationsErasingAssignmentForOutVariables()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
        """
        using System;
        namespace ExampleProject
        {
            public class StringMagic
            {
                public int ActiveMutation = 1;

                public string AddTwoStrings(out string third)
                {
                    string first = string.Empty;
                    string second = string.Empty;
                    var dummy = "";
                    if(ActiveMutation == 8){
                        while (first.Length > 2)
                        {
                            dummy = first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second - first;
                        }
                    }else{if(ActiveMutation == 7){
                    while (first.Length > 2)
                        {
                            dummy =  first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }else{if(ActiveMutation == 6){
                        third = "good";
                        while (first.Length == 2)
                        {
                            dummy =  first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }else{
                        third = "good";
                        while (first.Length == 2)
                        {
                            dummy =  first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }}}
                    return dummy;
                }
            }
        }
        """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(8), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(7), _ifEngineMarker)
        );
        var mutantIf3 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[2];
        root = root.ReplaceNode(
            mutantIf3,
            mutantIf3.WithAdditionalAnnotations(GetMutationIdMarker(6), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);
        var rollbackResult = compilerWrapper.Emit(ms);

        rollbackResult.Success.ShouldBeTrue();
        // validate that mutations 8 and 7 were rolled back
        ids.ShouldBe(new Collection<int> { 8, 7 });
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackEveryMutationsErasingAssignmentInAggressiveMode()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
        """
        using System;
        namespace ExampleProject
        {
            public class StringMagic
            {
                public int ActiveMutation = 1;

                public string AddTwoStrings(out string third)
                {
                    string first = string.Empty;
                    string second = string.Empty;
                    var dummy = "";
                    if(ActiveMutation == 8){
                        while (first.Length > 2)
                        {
                            dummy = first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }else{if(ActiveMutation == 7){
                    while (first.Length > 2)
                        {
                            dummy =  first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }else{if(ActiveMutation == 6){
                        third = "good";
                        while (first.Length == 2)
                        {
                            dummy =  first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }else{
                        third = "good";
                        while (first.Length == 2)
                        {
                            dummy =  first + second;
                        }
                        while (first.Length < 2)
                        {
                            dummy =  second + first;
                        }
                    }}}
                    return dummy;
                }
            }
        }
        """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(8), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(7), _ifEngineMarker)
        );
        var mutantIf3 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[2];
        root = root.ReplaceNode(
            mutantIf3,
            mutantIf3.WithAdditionalAnnotations(GetMutationIdMarker(6), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Aggressive, false);
        var rollbackResult = compilerWrapper.Emit(ms);

        rollbackResult.Success.ShouldBeTrue();
        // validate that mutations 8 was rolled back in normal mode
        ids.ShouldBe(new Collection<int> { 8 , 7});
    }

    [TestMethod]
    [DataRow("return dummy")]
    [DataRow("throw new Exception()")]
    public void RollbackProcess_ShouldRollbackMutationsErasingEarlyReturn(string statement)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            $$$$"""
                using System;
                namespace ExampleProject
                {
                    public class StringMagic
                    {
                        public int ActiveMutation = 1;

                        public string AddTwoStrings()
                        {
                            string first = string.Empty;
                            string second = string.Empty;
                            var dummy = "";
                            if(ActiveMutation == 8){
                                while (first.Length > 2)
                                {
                                    dummy = first + second;
                                }
                                while (first.Length < 2)
                                {
                                    dummy =  second - first;
                                }
                                {{{{statement}}}};
                            }else{if(ActiveMutation == 7){
                            while (first.Length > 2)
                                {
                                    dummy =  first + second;
                                }
                                while (first.Length < 2)
                                {
                                    dummy =  second + first;
                                }
                            }else{if(ActiveMutation == 6){
                                while (first.Length == 2)
                                {
                                    dummy =  first + second;
                                }
                                while (first.Length < 2)
                                {
                                    dummy =  second + first;
                                }
                                {{{{statement}}}};
                            }else{
                                while (first.Length == 2)
                                {
                                    dummy =  first + second;
                                }
                                while (first.Length < 2)
                                {
                                    dummy =  second + first;
                                }
                                {{{{statement}}}};
                            }}}
                        }
                    }
                }
                """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(8), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(7), _ifEngineMarker)
        );
        var mutantIf3 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[2];
        root = root.ReplaceNode(
            mutantIf3,
            mutantIf3.WithAdditionalAnnotations(GetMutationIdMarker(6), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);
        var rollbackResult = compilerWrapper.Emit(ms);

        rollbackResult.Success.ShouldBeTrue();
        // validate that mutations 8 and 7 were rolled back
        ids.ShouldBe(new Collection<int> { 8, 7 });
    }

    [TestMethod]
    public void RollbackProcess_ShouldRollbackMutationErasingThrowInCatchClause()
    {
        // a mutation erasing the throw of a catch clause lets the catch complete normally, which breaks
        // definite assignment (CS0165) at the use site; the rollback process must attribute it instead of
        // entering safe mode (issue #3783)
        var syntaxTree = CSharpSyntaxTree.ParseText(
        """
        using System;
        namespace ExampleProject
        {
            public class Transformer
            {
                public int ActiveMutation = 1;

                public string Translate(string input)
                {
                    var dummy = 0;
                    if(ActiveMutation == 3){dummy = 2;}else{dummy = 1;}
                    string result;
                    try
                    {
                        result = input.ToUpperInvariant();
                    }
                    catch (Exception e)
                    {
                        if(ActiveMutation == 6){;}else{throw new InvalidOperationException("failed", e);}
                    }
                    return result + dummy;
                }
            }
        }
        """);
        var root = syntaxTree.GetRoot();

        var mutantIf1 = root.DescendantNodes().OfType<IfStatementSyntax>().First();
        root = root.ReplaceNode(
            mutantIf1,
            mutantIf1.WithAdditionalAnnotations(GetMutationIdMarker(3), GetMutationTypeMarker(Mutator.Statement), _ifEngineMarker)
        );
        var mutantIf2 = root.DescendantNodes().OfType<IfStatementSyntax>().ToList()[1];
        root = root.ReplaceNode(
            mutantIf2,
            mutantIf2.WithAdditionalAnnotations(GetMutationIdMarker(6), GetMutationTypeMarker(Mutator.Statement), _ifEngineMarker)
        );
        var annotatedSyntaxTree = root.SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location)
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compileResult = compiler.Emit(ms);
        var compilerWrapper = new CompilerWrapper(compiler);

        var ids = target.RollbackMutationsInError(compilerWrapper, compileResult.Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);
        var rollbackResult = compilerWrapper.Emit(ms);

        rollbackResult.Success.ShouldBeTrue();
        // only the throw erasing mutation should be rolled back, the other mutation must survive
        ids.ShouldBe(new Collection<int> { 6 });
    }


    [TestMethod]
    public void RollbackProcess_ShouldRollbackError_RolledBackCompilationShouldCompileWhenUriIsEmpty()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;

            namespace ExampleProject
            {
                public class Query
                {
                    public int ActiveMutation = 1;

                    public void Break()
                    {
                        if(ActiveMutation == 1)
                        {
                            string someQuery = "test";
                            new Uri(new Uri(string.Empty), "/API?" - someQuery);
                        }
                        else
                        {
                            string someQuery = "test";
                            new System.Uri(new System.Uri(string.Empty), "/API?" + someQuery);
                        }
                    }
                }
            }
            """);
        var ifStatement = syntaxTree
            .GetRoot()
            .DescendantNodes()
            .First(x => x is IfStatementSyntax);
        var annotatedSyntaxTree = syntaxTree.GetRoot()
            .ReplaceNode(
                ifStatement,
                ifStatement.WithAdditionalAnnotations(GetMutationIdMarker(1), _ifEngineMarker)
            ).SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Uri).Assembly.Location),
            });

        var target = new CSharpRollbackProcess();
        var compilerWrapper = new CompilerWrapper(compiler);

        using var ms = new MemoryStream();
        var ids = target.RollbackMutationsInError(compilerWrapper, compiler.Emit(ms).Diagnostics, ICSharpRollbackProcess.Mode.Normal, false);
        compilerWrapper.Emit(ms).Success.ShouldBeTrue();

        // validate that only one of the compile errors marked the mutation as rolled back.
        ids.ShouldBe([1]);
    }

    [TestMethod]
    public void RollbackProcess_ShouldOnlyRaiseExceptionOnFinalAttempt()
    {

        var syntaxTree = CSharpSyntaxTree.ParseText(
            """
            using System;
            namespace ExampleProject
            {
                public class Query
                {
                    public int ActiveMutation = 1;

                    public void Break()
                    {
                        if(ActiveMutation == 1)
                        {
                            string someQuery = "test";
                            new Uri(new Uri(string.Empty), "/API?" - someQuery);
                        }
                        else
                        {
                            string someQuery = "test";
                            new System.Uri(new System.Uri(string.Empty), "/API?" + someQuery);
                        }
                        var error = "a"-"b":
                    }
                }
            }
            """);
        var ifStatement = syntaxTree
            .GetRoot()
            .DescendantNodes()
            .First(x => x is IfStatementSyntax);
        var annotatedSyntaxTree = syntaxTree.GetRoot()
            .ReplaceNode(
                ifStatement,
                ifStatement.WithAdditionalAnnotations(GetMutationIdMarker(1), _ifEngineMarker)
            ).SyntaxTree;

        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: new Collection<SyntaxTree>() { annotatedSyntaxTree },
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: new List<PortableExecutableReference>() {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Environment).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Uri).Assembly.Location),
            });

        var target = new CSharpRollbackProcess();

        using var ms = new MemoryStream();
        var compilerWrapper = new CompilerWrapper(compiler);

        // first compilation will roll back the mutation
        target.RollbackMutationsInError(compilerWrapper, compiler.Emit(ms).Diagnostics, ICSharpRollbackProcess.Mode.Normal, false).ShouldNotBeEmpty();

        // next attempt cannot roll back anything, so it assumes this is not fixable
        target.RollbackMutationsInError(compilerWrapper, compilerWrapper.Emit(ms).Diagnostics, ICSharpRollbackProcess.Mode.LastChance, false).ShouldBeNull();
    }

    private (CSharpCompilation Compiler, CompilerWrapper Wrapper, SyntaxNode Root) CreateAnnotatedCompilation(
        string source,
        int expectedMutantCount,
        Func<int, Mutator> mutatorSelector = null)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var mutantIfs = root.DescendantNodes()
            .OfType<IfStatementSyntax>()
            .Where(i => i.Condition.ToString().StartsWith("ActiveMutation == ", StringComparison.Ordinal))
            .ToList();
        mutantIfs.Count.ShouldBe(expectedMutantCount);
        root = root.ReplaceNodes(mutantIfs, (original, _) =>
        {
            var id = mutantIfs.IndexOf(original) + 1;
            var mutator = mutatorSelector?.Invoke(id) ?? Mutator.Statement;
            return original.WithAdditionalAnnotations(GetMutationIdMarker(id), GetMutationTypeMarker(mutator), _ifEngineMarker);
        });

        var annotatedTree = root.SyntaxTree;
        var compiler = CSharpCompilation.Create("TestCompilation",
            syntaxTrees: [annotatedTree],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            references: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        return (compiler, new CompilerWrapper(compiler), annotatedTree.GetRoot());
    }

    [TestMethod]
    [DataRow("continue")]
    [DataRow("break")]
    public void RollbackProcess_ShouldRollbackGuardedLoopJumpAndPreserveSiblingExits(string jump)
    {
        var (compiler, compilerWrapper, _) = CreateAnnotatedCompilation(
            $$"""
            using System;
            namespace ExampleProject
            {
                public class PatternGuard
                {
                    public int ActiveMutation = 1;

                    public int Sum(int?[] items, bool throwSkip, bool skip, bool flag)
                    {
                        var total = 0;
                        foreach (var item in items)
                        {
                            if (item is not { } @event)
                            {
                                if (ActiveMutation == 1) { ; } else { {{jump}}; }
                            }
                            if (throwSkip)
                            {
                                if (ActiveMutation == 2) { ; } else { throw new InvalidOperationException(); }
                            }
                            if (skip)
                            {
                                if (ActiveMutation == 3) { ; } else { {{jump}}; }
                            }
                            if (flag)
                            {
                                if (ActiveMutation == 4) { ; } else { total += 10; }
                            }
                            total += @event + 1;
                        }
                        return total;
                    }
                }
            }
            """,
            expectedMutantCount: 4,
            mutatorSelector: id => id == 4 ? Mutator.Block : Mutator.Statement);

        using var ms = new MemoryStream();
        var initialResult = compiler.Emit(ms);
        initialResult.Success.ShouldBeFalse();
        initialResult.Diagnostics.ShouldContain(d => d.Id == "CS0165");

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            initialResult.Diagnostics,
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([1]);
        using var reemitStream = new MemoryStream();
        compilerWrapper.Emit(reemitStream).Success.ShouldBeTrue();
    }

    [TestMethod]
    public void RollbackProcess_ShouldNotRollbackContinueInClosedSiblingLoop()
    {
        var (compiler, compilerWrapper, _) = CreateAnnotatedCompilation(
            """
            namespace ExampleProject
            {
                public class PatternGuard
                {
                    public int ActiveMutation = 1;

                    public int Sum(int?[] items)
                    {
                        if (ActiveMutation == 1) { ; } else { return 0; }
                        foreach (var item in items)
                        {
                            if (item is not { } value)
                            {
                                if (ActiveMutation == 2) { ; } else { continue; }
                            }
                        }
                        {
                            int value;
                            return value;
                        }
                    }
                }
            }
            """,
            expectedMutantCount: 2);

        using var ms = new MemoryStream();
        var initialResult = compiler.Emit(ms);
        initialResult.Success.ShouldBeFalse();
        initialResult.Diagnostics.ShouldContain(d => d.Id == "CS0165");

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            initialResult.Diagnostics,
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([1]);
        using var reemitStream = new MemoryStream();
        compilerWrapper.Emit(reemitStream).Success.ShouldBeTrue();
        MutantPlacer.GetAllMutations(compilerWrapper.SyntaxTrees.Single().GetRoot())
            .ShouldContain(m => m.mutantInfo.Id == 2);
    }

    [TestMethod]
    public void RollbackProcess_ShouldNotRollbackLoopContinueForMissingReturn()
    {
        var (_, compilerWrapper, annotatedRoot) = CreateAnnotatedCompilation(
            """
            namespace ExampleProject
            {
                public class StringMagic
                {
                    public int ActiveMutation = 1;

                    public string Value(int[] items)
                    {
                        if (ActiveMutation == 1) { } else { return "first"; }
                        foreach (var item in items)
                        {
                            if (ActiveMutation == 2) { } else { continue; }
                        }
                        var marker = 0;
                    }
                }
            }
            """,
            expectedMutantCount: 2);

        var method = annotatedRoot.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            ImmutableArray.Create(CreateErrorDiagnostic("CS0161", method)),
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([1]);
        using var stream = new MemoryStream();
        compilerWrapper.Emit(stream).Success.ShouldBeTrue();
    }

    [TestMethod]
    public void RollbackProcess_ShouldNotRollbackSwitchBreakAsLoopExit()
    {
        var (compiler, compilerWrapper, _) = CreateAnnotatedCompilation(
            """
            namespace ExampleProject
            {
                public class PatternGuard
                {
                    public int ActiveMutation = 1;

                    public int Sum(int?[] items)
                    {
                        var total = 0;
                        foreach (var item in items)
                        {
                            if (item is not { } value)
                            {
                                if (ActiveMutation == 1) { ; } else { continue; }
                                switch (total)
                                {
                                    case 0:
                                        if (ActiveMutation == 2) { ; } else { break; }
                                        total = -1;
                                        break;
                                }
                            }
                            total += value + 1;
                        }
                        return total;
                    }
                }
            }
            """,
            expectedMutantCount: 2);

        using var ms = new MemoryStream();
        var initialResult = compiler.Emit(ms);
        initialResult.Success.ShouldBeFalse();
        initialResult.Diagnostics.ShouldContain(d => d.Id == "CS0165");

        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            initialResult.Diagnostics,
            ICSharpRollbackProcess.Mode.Aggressive,
            false);

        ids.ShouldBe([1]);
        using var reemitStream = new MemoryStream();
        compilerWrapper.Emit(reemitStream).Success.ShouldBeTrue();
    }

    [TestMethod]
    public void RollbackProcess_ShouldMatchVerbatimIdentifierInFallback()
    {
        var (_, compilerWrapper, annotatedRoot) = CreateAnnotatedCompilation(
            """
            namespace ExampleProject
            {
                public class PatternGuard
                {
                    public int ActiveMutation = 1;

                    public int Sum(int?[] items)
                    {
                        var total = 0;
                        foreach (var item in items)
                        {
                            if (item is not { } @event)
                            {
                                if (ActiveMutation == 1) { ; } else { continue; }
                            }
                            if (total > 0)
                            {
                                if (ActiveMutation == 2) { ; } else { throw new System.InvalidOperationException(); }
                            }
                            total += @event + 1;
                        }
                        return total;
                    }
                }
            }
            """,
            expectedMutantCount: 2);

        var eventIdentifier = annotatedRoot.DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Single(n => n.Identifier.Text == "@event");

        // Pass a null message argument so SimpleDiagnostic.Arguments[0] is null,
        // forcing ExtractIdentifier's IdentifierNameSyntax fallback where Text is
        // "@event" and ValueText is "event".
        var descriptor = new DiagnosticDescriptor("CS0165", "CS0165", "CS0165", "Compiler", DiagnosticSeverity.Error, true);
        var diagnostic = Diagnostic.Create(descriptor, eventIdentifier.GetLocation(), messageArgs: [null]);
        var ids = new CSharpRollbackProcess().RollbackMutationsInError(
            compilerWrapper,
            ImmutableArray.Create(diagnostic),
            ICSharpRollbackProcess.Mode.Normal,
            false);

        ids.ShouldBe([1]);
        using var reemitStream = new MemoryStream();
        compilerWrapper.Emit(reemitStream).Success.ShouldBeTrue();
    }
}
