# Historical build tooling

WP3.3 retired the Orleans-fork build, package-rewrite, shim, and one-off repair pipelines on
2026-07-13. The previous root-level scripts are preserved in `legacy-2026-07/` for archaeology;
they are not supported entry points and may refer to paths which no longer exist.

The supported scripts are the six files directly under `granville/scripts/`:

- `build.ps1`
- `pack.ps1`
- `bootstrap.ps1`
- `clean.ps1`
- `bump-version.ps1`
- `sync-upstream.ps1`

The pre-exit MSBuild target variants are in
`granville/historical/build-target-variants/`. They are never copied over the repository root.
