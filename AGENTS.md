# AI Agent Instructions for Stryker.NET

Always follow [agent behavior](.github/instructions/taming-copilot.instructions.md),
[commit conventions](.github/instructions/conventional-commit.instructions.md),
[security](.github/instructions/security-and-owasp.instructions.md), and
[commenting](.github/instructions/self-explanatory-code-commenting.instructions.md).

Read task-specific guidance for [Markdown](.github/instructions/markdown.instructions.md),
[C#](.github/instructions/csharp.instructions.md),
[Azure Pipelines](.github/instructions/azure-devops-pipelines.instructions.md),
[GitHub Actions](.github/instructions/github-actions-ci-cd-best-practices.instructions.md),
or [running Stryker](.github/skills/run-stryker/SKILL.md).

## Project Overview

Stryker.NET mutation-tests .NET projects. See [README.md](README.md) for
features and [docs](docs/) for usage. In `src/`, `Stryker.CLI` is the entry
point, `Stryker.Core` is the mutation engine, and `Stryker.TestRunner*` contains
test execution and the VsTest/MTP adapters. `Stryker.Configuration`,
`Stryker.Abstractions`, and `Stryker.Utilities` hold options and shared code.
Integration fixtures are in `integrationtest/TargetProjects`; assertions
are in `integrationtest/Validation`.

## Contributing Workflow

### Pre requisites

Before starting work, use `gh` to check for related issues and PRs. If a
match exists, review or comment on the existing PR instead of duplicating
it. If there is only an issue, coordinate there and link the implementation
PR to it.

### Code Standards

- Follow the repository's `.editorconfig` and [Microsoft C# coding guidelines](https://docs.microsoft.com/en-us/dotnet/csharp/programming-guide/inside-a-program/coding-conventions)
- Create or edit unit tests or integration tests for all changes
- Update documentation when adding features

### Pull Request Title Convention

PR titles become squash commit subjects. Always use Angular-style format:
- Format: `<type>(<scope>): <subject>`
- Types: `feat`, `fix`, `docs`, `style`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`, `revert`
- Scope: The file or group of files affected (optional but recommended)
- Subject: A short, imperative description (present tense)
- Example: `feat(mutators): add string mutator support`

### Running Tests

- **Unit tests**: Use #tool:execute/runTests or `dotnet test`. Run
  `dotnet test` for the MTP suite from its test project directory, where
  `global.json` selects Microsoft.Testing.Platform.
- **Integration tests**:
  - On **Windows**: Run `.\integration-tests.ps1` in the root of the repo (PowerShell 7 recommended)
  - On **macOS/Linux**: Run `pwsh ./integration-tests.ps1` in the root of the repo (requires [PowerShell 7](https://learn.microsoft.com/en-us/powershell/scripting/install/installing-powershell))
- Always run unit tests and integration tests after making a change
- When changing MTP host reuse, cover `IsStaticValue` and `MustBeTestedInIsolation` independently: exact coverage can require early activation without marking a mutant static.
- For the MTP concurrency fixture, calibrate kill-count bounds separately from exact concurrency parity and disable MSBuild worker reuse in redirected fixture subprocesses.
- Run the integration script or generate a fresh mutation report before invoking report-based validation directly; the validator can otherwise read a report from an earlier checkout.

### Testing Locally

Build and run `dotnet <path-to-Stryker.CLI.dll>` from the target directory:
- **Solution context mode**: Run Stryker.NET from the root of a project containing a solution file (`.sln`). In this mode, Stryker.NET will analyze the solution and run mutation testing on all projects in the solution.
- **Project context mode**: Run Stryker.NET from the root of a project containing a project file (`.csproj`). In this mode, Stryker.NET will analyze the project and run mutation testing on that specific project.
- **Test Context mode**: Run Stryker.NET in a directory with a test project file (`.csproj`) and specify the path to the target project using the `--project` option. In this mode, Stryker.NET will analyze the specified target project and run mutation testing on it, while using the test project for running tests.

### Running Stryker on itself

To avoid locked assemblies, use the official NuGet tool
(`dotnet tool install dotnet-stryker`, then `dotnet stryker`) or run
[`stryker-on-stryker.ps1`](stryker-on-stryker.ps1) to build and invoke the local CLI.

## Adding a mutator

When adding a mutator see the full guide in [adding_a_mutator.md](adding_a_mutator.md).
