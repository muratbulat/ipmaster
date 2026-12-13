# Contributing to IPMaster

Thank you for helping. IPMaster is licensed GPL-3.0-only; contributions are accepted under the same licence.

## Before you start

- Read [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) (build, test, package) and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
- The engineering rules are in [docs/standards/](docs/standards/STANDARDS-REGISTER.md). Each rule has an ID (for
  example `IPM-A11Y-001`); cite it in a pull request when a change is made to meet or to deviate from it.
- Open an issue first for a new feature or a change to a CLI switch, an exit code, an export format or a settings file:
  these are external contracts ([COMPATIBILITY.md](COMPATIBILITY.md)).

## Making a change

1. `dotnet build IPMaster.slnx` must stay at 0 warnings (warnings are errors).
2. `dotnet format IPMaster.slnx --verify-no-changes` must pass (`.editorconfig` holds the style).
3. `dotnet test --project tests/IPMaster.Tests` must pass. Add or update tests with the change; UI changes need the
   headless window tests to pass in Light and Dark at the minimum window size.
4. Never use real infrastructure in tests or screenshots: loopback fixtures, fakes and the synthetic `murat.local`
   data only ([docs/standards/TESTING.md](docs/standards/TESTING.md)).
5. Website changes pass the checks in [docs/WEBSITE.md](docs/WEBSITE.md) (Playwright and Lighthouse).
6. UI text follows [docs/standards/UX-WRITING.md](docs/standards/UX-WRITING.md) and
   [docs/standards/TERMINOLOGY.md](docs/standards/TERMINOLOGY.md).

## Branches

The repository has exactly two permanent branches:

- **`dev`**: all development, features, fixes and dependency updates. Open pull requests against `dev`.
- **`main`**: stable and production-ready. It changes only through a pull request from `dev`, merged after every CI
  check passes. Releases and the website come only from `main`.

No other long-lived branches are kept, and published history is never rewritten or force-pushed. Releases:
[docs/standards/RELEASE.md](docs/standards/RELEASE.md).

## Commits and pull requests

- Commit messages follow [Conventional Commits 1.0.0](https://www.conventionalcommits.org/en/v1.0.0/) where practical:
  `fix(a11y): …`, `feat(kms): …`, `ci: …`, `docs: …`. Keep commits scoped and explain why in the body.
- Add a line under **Unreleased** in [CHANGELOG.md](CHANGELOG.md) for a user-visible change.
- Never commit secrets, credentials or real network data.

## Reporting a security problem

Do not open a public issue. See [SECURITY.md](SECURITY.md). Everyone taking part follows the [code of conduct](CODE_OF_CONDUCT.md).
