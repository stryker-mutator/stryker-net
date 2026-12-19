// Opens or updates the release pull request in manifest mode with a version override.
// The release-please action only honours `release-as` outside manifest mode, so this
// uses the library's manifest API, which keeps the configured extra-file updates.
const { GitHub, Manifest } = require('release-please');

async function main() {
  const [owner, repo] = process.env.GITHUB_REPOSITORY.split('/');
  const releaseAs = process.env.RELEASE_AS;
  const branch = process.env.TARGET_BRANCH;

  const github = await GitHub.create({ owner, repo, token: process.env.GITHUB_TOKEN, defaultBranch: branch });
  const manifest = await Manifest.fromManifest(
    github,
    branch,
    'release-please-config.json',
    '.release-please-manifest.json',
    {},
    undefined,
    releaseAs
  );

  const pullRequests = (await manifest.createPullRequests()).filter(Boolean);
  if (pullRequests.length === 0) {
    // Same outcome as the release-please action when nothing is releasable: no pull request, no failure.
    const message = `No release pull request was created: there are no releasable commits (feat, fix, or a breaking change) on ${branch} since the last release, so the requested version ${releaseAs} was not applied.`;
    console.log(`::notice title=Nothing to release::${message}`);
    return;
  }
  const pr = pullRequests[0];
  if (!pr.title.toString().includes(releaseAs)) {
    throw new Error(`Release pull request "${pr.title}" does not carry the requested version ${releaseAs}.`);
  }
  console.log(`Release pull request #${pr.number} on ${pr.headBranchName}`);
}

main().catch((error) => {
  console.error(error);
  process.exit(1);
});
