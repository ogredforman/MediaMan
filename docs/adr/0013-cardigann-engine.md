# 0013. Cardigann engine: YamlDotNet, AngleSharp and our own template subset

- **Status:** Accepted
- **Date:** 2026-11-28
- **PLAN task:** 4.2

## Context

MediaMan searches torrent sites through community Cardigann definitions (SPEC §8 indexers [M]), the YAML format Jackett and
Prowlarr use. Running one means reading the YAML, filling Go-template strings (`{{ if .Query.IMDBID }}…{{ end }}`) and running CSS
selectors against HTML pages, both for the login form and (PLAN 4.3) for results. Every request must go through `IIndexerHttp`
(SPEC §10.3), so the engine can't use Jackett's or Prowlarr's own HTTP stacks, and neither ships as a library.

## Options considered

1. **Port or reference Jackett/Prowlarr:** they're applications, not packages, with their own HTTP and DI. Too much to pull in and keep up with.
2. **Our engine on YamlDotNet + AngleSharp, with a hand-written template subset:** YamlDotNet is already pinned for tests; AngleSharp is
   the HTML5 parser with CSS selectors that Jackett and Prowlarr use, so selectors behave the same. Definitions use a small part of Go
   templates (fields, if/else, range, and/or/eq/ne/not, join, re_replace), so a small evaluator covers them without a Go-template library.

## Decision

Option 2. `MediaMan.Indexers/Cardigann` loads definitions with YamlDotNet (unknown keys ignored), renders templates with
`CardigannTemplate` (anything outside the subset fails with a clear `CardigannDefinitionException`), and parses HTML with AngleSharp
(≥ 1.5.0, below which GHSA-pgww-w46g-26qg applies). Cookies are kept per indexer in a `CookieContainer` by `IndexerSession` (`Http/`, shared with Torznab), since
`IIndexerHttp` takes plain requests.

## Consequences

- A definition using a template function or filter outside the subset fails to search with a message naming it; add it to
  `CardigannTemplate` or `CardigannFilters` when a real definition needs it.
- Requests are always UTF-8 encoded whatever the definition's `encoding` says (a `shortcut:` in `CardigannDefinition`).
- Regexes from definitions (downloaded, untrusted) run with a 1 s timeout.
