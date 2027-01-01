using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using Microsoft.Extensions.Logging;
using Stryker.Abstractions;
using Stryker.Abstractions.Options;
using Stryker.Core.Compiling;
using Stryker.Core.MutantFilters;
using Stryker.Core.Mutants;
using Stryker.Core.ProjectComponents;
using Stryker.Core.ProjectComponents.Csharp;
using Stryker.Core.ProjectComponents.TestProjects;
using Stryker.Utilities.Buildalyzer;

namespace Stryker.Core.MutationTest;

public class CsharpMutationProcess : IMutationProcess
{
    private IStrykerOptions _options;
    private IMutantFilter _mutantFilter;
    private readonly ILogger _logger;
    private readonly IFileSystem _fileSystem;

    public CsharpMutationProcess(IFileSystem fileSystem,
        ILogger<CsharpMutationProcess> logger)
    {
        _fileSystem = fileSystem ?? new FileSystem();
        _logger = logger;
    }

    public void SetFilter(IMutantFilter filter) => _mutantFilter = filter;

    public void Mutate(MutationTestInput input, IStrykerOptions options)
    {
        _options = options;
        _mutantFilter ??= MutantFilterFactory.Create(_options, input);
        if (!_mutantFilter.Init(options))
        {
            // filters aborted the run
            _logger.LogInformation("A filter has aborted the run, no mutants will be created");
            return;
        }
        var projectInfo = (ProjectComponent) input.SourceProjectInfo.ProjectContents;
        var orchestrator = new CsharpMutantOrchestrator(new MutantPlacer(input.SourceProjectInfo.CodeInjector), options: _options);
        var compilingProcess = new CsharpCompilingProcess(input, options: _options);

        var semanticModels = projectInfo.GetAllFiles().Cast<CsharpFileLeaf>().ToDictionary(x => x, x => compilingProcess.GetSemanticModel(x.SyntaxTree));
        // Mutate source files
        foreach (var file in semanticModels.Keys)
        {
            _logger.LogDebug("Mutating {FilePath}", file.SyntaxTree.FilePath);
            // Mutate the syntax tree
            var mutatedSyntaxTree = orchestrator.Mutate(file.SyntaxTree, semanticModels[file]);
            // Add the mutated syntax tree for compilation
            file.MutatedSyntaxTree = mutatedSyntaxTree;
            file.SemanticModel = semanticModels[file];
            if (_options.DiagMode)
            {
                _logger.LogTrace("Mutated {FullPath}:{NewLine}{MutatedSyntaxTree}",
                    file.FullPath, Environment.NewLine, mutatedSyntaxTree.GetText());
            }
            // Filter the mutants
            file.Mutants = orchestrator.GetLatestMutantBatch();
            compilingProcess.ReplaceSyntaxTree(file.SyntaxTree, file.MutatedSyntaxTree);
        }

        _logger.LogDebug("{MutantsCount} mutants created", projectInfo.Mutants.Count());

        CompileMutations(input, compilingProcess);
    }

    private void CompileMutations(MutationTestInput input, CsharpCompilingProcess compilingProcess)
    {
        var info = input.SourceProjectInfo;
        var projectInfo = (ProjectComponent)info.ProjectContents;
        using var ms = new MemoryStream();
        using var msForSymbols = _options.DiagMode ? new MemoryStream() : null;
        // compile the mutated syntax trees1
        CompilingProcessResult compileResult;
        try
        {
            compileResult = compilingProcess.Compile(ms, msForSymbols);
        }
        catch (Exception)
        {
            // mark all mutants as CompileError if the compilation failed
            foreach (var mutant in projectInfo.Mutants.Where(x => x.ResultStatus != MutantStatus.Ignored))
            {
                mutant.ResultStatus = MutantStatus.CompileError;
                mutant.ResultStatusReason = "Stryker failed to compile the mutated project";
            }

            throw;
        }
        finally
        {
            // ensure we keep track of any compilation problems, even if the compilation was successful
            foreach (var problem in compilingProcess.Problems)
            {
                input.SourceProjectInfo.LogError(problem);
            }
        }

        foreach (var testProject in info.TestProjectsInfo.AnalyzerResults)
        {
            var injectionPath = TestProjectsInfo.GetInjectionFilePath(testProject, input.SourceProjectInfo.AnalyzerResult);
            if (!_fileSystem.Directory.Exists(testProject.GetAssemblyDirectoryPath()))
            {
                _fileSystem.Directory.CreateDirectory(testProject.GetAssemblyDirectoryPath());
            }

            // inject the mutated Assembly into the test project
            using var fs = _fileSystem.File.Create(injectionPath);
            ms.Position = 0;
            ms.CopyTo(fs);

            if (msForSymbols != null)
            {
                // inject the debug symbols into the test project
                using var symbolDestination = _fileSystem.File.Create(Path.Combine(testProject.GetAssemblyDirectoryPath(), input.SourceProjectInfo.AnalyzerResult.GetSymbolFileName()));
                msForSymbols.Position = 0;
                msForSymbols.CopyTo(symbolDestination);
            }

            _logger.LogDebug("Injected the mutated assembly file into {InjectionPath}", injectionPath);
        }

        if (!compileResult.RolledbackIds.Any())
        {
            return;
        }

        // if a rollback took place, mark the rolled back mutants as status:BuildError
        foreach (var mutant in projectInfo.Mutants
                     .Where(x => compileResult.RolledbackIds.Contains(x.Id)))
        {
            // Ignore compilation errors if the mutation is skipped anyway.
            if (mutant.ResultStatus == MutantStatus.Ignored)
            {
                continue;
            }

            mutant.ResultStatus = MutantStatus.CompileError;
            mutant.ResultStatusReason = "Mutant caused compile errors";
        }
    }

    public void FilterMutants(MutationTestInput input)
    {
        foreach (var file in input.SourceProjectInfo.ProjectContents.GetAllFiles())
        {
            // CompileError is a final status and can not be changed during filtering.
            var mutantsToFilter = file.Mutants.Where(x => x.ResultStatus != MutantStatus.CompileError);
            _mutantFilter.FilterMutants(mutantsToFilter, file, _options);
        }
    }
}
