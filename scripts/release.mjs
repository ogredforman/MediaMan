// Local release (PLAN 4.14, ADR 0014): the version lives only in the tag. Checks main is clean and pushed, the tag is
// free and the current schema has its migration fixture, runs lint and the tests, builds the Windows installer with
// that version, writes SHA256SUMS.txt and publishes a GitHub release with gh, which creates the tag on the pushed
// commit. No version commit, and no tag to make by hand.
//
//   npm run release -- v0.3.0          (or 0.3.0; X.Y.Z-suffix for a test release)
//   npm run release -- v0.3.0 --ci     release.yml only: skips the branch checks and the tests, which CI ran

import { spawnSync } from 'node:child_process';
import { createReadStream, existsSync } from 'node:fs';
import { copyFile, mkdir, readdir, rm, writeFile } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { failer, root } from './lib/pinned.mjs';

const fail = failer('release');
const semver = /^v?(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)$/;
const migrations = path.join(root, 'server', 'src', 'MediaMan.Data', 'Migrations');
const fixtures = path.join(root, 'server', 'tests', 'fixtures', 'databases');

/** Runs git and returns its trimmed output; a failure ends the release with `what` and git's own message. */
function git(args, what) {
  const result = spawnSync('git', args, { cwd: root, encoding: 'utf8' });
  if (result.error) fail(`couldn't ${what} (${result.error.message}). Is git on PATH?`);
  if (result.status !== 0) fail(`couldn't ${what}: ${result.stderr.trim()}`);
  return result.stdout.trim();
}

/** Runs a fixed command line (npm is npm.cmd on Windows, which only a shell runs) with its output shown. */
function run(commandLine, what, env = process.env) {
  const result = spawnSync(commandLine, { cwd: root, stdio: 'inherit', shell: true, env });
  if (result.error) fail(`couldn't ${what} (${result.error.message}).`);
  if (result.status !== 0) fail(`${what} failed; see the output above.`);
}

const sha256Of = (file) => new Promise((resolve, reject) => {
  const hash = createHash('sha256');
  createReadStream(file).on('data', (chunk) => hash.update(chunk)).on('end', () => resolve(hash.digest('hex'))).on('error', reject);
});

const args = process.argv.slice(2);
const ci = args.includes('--ci');
const version = args.find((arg) => arg !== '--ci')?.match(semver)?.[1];
if (version === undefined) fail('usage: npm run release -- vX.Y.Z (or vX.Y.Z-suffix for a test release), e.g. npm run release -- v0.3.0');
const tag = `v${version}`;
const started = Date.now();

if (!ci) {
  const branch = git(['rev-parse', '--abbrev-ref', 'HEAD'], 'read the current branch');
  if (branch !== 'main') fail(`releases are cut from main, but ${branch} is checked out. Run git switch main, then try again.`);
  if (git(['status', '--porcelain'], 'read the working tree status') !== '') {
    fail('the working tree has uncommitted changes. Commit or stash them, then try again.');
  }
  // The terminal is passed straight through: ssh (Windows OpenSSH in particular) can only ask for a key passphrase
  // when it has the console, and git's own error then shows above.
  const fetch = spawnSync('git', ['fetch', '--quiet', 'origin', 'main'], { cwd: root, stdio: 'inherit' });
  if (fetch.error || fetch.status !== 0) fail("couldn't fetch origin (see above). Check that git fetch origin works, then try again.");
  // gh tags the commit on GitHub, so it must be there.
  if (git(['rev-parse', 'HEAD'], 'read HEAD') !== git(['rev-parse', 'refs/remotes/origin/main'], 'read origin/main')) {
    fail('main and origin/main differ. Push or pull until they match (git status shows which), then try again.');
  }
}
const head = git(['rev-parse', 'HEAD'], 'read HEAD');

