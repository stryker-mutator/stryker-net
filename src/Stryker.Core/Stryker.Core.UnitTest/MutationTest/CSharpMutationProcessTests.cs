using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Shouldly;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Abstractions.ProjectComponents;
using Stryker.Configuration.Options;
using Stryker.Core.MutantFilters;
using Stryker.Core.Mutants;
using Stryker.Core.MutationTest;
using Stryker.Core.ProjectComponents;
using Stryker.Core.ProjectComponents.Csharp;
using Stryker.Core.ProjectComponents.SourceProjects;
using Stryker.Core.ProjectComponents.TestProjects;
using Mutation = Stryker.Abstractions.Mutation;

namespace Stryker.Core.UnitTest.MutationTest;

[TestClass]
public class CSharpMutationProcessTests : TestBase
{
    private string CurrentDirectory { get; }
    private string FilesystemRoot { get; }
    private string SourceFile { get; }

    public CSharpMutationProcessTests()
    {
        CurrentDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        FilesystemRoot = Path.GetPathRoot(CurrentDirectory);
        SourceFile = File.ReadAllText(CurrentDirectory + "/TestResources/ExampleSourceFile.cs");
    }

    private class BlockingFilter : IMutantFilter
    {
        public bool Init(IStrykerOptions options) => false;

        public IEnumerable<IMutant> FilterMutants(IEnumerable<IMutant> mutants, IReadOnlyFileLeaf file,
            IStrykerOptions options) => [];

        public string DisplayName => "Test filter";
        public MutantFilter Type => MutantFilter.Since;
    }

    [TestMethod]
    public void MutateShouldStopEarlyWhenFilterRequestsIt()
    {
        var folder = new FolderComposite();
        folder.Add(new CsharpFileLeaf
        {
            SourceCode = SourceFile,
            SyntaxTree = CSharpSyntaxTree.ParseText(SourceFile)
        });

        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { Path.Combine(FilesystemRoot, "SomeFile.cs"), new MockFileData("SomeFile")},
        });

        var input = new MutationTestInput
        {
            SourceProjectInfo = new SourceProjectInfo(
                TestHelper.SetupProjectAnalyzerResult(
                    projectFilePath: "/c/ProjectUnderTest/ProjectUnderTest.csproj",
                    properties: new Dictionary<string, string>()
                    {
                        { "TargetDir", Path.Combine(FilesystemRoot, "ProjectUnderTest", "bin", "Debug", "netcoreapp2.0") },
                        { "TargetFileName", "ProjectUnderTest.dll" },
                        { "AssemblyName", "AssemblyName" },
                        { "Language", "C#" }
                    },
                    references: [typeof(object).Assembly.Location]).Object,
                new TestProjectsInfo(fileSystem)
                {
                    TestProjects = new List<TestProject> {
                        new(fileSystem, TestHelper.SetupProjectAnalyzerResult(properties: new Dictionary<string, string>()
                        {
                            { "TargetDir", Path.Combine(FilesystemRoot, "TestProject", "bin", "Debug", "netcoreapp2.0") },
                            { "TargetFileName", "TestName.dll" },
                            { "Language", "C#" }
                        }).Object)
                    }
                })
            {
                ProjectContents = folder,
            }
        };

        // create mocks
        var options = new StrykerOptions();

        // setup mocks
        var target = new CsharpMutationProcess(fileSystem, TestLoggerFactory.CreateLogger<CsharpMutationProcess>());
        target.SetFilter(new BlockingFilter());
        target.Mutate(input, options);
        // Verify the created assembly is written to disk on the right location
        var expectedPath = Path.Combine(FilesystemRoot, "TestProject", "bin", "Debug", "netcoreapp2.0", "ProjectUnderTest.dll");
        fileSystem.Path.Exists(expectedPath).ShouldBeFalse();
    }

    [TestMethod]
    public void MutateShouldWriteToDisk_IfCompilationIsSuccessful()
    {
        var folder = new FolderComposite();
        folder.Add(new CsharpFileLeaf
        {
            SourceCode = SourceFile,
            SyntaxTree = CSharpSyntaxTree.ParseText(SourceFile)
        });

        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            { Path.Combine(FilesystemRoot, "SomeFile.cs"), new MockFileData("SomeFile")},
        });

        var input = new MutationTestInput
        {
            SourceProjectInfo = new SourceProjectInfo(
                TestHelper.SetupProjectAnalyzerResult(
                    projectFilePath: "/c/ProjectUnderTest/ProjectUnderTest.csproj",
                    properties: new Dictionary<string, string>()
                    {
                        { "TargetDir", Path.Combine(FilesystemRoot, "ProjectUnderTest", "bin", "Debug", "netcoreapp2.0") },
                        { "TargetFileName", "ProjectUnderTest.dll" },
                        { "AssemblyName", "AssemblyName" },
                        { "Language", "C#" }
                    },
                    references: [typeof(object).Assembly.Location]).Object,
                new TestProjectsInfo(fileSystem)
                {
                    TestProjects = new List<TestProject> {
                        new(fileSystem, TestHelper.SetupProjectAnalyzerResult(properties: new Dictionary<string, string>()
                        {
                            { "TargetDir", Path.Combine(FilesystemRoot, "TestProject", "bin", "Debug", "netcoreapp2.0") },
                            { "TargetFileName", "TestName.dll" },
                            { "Language", "C#" }
                        }).Object)
                    }
                })
            {
                ProjectContents = folder,
            }
        };

        var mockMutants = new Collection<Mutant>() { new() { Mutation = new Mutation() } };

        // create mocks
        var options = new StrykerOptions();
        var orchestratorMock = new Mock<BaseMutantOrchestrator<SyntaxTree, SemanticModel>>(MockBehavior.Strict, options);

        fileSystem.AddDirectory(Path.Combine(FilesystemRoot, "TestProject", "bin", "Debug", "netcoreapp2.0"));

        // setup mocks
        orchestratorMock.Setup(x => x.Mutate(It.IsAny<SyntaxTree>(), It.IsAny<SemanticModel>())).Returns(CSharpSyntaxTree.ParseText(SourceFile));
        orchestratorMock.SetupAllProperties();
        orchestratorMock.Setup(x => x.GetLatestMutantBatch()).Returns(mockMutants);

        var target = new CsharpMutationProcess(fileSystem, TestLoggerFactory.CreateLogger<CsharpMutationProcess>());

        target.Mutate(input, options);

        // Verify the created assembly is written to disk on the right location
        var expectedPath = Path.Combine(FilesystemRoot, "TestProject", "bin", "Debug", "netcoreapp2.0", "ProjectUnderTest.dll");
        fileSystem.ShouldContainFile(expectedPath);
    }
}
