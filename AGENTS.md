# clc-configuration — repository guidance

[Clc.Configuration](README.md) supplies configuration loading, path discovery,
testing helpers and publish guards for .NET web applications and workers.
Start with [the package](src/Clc.Configuration), [consumer samples](samples)
and [tests](tests/Clc.Configuration.Tests). Keep application-specific validation
and deployment policy in the consuming application.

## Contracts to protect

- Preserve public overloads, parameter names, target frameworks, error reasons
  and package assets. Check both web and Generic Host callers. A worker using
  the .NET runtime alone must not acquire an ASP.NET Core runtime requirement.
- Resolve deployment identity consistently for startup and
  `--clc-appdata-directory`. Test two deployments of the same executable
  with distinct directory names. Discovery must work before configuration
  exists without creating files or starting the host.
- Load one startup snapshot of `Config/application.json`. Do not let ambient
  providers reintroduce application settings. Test case-insensitive keys,
  arrays and explicit nulls. On repeated replacement, omitted listener keys
  fall back to the original builder defaults, not the last replacement.
  Verify explicit empty and null overrides separately.
- [Hostless reads](src/Clc.Configuration/ClcConfigurationReader.cs) and ordinary
  startup must not provision configuration. Only [opt-in bootstrap](src/Clc.Configuration/ConfigurationBootstrap.cs)
  may seed a genuinely missing file. Preserve the example bytes and stop with
  `ConfigurationCreated` for operator review. Test invalid, unreadable and
  concurrently created files. Never replace an existing operator file.
- Use temporary paths, isolated package caches and synthetic settings. Keep
  secrets and file contents out of errors, logs and review evidence. Do not
  modify a developer's or deployed application's operational configuration.

## Verification

Use the SDK selected by [global.json](global.json). From the repository root run

    dotnet restore Clc.Configuration.slnx --locked-mode
    dotnet build Clc.Configuration.slnx --configuration Release --no-restore
    dotnet test Clc.Configuration.slnx --configuration Release --no-build --no-restore

For package or publish changes, check the actual locally packed version in
isolated consumers. Verify the resolved source, transitive build assets and
published outputs, including single-file cases where affected. Exercise
invalid inputs as well as successful startup. Report Windows and Linux
coverage separately. Follow [CI](.github/workflows/build-test-publish.yaml)
for version resolution, package validation and tag-only release steps.
A local pack does not authorize publication.

## Implementation and delivery

- Read the request, linked decisions, affected code, tests and CI. For substantial
  work, map each requirement to evidence and identify behavior to preserve.
  Resolve consequential conflicts first. Trace shared callers, fix the cause
  and keep unrelated changes intact. Use braces even for single statements.
- Fetch the latest remote `master` and start a short-lived branch at its tip.
  Never implement directly on the integration branch. Use
  `codex/i<issue-number>-<short-description>` for the primary issue or
  `codex/<short-description>` for unnumbered work. Continue follow-ups on
  the existing branch and PR without renaming them.
- Handle batches sequentially in one checkout and one PR in the requested
  or dependency order. Check interactions as you go. Use parallel agents or
  separate implementation worktrees only on explicit request.
- For defects, reproduce where feasible and test the fix, failure paths and
  a passing control. Review the full diff, verify the combined result, commit
  and push. Open or update the PR against `master`. Leave it open. Merge,
  tag, publish, deploy or change external systems only with explicit authorization.
- For documentation changes, check links, commands and claims against the
  current tree. Report what ran, passed, failed or was skipped and why.
  Keep required CI gates intact. Separate simulated evidence from live results.

## PR closure audits

For a closure audit, follow-up audit or merge-readiness review, the PR number
is enough. Stay read-only and keep feedback private unless directed otherwise.

1. Fetch the published head and current target. Record both SHAs, the merge
   base and the tested revision. Read the PR, requirements, discussion and
   previous findings. Inspect every changed file against the agreed scope.
2. Trace affected callers, failures and side effects. Check fixture fidelity
   and weakened assertions. Repeat the full review on follow-ups, including
   prior findings, interactions and previously passing behavior. Reuse valid
   evidence and rerun missing or invalidated checks.
3. Give each material finding a severity, location, expected and observed
   behavior, baseline comparison, evidence, impact, cause and smallest fix.
   Separate pre-existing issues and optional suggestions.
4. Recheck both tips. Report functional approval (GRANTED or WITHHELD),
   hosted CI and applicable checks (PASS, FAIL, NOT REQUIRED or UNVERIFIED),
   limitations and one READY or NOT READY verdict. Require the agreed behavior,
   no material regressions and all mandatory verification for READY. Separate
   post-deployment acceptance. Never count an unrun check as a pass.
5. For required corrections, supply one follow-up Codex task in a single
   fenced text block. Require verification, commit and push on the same PR
   branch and leave the PR open.