if (git(['tag', '--list', tag], 'list the tags') !== '') fail(`${tag} already exists. Pick the next version.`);
// --exit-code: 0 found, 2 not found, anything else (network, auth) is not an answer.
const remoteTag = spawnSync('git', ['ls-remote', '--exit-code', '--tags', 'origin', `refs/tags/${tag}`], { cwd: root, stdio: ['inherit', 'ignore', 'inherit'] });
if (remoteTag.status === 0) fail(`${tag} already exists on origin. Pick the next version.`);
if (remoteTag.status !== 2) fail(`couldn't check the tags on origin (git ls-remote exited ${String(remoteTag.status)}). Check that git fetch origin works.`);

// A release can't change the schema without a fixture, or the next release couldn't prove it upgrades its data.
const headMigration = (await readdir(migrations))
  .filter((file) => /^\d{14}_\w+\.cs$/.test(file))
  .map((file) => file.slice(0, -'.cs'.length))
  .sort()
  .at(-1) ?? fail(`no migrations found in ${path.relative(root, migrations)}.`);
const fixture = path.join(fixtures, `${headMigration}.sql`);
if (!existsSync(fixture)) {
  fail(`there's no migration fixture for the current schema (${headMigration}). Add ${path.relative(root, fixture)} with npm run fixture:database, commit and push it, then try again.`);
}

const gh = spawnSync('gh', ['--version'], { stdio: 'ignore' });
if (gh.error || gh.status !== 0) fail('gh (GitHub CLI) is not installed or not on PATH: https://cli.github.com, then gh auth login.');

if (!ci) {
  run('npm run lint', 'npm run lint');
  run('npm test', 'npm test');
}

// VERSION sets the server's <Version> (server/Directory.Build.props) and the installer's (scripts/package-win.mjs).
// Unsigned for now (PLAN 2.5.4): electron-builder mustn't pick up a signing certificate it finds on this machine.
run('npm run package:win', 'build the installer', { ...process.env, VERSION: version, CSC_IDENTITY_AUTO_DISCOVERY: 'false' });

const release = path.join(root, 'dist', 'release');
const sources = path.join(root, 'dist', 'sources');
const files = [
  path.join(root, 'dist', 'installer', `MediaMan-Setup-${version}-x64.exe`),
  ...(await readdir(sources)).filter((name) => name.endsWith('-source.tar.gz')).map((name) => path.join(sources, name)),
];
await rm(release, { recursive: true, force: true });
await mkdir(release, { recursive: true });
const sums = [];
for (const file of files) {
  if (!existsSync(file)) fail(`${path.relative(root, file)} is missing; the installer build didn't produce it.`);
  await copyFile(file, path.join(release, path.basename(file)));
  sums.push(`${await sha256Of(file)}  ${path.basename(file)}`);
}
await writeFile(path.join(release, 'SHA256SUMS.txt'), `${sums.join('\n')}\n`);

const notes = path.join(release, 'notes.md');
await writeFile(notes, `MediaMan ${version} for Windows (x64). Download \`MediaMan-Setup-${version}-x64.exe\` and run it.

The installer isn't code-signed yet, so Windows SmartScreen may warn about it: choose **More info**, then
**Run anyway**. Installing over an older version keeps your libraries, watch progress and sign-in.
\`SHA256SUMS.txt\` lists each file's SHA-256; the \`*-source.tar.gz\` files are the source of the bundled
GPL tools (MPV and jellyfin-ffmpeg).
`);
const assets = [...files.map((file) => path.join(release, path.basename(file))), path.join(release, 'SHA256SUMS.txt')];
// 0.x versions and X.Y.Z-suffix versions are prereleases.
const prerelease = version.startsWith('0.') || version.includes('-') ? ['--prerelease'] : [];
const create = spawnSync('gh', ['release', 'create', tag, ...assets, '--target', head, '--title', `MediaMan ${version}`,
  '--notes-file', notes, '--generate-notes', ...prerelease], { cwd: root, stdio: 'inherit' });
if (create.error || create.status !== 0) fail(`gh release create failed (see above). Check gh auth status; if it got as far as making ${tag}, run gh release delete ${tag} --cleanup-tag --yes, then try again.`);

console.log(`Released ${tag} in ${Math.round((Date.now() - started) / 1000)}s.`);
