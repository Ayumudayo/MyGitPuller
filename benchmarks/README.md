# MyGitPuller deterministic benchmarks

This harness compares CLI binaries with isolated, local-only Git fixtures. It never runs against a real repository library. Bare remotes live outside each fixture's scan root, every warm-up and measured process gets a newly materialized root, and a sample is rejected before launch unless its precondition hash matches the cell's golden manifest.

## Quick checks

Inspect the bounded release plan without creating directories or resolving the binaries:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\benchmarks\GitPuller.Benchmarks.ps1 `
  -Executable baseline.exe,candidate.exe -Scenario Release -DryRun
```

With two binaries and the default 30 tail pairs, the release plan is exactly:

- 30 correctness executions;
- 48 baseline calibration executions;
- 360 median-tier executions;
- 128 tail-tier executions;
- 566 total CLI executions.

Release ordering is significant: both calibration cells run first and use the first executable for both slots. The candidate executable is not launched until baseline-versus-baseline calibration has completed within the frozen noise limits; inconclusive calibration blocks the remainder of the release comparison.

Run one inexpensive smoke cell:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\benchmarks\GitPuller.Benchmarks.ps1 `
  -Executable .\artifacts\bin\GitPuller\release\GitPuller.exe `
  -Scenario U0 -RepositoryCount 1 -Workers 1 -WarmupIterations 0 -MeasureIterations 1
```

Run the deterministic statistics and oracle contract tests without resolving an executable:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\benchmarks\GitPuller.Benchmarks.ps1 `
  -Executable placeholder.exe -Scenario U0 -StatisticsSelfTest
```

Run the deterministic timeout/process-tree fixture:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\benchmarks\GitPuller.Benchmarks.ps1 `
  -Executable .\artifacts\bin\GitPuller\release\GitPuller.exe `
  -Scenario F1 -Workers 1 -WarmupIterations 0 -MeasureIterations 1 `
  -BenchmarkTimeoutSeconds 1
```

Aggregate command telemetry is requested on every run through `MYGITPULLER_COMMAND_SUMMARY_PATH`. Correctness and custom cells automatically request attempt-level JSONL through `MYGITPULLER_COMMAND_TRACE_PATH`, because their structural gates require exact commands. `-TraceCommands` extends that detailed trace to calibration and timing cells for investigation; do not use an opt-in detailed trace for timing conclusions.

## Suites

The matrix is orthogonal rather than Cartesian:

| Suite | Cells | Repetitions |
| --- | --- | --- |
| `Correctness` | S0-S2, U0-U8, F0-F2 | once per binary |
| `Calibration` | U0/64/1/8 and U2/8/100/8 | 2 warm-up plus 10 measured pairs |
| `Median` | fixed overhead, branch, repository-count, and worker sweeps | 2 warm-up plus 10 measured pairs per unique cell |
| `Tail` | U0/64/1/8 and U2/8/100/8 | 2 warm-up plus at least 30 measured pairs |
| `Release` | all of the above | bounded to the counts printed before execution |

Individual fixture IDs accept `-RepositoryCount`, `-BranchCount`, `-Workers`, `-WarmupIterations`, and `-MeasureIterations`. Suite cells deliberately use their frozen dimensions.

Fixture IDs:

- S0: 10,000 directories and no repositories.
- S1: inventory scaling.
- S2: root repository, configurable exclusion, real linked worktree, `.git` file repository, ignored directory, and junction behavior. Its oracle compares the exact normalized repository path set.
- U0: clean no-op repositories.
- U1: one remote commit ahead.
- U2: steady branch scaling with local branches present.
- U3: missing local branches.
- U4: staged, dirty, untracked, ignored, diverged, and local-only state.
- U5: deleted remote tag and branch.
- U6: origin plus secondary remote mapping.
- U8: two-level recursive submodules.
- F0: permanently missing local-file remote.
- F1: deterministic remote-helper timeout with a blocking child process.
- F2: stale locks are removed during preflight; a fresh orphan is removed only after Git reports a lock conflict and owner/lease checks prove it safe.

## Isolation and reproducibility

With `-SnapshotTimingFixtures`, timing cells restore a fresh copy of their golden fixture at the same absolute path before each sample. Each sample still computes and verifies its precondition hash, repository post-state, report contract and telemetry. Fixture restoration is outside the measured interval. `-KeepTemp` retains the original per-sample generation mode.

The harness fixes commit identities and timestamps, uses seeded names, `file://` remotes, and `clone --no-local`. Each fixture gets temporary `HOME`, `USERPROFILE`, and `XDG_CONFIG_HOME` directories. System Git config and system attributes are disabled, the controlled global config and matching process config disable hooks, templates, credentials, automatic maintenance, fsmonitor, CRLF conversion, and implicit submodule recursion. Repository-affecting inherited variables such as `GIT_DIR`, `GIT_WORK_TREE`, `GIT_INDEX_FILE`, `GIT_CONFIG_PARAMETERS`, and `GIT_SSH_COMMAND` are removed from every child environment. Inactive MyGitPuller trace paths and inherited Git trace variables are also removed. Every non-dry run executes a hostile-inherited-environment self-test before fixture creation.

