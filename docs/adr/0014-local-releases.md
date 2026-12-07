# 0014. Local releases: the version lives in the tag, gh creates it

- **Status:** Accepted
- **Date:** 2026-12-07
- **PLAN task:** 4.14

## Context

Since PLAN 2.5.5 the app version lived in four committed files (root, web and desktop `package.json`, `package-lock.json`).
`npm run release` bumped them, committed `release: X.Y.Z`, tagged and pushed, and the tag started a GitHub workflow that ran CI
on two systems and then built the installer on a Windows runner. Every release cost a version commit and a long wait on
GitHub, while the same build runs much faster on the maintainer's PC.

## Options considered

1. **Keep the tag-triggered GitHub build:** slow, and every release still adds a version commit.
2. **Build locally, keep the committed version:** faster, but still a version commit per release.
3. **Build locally, the version only in the tag:** the same as the maintainer's other projects. No version commit; `gh release
   create --target <HEAD>` creates the tag on the pushed commit, so nobody makes a tag by hand.

## Decision

Option 3. `npm run release -- vX.Y.Z` (`scripts/release.mjs`) checks main is clean and level with origin, the tag is free locally
and on origin, and the current schema has its migration fixture. It then runs lint and the tests, builds the installer with
`VERSION=X.Y.Z` and publishes the release with gh. `VERSION` reaches the server as `$(Version)` (`server/Directory.Build.props`)
and the installer as electron-builder's `extraMetadata.version`. The committed version stays `0.0.0-dev`, which is what dev
builds report. `.github/workflows/release.yml` stays as a manual fallback (`workflow_dispatch` with a version), running CI and then
the same script with `--ci`.

## Consequences

- No version commits. The tag is the only record of which commit was released.
- Releasing locally needs Windows (the NSIS installer build), gh signed in, and the .NET SDK and Node.
- A build from a source checkout reports `0.0.0-dev` unless `VERSION` is set.
