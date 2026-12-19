# Release procedure

Releases are automated with [release-please](https://github.com/googleapis/release-please) and the [release workflow](.github/workflows/release.yml). The version is autodetected from conventional commits since the last release.

## Release flow

1. A maintainer runs the [release workflow](.github/workflows/release.yml) with **Run workflow** (GitHub → Actions → Release → Run workflow, on `master`).
   This opens a release pull request (`chore(release): dotnet-stryker X.Y.Z`) that bumps the version in `package.json`, `src/Directory.Build.props`, `azure-pipelines.yml` and `CHANGELOG.md`. The version is autodetected from conventional commits since the last release.
2. A second maintainer reviews the release PR: CODEOWNERS requires a review from the maintainers team, and the ruleset on `master` requires an approval from someone other than the person who pushed last.
3. A maintainer merges the release PR.
4. The push of that merge to `master` makes the workflow create the tag `dotnet-stryker@X.Y.Z` and the GitHub release. The `build` job then packs `dotnet-stryker` and `stryker` from the tag.
5. The `publish` job waits for approval on the `nuget-release` environment (maintainers team, self-review blocked), then publishes to NuGet with trusted publishing (OIDC, no API key).

If the approval is rejected or the NuGet push fails, re-run the `publish` job: the tag and source are already correct.

It may take about 15 minutes for the new packages to show up on NuGet.org and in clients. New packages first have to be verified and then indexed before they can be used.

## Choosing the version

### Autodetected version

By default the version is derived from the [conventional commits](https://www.conventionalcommits.org/) on `master` since the last release tag. Pull requests are squash merged, so the **PR title** is the commit message that counts.

| Commit since the last release | Version bump | Example (from 5.2.0) |
|---|---|---|
| `fix:`, `perf:` or `revert:` | patch | 5.2.1 |
| `feat:` | minor | 5.3.0 |
| `feat!:`, `fix!:` or any commit with a `BREAKING CHANGE:` footer | major | 6.0.0 |
| `chore:`, `docs:`, `test:`, `ci:`, `build:`, `style:`, `refactor:` or `deps:` only | no release | no PR is created |

The highest bump among all commits wins. When the last release was a prerelease (for example `5.3.0-rc.1`), a bump keeps the prerelease suffix and raises the patch number (`5.3.1-rc.1`), so use an explicit version when finishing a prerelease series.

### Specific version

To use a specific version instead, run the workflow with the `version` input, for example `6.0.0` for a major release or `5.3.0-rc.1` for a prerelease. The release pull request is opened with that exact version, and merging it releases exactly that version.

The override only applies when there is at least one releasable commit (`fix:`, `feat:` or a breaking change) since the last release. Without one, the run ends with a "Nothing to release" notice and does not create a PR. Add a releasable commit first if you really need a release.

### Nothing to release

A run that finds no releasable commits succeeds without opening a release PR and shows a "Nothing to release" notice on the run summary. This is not an error.

Do **not** edit the release PR by hand: re-running the workflow regenerates it and overwrites manual edits.

## Transition period (Azure Pipelines)

Azure Pipelines keeps running alongside GitHub Actions during the transition. Do **not** approve the Azure "Production" environment for a version that GitHub Actions already published to NuGet: the Azure push would fail on the duplicate version.

## Deprecated: prepare-release.js

`npm run prepare-release` ([prepare-release.js](prepare-release.js)) is deprecated. It is kept only as an emergency fallback and will be removed after the first successful release-please release, together with its npm devDependencies.

## Repository setup (one-time, repo admin / NuGet org owner)

- GitHub App "stryker-release-bot" with contents and pull-requests read/write, installed on the repo. Store its ID and private key as the repo secrets `RELEASE_APP_ID` and `RELEASE_APP_PRIVATE_KEY`.
- Ruleset on `master`: require 1 approval, require code owner review, dismiss stale approvals, and require approval of the most recent push by someone other than the pusher. Let the App bypass nothing; it only pushes to its own `release-please--*` branch.
- Environment `nuget-release`: required reviewers are the maintainers team, prevent self-review, no admin bypass, deployment branches `master` only, and the repository variable `NUGET_USER` (the nuget.org profile name).
- nuget.org trusted publishing policy, owned by the account or org that owns `dotnet-stryker` and `stryker`: repository owner `stryker-mutator`, repository `stryker-net`, workflow file `release.yml`, environment `nuget-release`. Once publishing works, remove the old API key from Azure.