The `FixtureGenerationId` describes the scenario inputs. `PreconditionHash` covers repository refs, HEAD/upstream, worktree/index status, submodule state, lock age classes, remote refs, and a stable salted identifier for each URL. Absolute fixture paths and raw URLs are not part of persisted identity.

Every completed sample also gets a canonical post-state oracle. It persists the exact normalized expected and reported repository sets and, for every repository, all local/remote/tag refs and SHAs, every local-branch upstream, symbolic and object HEAD, HEAD/index trees, an index-entry hash, per-file tracked-byte hashes and their aggregate hash, untracked and ignored lists, and recursive submodule status plus target HEADs. The same canonical document includes the report semantic contract: process exit, summary totals, per-repository success/failure, exact commit entries, diagnostic category, and severity. Volatile timestamps, elapsed values, execution order, absolute fixture roots, and raw commands are excluded from the hash.

For any baseline/candidate executions sharing `PairIndex`, timing is eligible only when both `PreconditionHash` and `CanonicalPostStateHash` are identical. Each decision is written under `pair-parity/`; a mismatch aborts the cell before statistics can be published. Statistics also count precondition and canonical post-state mismatches defensively when consuming sample objects.

Correctness/custom structural gates are blocking. They require a valid schema-v1 `runner+inventory` summary and one valid trace record per app Git invocation, then enforce:

- no branch-specific local `rev-parse refs/heads/...` lookup;
- no duplicate current-branch `symbolic-ref ... HEAD` lookup;
- at most one `update-ref` process per repository;
- no steady-state upstream writes for U0/U2;
- no submodule command categories for plain repositories, while U8 requires recursive status and at least two initialized exact target HEADs;
- no `git remote prune` or maintenance-fallback process;
- for F0, at most one permanent fetch attempt and no command after that failed fetch.

Median/tail candidate samples require the same exact `runner+inventory` summary without enabling detailed trace. U0/U1/U2 use frozen upper bounds by category: zero inventory/branch-update/submodule/lock/maintenance commands, one fetch per repository, at most three ref snapshots and five worktree commands per repository, and at most one commit-log command per U1 repository. Unknown categories, excess category counts, or an excess aggregate app-Git count block the sample.

Setup, golden comparison, post-state capture, pair-parity checks, and post-run oracles are outside the measured interval. `WallMilliseconds` measures only external CLI process wall time. A ten-pair median suite does not claim a process p95. `RunWallP95` requires 30 complete `PairIndex` matches with canonical parity. Tail results bootstrap the paired candidate/baseline p95 ratio: an upper 95% confidence bound at or below `1.05` passes, a lower bound above `1.05` fails, and an interval crossing `1.05` is inconclusive. Repository percentile gates require at least 100 exact `(PairIndex, repository identity)` matches with no identity mismatch; baseline p95, candidate p95, and candidate-minus-baseline delta p95 are reported separately.

## Artifacts and secrets

The default output is `artifacts/benchmarks/run-*`, which is ignored by Git. Each sample contains its sanitized stdout, stderr, reports, precondition, canonical `post-state.json`, `report-contract.json`, correctness `oracle.json`, exact-or-fallback command summary, `structural-gates.json`, and the automatic/opt-in command trace when enabled. Paired cells also contain one parity decision per warm-up and measured pair. URL userinfo, credential query parameters, authorization/credential lines, common token shapes, absolute fixture paths, and the built-in sentinel credential are redacted before persistence. The harness recursively fails if the sentinel remains anywhere below the output directory.

Raw output exists only below the disposable OS-temp root. Cleanup validates that the resolved root is beneath the OS temp directory and has a `MyGitPullerBench-*` leaf. `-KeepTemp` deliberately retains unsanitized fixtures for diagnosis and therefore prints a security warning; protect and remove that directory manually.

The JSON result contract is documented by `schema/benchmark-result-v1.json`. Failed executions and failed oracles are preserved rather than silently removed from the sample set.
