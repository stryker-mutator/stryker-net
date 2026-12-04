# Release procedure

Releases are automated with [release-please](https://github.com/googleapis/release-please)
and the [release workflow](.github/workflows/release.yml). The version is
autodetected from conventional commits since the last release.

## Release flow

1. Every push to `master` makes release-please keep one release pull request up
   to date (`chore(release): dotnet-stryker X.Y.Z`). It bumps the version in
   `package.json`, `src/Directory.Build.props`, `azure-pipelines.yml` and
   `CHANGELOG.md`.
2. A second maintainer reviews the release PR: CODEOWNERS requires a review
   from the maintainers team, and the ruleset on `master` requires an approval
   from someone other than the person who pushed last.
3. A maintainer merges the release PR. release-please creates the tag
   `dotnet-stryker@X.Y.Z` and the GitHub release.
4. The `build` job packs `dotnet-stryker` and `stryker` from the tag.
5. The `publish` job waits for approval on the `nuget-release` environment
   (maintainers team, self-review blocked), then publishes to NuGet with
   trusted publishing (OIDC, no API key).

If the approval is rejected or the NuGet push fails, re-run the `publish` job:
the tag and source are already correct.

It may take about 15 minutes for the new packages to show up on NuGet.org and
in clients. New packages first have to be verified and then indexed before they
can be used.

## Overriding the version

The version is autodetected from conventional commits since the last release:
`fix:` gives a patch bump, `feat:` a minor bump, and `!` or `BREAKING CHANGE:`
a major bump.

To override the suggestion after seeing it, merge a commit to `master` whose
body contains the footer `Release-As: X.Y.Z`. For example, an empty-commit PR
titled `chore: release 6.0.0` with that footer, or a squash-merge body that
contains it. The release PR regenerates with that version. This also works for
prereleases (`Release-As: 5.3.0-rc.1`).

Do **not** edit the release PR by hand: the next push to `master` regenerates it.

## Transition period (Azure Pipelines)

Azure Pipelines keeps running alongside GitHub Actions during the transition.
Do **not** approve the Azure "Production" environment for a version that
GitHub Actions already published to NuGet: the Azure push would fail on the
duplicate version.

## Deprecated: prepare-release.js

`npm run prepare-release` ([prepare-release.js](prepare-release.js)) is
deprecated. It is kept only as an emergency fallback and will be removed after
the first successful release-please release, together with its npm
devDependencies.

## Repository setup (one-time, repo admin / NuGet org owner)

- GitHub App "stryker-release-bot" with contents and pull-requests
  read/write, installed on the repo. Store its ID and private key as the repo
  secrets `RELEASE_APP_ID` and `RELEASE_APP_PRIVATE_KEY`.
- Ruleset on `master`: require 1 approval, require code owner review, dismiss
  stale approvals, and require approval of the most recent push by someone
  other than the pusher. Let the App bypass nothing; it only pushes to its own
  `release-please--*` branch.
- Environment `nuget-release`: required reviewers are the maintainers team,
  prevent self-review, no admin bypass, deployment branches `master` only, and
  the repository variable `NUGET_USER` (the nuget.org profile name).
- nuget.org trusted publishing policy, owned by the account or org that owns
  `dotnet-stryker` and `stryker`: repository owner `stryker-mutator`,
  repository `stryker-net`, workflow file `release.yml`, environment
  `nuget-release`. Once publishing works, remove the old API key from Azure.
