# Engineering standard

C# and .NET 10 conventions from the official Microsoft guidance, enforced by `.editorconfig`, the analyzers and
`TreatWarningsAsErrors` in `Directory.Build.props`. Architecture: [docs/ARCHITECTURE.md](../ARCHITECTURE.md).

| ID | Requirement | Pri. | Acceptance | Verification |
|---|---|---|---|---|
| IPM-ENG-001 | Boundaries: Core has no OS I/O (documented exporter exception); Cli never references Avalonia; synthetic data only in tests/tools | P1 | `ArchitectureBoundaryTests` | Auto |
| IPM-ENG-002 | 0 warnings; `dotnet format --verify-no-changes` clean | P1 | CI "Formatting" and build | Auto |
| IPM-ENG-003 | Nullable reference types on; no `!` without a reason | P1 | compiler | Auto + Review |
| IPM-ENG-004 | Async all the way; `CancellationToken` passed to every I/O call; `ConfigureAwait(false)` in libraries | P1 | analyzers (CA2007 where enabled) + review | Review |
| IPM-ENG-005 | Disposables are owned and disposed (`using`, `IAsyncDisposable`); windows dispose their runners and view models on close | P1 | review; leak tests for monitors | Review |
| IPM-ENG-006 | Exceptions: catch specific types; never swallow without a comment saying why; UI actions run guarded (`Ui.Guarded`) | P1 | `UiButtonGuardTests` | Auto + Review |
| IPM-ENG-007 | "No data" states are typed (`Observation<T>`); timeout, denied and unsupported are never collapsed into empty strings | P1 | review | Review |
| IPM-ENG-008 | Dependency injection through `ServiceRegistration.AddIPMaster` shared by GUI and CLI; DI graph validated | P1 | DI validation test | Auto |
| IPM-ENG-009 | Structured logging (`ILogger` message templates); no secrets in logs | P1 | IPM-SEC-001 | Auto + Review |
| IPM-ENG-010 | Persisted models use `set` accessors and defaults so older files load (D-016) | P1 | settings tests | Auto |
| IPM-ENG-011 | Packages pinned in `Directory.Packages.props`, licence recorded; no dependency for a few lines of code | P1 | review | Review |
| IPM-ENG-012 | No unimplemented feature is shown as working: absent, or *Unsupported/Unavailable* with a reason; unimplemented CLI switches exit 5 | P1 | CLI tests | Auto |
| IPM-ENG-013 | Decisions (assumptions, contract changes, dependencies) are recorded with an ID in the decision log | P1 | review | Review |
