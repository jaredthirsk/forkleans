## 1. Reconcile and prepare

- [x] 1.1 Rewrite the pre-fork-exit proposal/design/spec/tasks as a stock-package dependency bump.
- [x] 1.2 Strictly validate `upgrade-orleans-10` with the OpenSpec CLI.
- [x] 1.3 Create/use the `orleans-10-upgrade` branch without adding an upstream remote or merging a tag.
- [x] 1.4 Verify the .NET 10 SDK is installed and record stable 10.2.1 as the package pin.

## 2. Bump dependencies and Granville version

- [ ] 2.1 Update all scoped `Microsoft.Orleans.*` references in `src/Rpc/` from 9.1.2 to 10.2.1.
- [ ] 2.2 Update all scoped `Microsoft.Orleans.*` references in `test/Rpc/` from 9.1.2 to 10.2.1.
- [ ] 2.3 Set `VersionPrefix` to `10.2.1` and reset `GranvilleRevision` to `1`.
- [ ] 2.4 Confirm no scoped 9.1.2 pin or forked `Granville.Orleans.*` dependency remains.

## 3. Orleans 10 compatibility

- [ ] 3.1 Build the RPC source and tests to identify Orleans 10 API breaks.
- [ ] 3.2 Adapt ArcBuffer/codec/serialization code directly to Orleans 10 public APIs.
- [ ] 3.3 Add or update focused regression tests for each compatibility fix.
- [ ] 3.4 Preserve keyed (`"rpc"`) DI registrations and verify coexistence coverage still passes.

## 4. Runtime accessor canary

- [ ] 4.1 Pin `granville/test/fork-exit-spike/` to the same 10.2.1 packages.
- [ ] 4.2 Build and run the probe canary, invoking every `OrleansInternals` binding used by RPC.
- [ ] 4.3 Record the pinned version and successful runtime result in the fork-exit spike documentation.

## 5. Verification

- [ ] 5.1 Build all projects under `src/Rpc/`.
- [ ] 5.2 Run all tests under `test/Rpc/` and record pass/skip counts.
- [ ] 5.3 Confirm the stock-package and optional fork-flavor build gates behave as documented.

## 6. Per-release sync routine

- [ ] 6.1 Add `granville/scripts/sync-upstream.ps1` with `#!/usr/bin/env pwsh` and fail-fast checks.
- [ ] 6.2 Add a checklist document covering: bump pin → reset version → probe canary → RPC suite →
      review/commit → tag.
- [ ] 6.3 Exercise the script against 10.2.1 and verify its diagnostics/help path.

## 7. Completion

- [ ] 7.1 Update ROADMAP 2.2/2.3 with the completed outcome and actual verification.
- [ ] 7.2 Mark this task list complete and run `openspec validate upgrade-orleans-10 --strict`.
- [ ] 7.3 Append the requested `**Status: done.**` line to `granville/docs/AI-PROMPTS-2026-07.md`.
- [ ] 7.4 Commit the final status updates on `orleans-10-upgrade`; do not merge to `main` or tag.
