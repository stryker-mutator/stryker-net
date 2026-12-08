using System.Collections.Generic;
using Buildalyzer;

namespace Stryker.Abstractions.ProjectComponents;

public interface ITestProject
{
    IAnalyzerResult AnalyzerResult { get; }

    string ProjectFilePath { get; }

    string ProjectDirectory { get; }

    IEnumerable<ITestFile> TestFiles { get; }
}
