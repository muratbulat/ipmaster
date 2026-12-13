<!-- Pull requests target `dev` (CONTRIBUTING.md). Never include secrets or real network data. -->

## What and why


## Checks

- [ ] `dotnet build IPMaster.slnx` (0 warnings), `dotnet test --project tests/IPMaster.Tests` and `dotnet format IPMaster.slnx --verify-no-changes` pass
- [ ] Tests added or updated; UI changes pass the headless window tests in Light and Dark
- [ ] CHANGELOG.md **Unreleased** updated for a user-visible change
- [ ] Standards cited where the change meets or deviates from one (`IPM-…`)
- [ ] No change to an external contract (CLI, exit codes, export columns, settings files), or it is called out above