# Issues attributes

## overview
Part of maintainers responsibilities is to help triage issues. While this is not a strict requirement, it is highly appreciated if you can help us with this, also it can be a good way to get familiar with the project and the community.
The intent of this document is to provide some shared understanding on what various labels mean, and how to use them with other github features.


## Triaging an issue
Triaging an issue means performing a first assessment of it and provide insights on it using labels and attributes.
More specifically, triaging an issue means:
- discriminating between a bug, a feature request or a task (more on this below). This is done using the new `type` github attribute.
- providing an indication of its priority relative to other issues. This is done using the new `priority` github attribute.
- adding at least an `area` or `feat` label. Liaise with another maintainer if you are unsure which label to use.
- you can also provide an estimate of the effort required to implement the issue, using the `effort` attribute. You should do this only if an idea on how to address the issue.

## Issue types
Recently github introduced a new attribute called `type` that can be used to indicate the type of issue.

### Bug
A bug describes a behavior that is not consistent with the **documented behavior** of the system. In case of Stryker.Net, this may mean that mutation reports contains invalid results, such as a mutation flagged as survived while it is known to be killed by the tests, or failing to support some specific project structure.
More often than not, a user will report an unexpected behavior of the system that existing documentation does not cover. It is then up to the one doing the triage to determine if it is a bug, a feature request a lack of documentation.

Here are some examples provided for guidance
- if Stryker interrupts the run with an exception and a stacktrace, it is always a bug
- if Stryker fails to mutate a project that was supported by previous versions, this is often, but not always, a bug.
- if Stryker does not support the newest framework or compiler version, this is a feature request, not a bug
- if Stryker does not support an alternative net based SDK (eg Unity), this is a feature request.
- if Stryker generates results that varies between runs, this is a bug

### Feature request
A feature request is a request for a new functionality or an improvement to an existing one. A feature request may be explicitly requested by a user, or it may be described as a bug (see above paragraph).

A request to update or complete the documentation is a `Task`, not a feature request.

### Task
A task is a request for a change that does not affect the behavior of the system. Task are usually opened by maintainers to track work that needs to be done, such as refactoring, updating dependencies, or improving documentation. Tasks are usually not opened by users.

## Labels
Disclaimer: this list may not be up to date as it is easy to add/edit or remove labels. Please update this document if you notice any discrepancies.

### Area labels 
Area labels start with `Area:` and are used to indicate which part of the project is affected by the issue. This as several benefits:
- it eases spotting duplicates
- it eases discovering 'hot spots' in the project, that is a port of the project that is under stress due to many issues or strong expectations from the community
- it provides crucial information when undertaking a refactoring or even rewriting a part of the project, as it can help to understand the impact of the change.


Note all `Area:xxx` labels share the same color to ease identification.

- `Area: Buildalyzer`: the issue relates to when Stryker analyzes the project to extract information about it, such as the target framework, the test framework, the references, etc.
- `Area: CLI`: the issue relates to the command line interface, such as the arguments, the output, etc.
- `Area: Configuration`: the issue relates to the configuration of Stryker, such as the `stryker-config.json` file, the command line arguments, etc.
- `Area: Compiling`: the issue relates to the compilation of the project, such as the build process, the compiler, etc.
- `Area: Documentation`: the issue relates to the documentation of Stryker, such as the README, the wiki, the website, etc.
- `Area: Filters`: the issue relates to the filters that are applied to the mutants, the `--ignore-mutants` option, etc.
- `Area: Ignore method filter`: the issue relates to the filter that ignores mutants based on the `--ignore-methods` option. A specific Area has been added as it is currently a hot spot in the project, with many issues and PRs related to it.
- `Area: Initial build`: the issue relates to whebn Stryker builds the project for the first time, before any mutation testing is performed.
- `Area: initialization`: the issue relates to the initialization of Stryker, such as identifying the projects to be mutated
- `Area: MTP Runner`: the issue relates to the runner that supports the Microsoft Test Platform, which is used to run the tests in Stryker.
- `Area: Mutating`: the issue relates to the mutation process, i.e. the generation of mutants.
- `Area: Mutation Test`: the issue relates to the mutation testing process, i.e. the execution of the tests on the mutants without any specific focus on the runner
- `Area: Mutator`: the issue to relates to one or more mutators, which are the components that generate mutants from the original code.
- `Area: Reporters`: the issue relates to the reporters that generate the mutation testing report, such as the HTML reporter, the JSON reporter, etc.
- `Area: VsTestRunner`: the issue relates to the runner that supports the Visual Studio Test Platform, which is used to run the tests in Stryker.

### Feature labels
Feature labels start with `feat:` and are used to indicate which feature is affected by the issue. They are similar to Area labels, but are linked to features and typically encompass several Area labels.

Like Area labels, all `feat:xxx` labels share the same color to ease identification.

