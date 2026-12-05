// DEPRECATED: releases are handled by release-please and GitHub Actions (see
// .github/workflows/release.yml and RELEASING.md). This script is kept only as
// an emergency fallback and should be removed after the first successful
// release-please release, together with its npm devDependencies.
const { execSync } = require('child_process');
const readline = require('readline');
const fs = require('fs');
const semver = require('semver');
const packagejson = require('./package.json');

const exec = (command) => execSync(command, { stdio: [0, 1, 2] });
const replaceVersionNumber = (path, oldString, newString) => {
    const fileContent = fs.readFileSync(path, { encoding: 'UTF-8' });
    if (!fileContent.includes(oldString)) {
        throw new Error(`The file at ${path} did not contain ${oldString}!`);
    }
    const oldStringStart = fileContent.indexOf(oldString);
    const oldStringEnd = oldStringStart + oldString.length;
    const updatedFileContent = fileContent.substr(0, oldStringStart) + newString + fileContent.substr(oldStringEnd);
    fs.writeFileSync(path, updatedFileContent, { encoding: 'UTF-8' });
};

const sharedVersionPropsFile = './src/Directory.Build.props';

const oldVersionPrefix = packagejson.versionPrefix;
const oldVersionSuffix = packagejson.versionSuffix;
const oldVersion = oldVersionPrefix + (oldVersionSuffix ? '-' : '') + oldVersionSuffix;

(async () => {
    const { Bumper } = await import('conventional-recommended-bump');
    const { ConventionalChangelog } = await import('conventional-changelog');
    const recommendation = await new Bumper()
        .loadPreset('angular')
        .tag({ prefix: 'dotnet-stryker@' })
        .bump();
    const releaseType = recommendation.releaseType ?? 'patch';
    const suggestedVersion = semver.inc(oldVersionPrefix, releaseType);

    console.log(`Current package version is ${oldVersion}`);
    if (recommendation.releaseType) {
        console.log(`Suggested next version: ${suggestedVersion} (${releaseType} bump based on conventional commits)`);
    } else {
        console.log(`No conventional commits found since last tag. Defaulting to patch bump: ${suggestedVersion}`);
    }

    const rl = readline.createInterface({
        input: process.stdin,
        output: process.stdout
    });

    const input = await new Promise(resolve =>
        rl.question(`What should the new package version be? [${suggestedVersion}] `, resolve));
    rl.close();
    const newVersionNumber = input.trim() || suggestedVersion;
    let commitMessageLines = ['Publish', '', ''];
    let versionPrefix = newVersionNumber;
    let versionSuffix = '';

    if (newVersionNumber.indexOf('-') >= 0) {
        versionPrefix = newVersionNumber.split('-')[0];
        versionSuffix = newVersionNumber.split('-')[1] ?? '';
    }

    console.log('Updating package.json');
    replaceVersionNumber('./package.json', `"version": "${packagejson.version}",`, `"version": "${newVersionNumber}",`);
    replaceVersionNumber('./package.json', `"versionPrefix": "${oldVersionPrefix}",`, `"versionPrefix": "${versionPrefix}",`);
    replaceVersionNumber('./package.json', `"versionSuffix": "${oldVersionSuffix}",`, `"versionSuffix": "${versionSuffix}",`);

    console.log(`Updating version numbers in ${sharedVersionPropsFile}`);
    replaceVersionNumber(sharedVersionPropsFile, `<VersionPrefix>${oldVersionPrefix}</VersionPrefix>`, `<VersionPrefix>${versionPrefix}</VersionPrefix>`);
    replaceVersionNumber(sharedVersionPropsFile, `<VersionSuffix>${oldVersionSuffix}</VersionSuffix>`, `<VersionSuffix>${versionSuffix}</VersionSuffix>`);

    let releaseNotes = '';
    if (!versionSuffix) {
        console.log(`Updating changelog`);
        commitMessageLines.push(`- dotnet-stryker@${newVersionNumber}`);
        const changelogGenerator = new ConventionalChangelog()
            .loadPreset('angular')
            .readPackage()
            .tags({ prefix: 'dotnet-stryker@' });
        for await (const chunk of changelogGenerator.write()) {
            releaseNotes += chunk;
        }
        releaseNotes = releaseNotes.trim();
        const changelogPath = './CHANGELOG.md';
        const changelog = fs.readFileSync(changelogPath, { encoding: 'UTF-8' });
        const marker = '<!-- changelog -->';
        if (!changelog.includes(marker)) {
            throw new Error(`${changelogPath} is missing the '${marker}' insertion marker`);
        }
        fs.writeFileSync(changelogPath, changelog.replace(marker, `${marker}\n\n${releaseNotes}`), { encoding: 'UTF-8' });
    }

    console.log('Updating azure-pipelines.yml');
    replaceVersionNumber('./azure-pipelines.yml', `VersionBuildNumber: $[counter('${oldVersion}', 1)]`, `VersionBuildNumber: $[counter('${versionPrefix}', 1)]`);
    replaceVersionNumber('./azure-pipelines.yml', `PackageVersion: '${oldVersion}'`, `PackageVersion: '${versionPrefix}'`);

    console.log(`Creating commit`);
    exec('git add .');
    exec(`git commit ${commitMessageLines.map(entry => `-m "${entry}"`).join(' ')}`);

    if (!versionSuffix) {
        console.log('Tagging commit');
        const tmpTagFile = '.release-notes.md';
        fs.writeFileSync(tmpTagFile, releaseNotes);
        exec(`git tag -a dotnet-stryker@${newVersionNumber} --cleanup=verbatim -F ${tmpTagFile}`);
        fs.unlinkSync(tmpTagFile);
    }

    console.log(`Pushing commit ${versionSuffix?'':' and tag'}`);
    exec('git push --follow-tags');
    if (!versionSuffix) {
        try {
            execSync(`gh release create dotnet-stryker@${newVersionNumber} --title "dotnet-stryker@${newVersionNumber}" --notes-from-tag`);
            console.log(`Created GitHub release for dotnet-stryker@${newVersionNumber}`);
        } catch (e) {
            console.warn('Failed to create GitHub release:', e.message);
        }
    }
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});