- `Feat: baseline`: the issue relates to the baseline feature, which is used to compare the results of a mutation testing run with a previous run.
- `Feat: coverage analysis`: the issue relates to the coverage analysis feature, which is used to determine which mutants are covered by the tests.
- `Feat: solution run`: the issue relates to the solution run feature, which is used to run Stryker on a solution with multiple projects.

### State related labels
State related labels are used to indicate the state of the issue. They are not mutually exclusive and can be used in combination with other labels. Note that github now have a 'state' attribute, but it does not provide the desired granularity.

**State labels** are important as they will impact decisions on how to deal with the issue.
- `workaround` : the issue has a known workaround that can be used to mitigate the impact of the issue. This is important information for users and maintainers, as it can help to prioritize the issue and to decide on the best course of action.
- `! Need more info !` : the issue needs more information from the reporter so someone can triage or work on it. If an issue stay too long in this state, it may be closed as `stale` or `invalid`.
- `Repro Needed` : Similar to `! Need more info !`. the issue needs a reproduction from the reporter so someone can work on it. If an issue stay too long in this state, it may be closed as `stale` or `invalid`. 
- `Fixed` : a fix/implementation has been merged and will be available in the next release. This is important information for users and maintainers, as it can help to prioritize the issue and to decide on the best course of action. When a release is done, the issue should be closed.
- `On Hold`: the issue is on hold and will not be worked on for now. Use this when the issue depends on some external dependency or when work on will be stopped for a long time for any reason.

### Descriptive labels
Descriptive labels are used to provide additional information about the issue. They are not mutually exclusive and can be used in combination with Area and Feature labels.

- `AI assisted`: the issue was created with the assistance of an AI tool. This is used for statistical purposes and to track the adoption of AI tools in the project.
- `Bug`: the issue is a bug. This label is the original label used to indicate a bug, but it is now superseded by the `type: bug` attribute. It is kept for backward compatibility and to ease the transition to the new attribute.
- `Feature request`: the issue is a feature request. This label is the original label used to indicate a feature request, but it is now superseded by the `type: feature` attribute. It is kept for backward compatibility and to ease the transition to the new attribute.
- `Rollback success`: this issue relates to a compilation error induced by the mutation process but was successfully rolled back by Stryker. We see those neither as bugs nor as feature request, but those aer signals that the mutation process may be improved to reduce the number of these.
- `hacktoberfest`: the issue was created during the Hacktoberfest event. This is used for statistical purposes and to track the adoption of Hacktoberfest in the project.
- `hacktoberfest-accepted`: the issue was created during the Hacktoberfest event and has been accepted as a valid contribution. This is used for statistical purposes and to track the adoption of Hacktoberfest in the project.
- `good first issue`: the issue is a good first issue for new contributors. This is used to indicate that the issue is suitable for new contributors and does not require deep knowledge of the project.
- `Breaking`: indicates that fixing the bug/implementing the feature will introduce a breaking change. This is important information for users and maintainers, as it can help to prioritize the issue and to decide on the best course of action. This flagged is also used on `PR` to signal a breaking change.
- `Require support for custom build`: indicates that fixing the bug/implementing the feature will require support for a custom build process. This marks an issue/feature request that can not be supported by the current project analysis logic.

### Priority attribute
The github priority attribute provide 4 levels of priority: Low, Medium, High and Urgent.
The priority attribute is the single source of priority information, that is issue should be handled in their priority order, disregarding other attributes, such as either it is a bug or a feature request. 

**Note that priority remains a hint, neither contributors or maintainers are obliged to follow it.** 

As a team, we prioritize stability and quality over new features, hence:
- Feature requests default to `Low` priority. If a feature is strongly aligned with Stryker roadmap, it may be upgraded to `Medium` priority. If a feature is strongly requested by the community, it may be upgraded to `High` priority.
- Bugs default to `High` priority. If a bug results in a inconvenience for users, it should be downgraded to `Medium` priority. If a bug has a workaround, it may be downgraded to `Low` priority, same if the bug only occurs in very specific scenarios.
- Regression bugs default to `Urgent` priority. If a regression bug has a workaround, it may be downgraded to `High` priority.
- Task default to `Medium` priority. If a task is not urgent, it may be downgraded to `Low` priority.

## How priority should be interpreted

### Urgent
Any maintainer available should work on it as soon as possible. Usually this means the fix is handled by the maintainer that triaged the issue. If he/she can't for any reason, he/she should find another maintainer to work on it.

An `Urgent` fix (or feature) warrants a release as soon as possible.

### High
Any maintainer available should work on it as soon as possible, with the objective to fix it in the next release.

### Medium
This covers fixes and features that should be dealt with within a few months.

### Low
Any one could work on this, but we recommand picing those on an opportunity basis, such as when working on a higher priority issue within the same overall area.