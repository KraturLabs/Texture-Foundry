# Desktop app

`FFXITextureLab` is the native Windows shell for FFXI Texture Foundry. Its normal
startup window is `LibraryWindow`, which owns the **Libraries → Select → Detail →
Enhance** workflow.

The .NET core owns the persistent SQLite/WAL library, exact source identities,
content-addressed objects, resumable queue state, validated DAT builds, per-client
views, and guarded XIPivot attachment. `PythonWorker` invokes the project-local Python
pipeline for extraction, enhancement, encoding, and validation.

The Core project contains two application eras. `FederatedLibrary*`, current catalog,
selection, queue, and attachment types implement the shipping product. `PackProject*`,
portable-project transfer, project build/review types, and `XipivotInstaller` are
legacy compatibility/recovery code. They remain tested and must keep their existing
paths, but the current product does not create or manage projects.

Legacy manifests under `work/app-projects` and `work/app-jobs` are read only when the
user explicitly invokes legacy import. Normal enhancement batches use short-lived,
locked workspaces under the federated library's `runtime/b` folder; each workspace is
removed after success, failure, or cancellation, and abandoned ones are swept before
the next batch.

## Projects

| Project | Role |
| --- | --- |
| `FFXITextureLab` | WPF application |
| `FFXITextureLab.Core` | persistence, workflow, build, and installation contracts |
| `FFXITextureLab.Core.Tests` | xUnit coverage for core behavior |
| `FFXITextureLab.SmokeTests` | dependency-light integration smoke tests |
| `FFXITextureLab.Cli` | developer diagnostics, administration, and legacy recovery; not the normal product UI |

## Run and verify

From the repository root:

```powershell
dotnet run --project .\app\FFXITextureLab\FFXITextureLab.csproj
dotnet build .\FFXITextureLab.slnx -c Release -m:1 -nodeReuse:false
dotnet run --project .\app\FFXITextureLab.SmokeTests\FFXITextureLab.SmokeTests.csproj
dotnet test .\app\FFXITextureLab.Core.Tests\FFXITextureLab.Core.Tests.csproj -c Release
```

The complete local gate is `scripts/verify-local.ps1`. Use the serialized build form
above if Defender or `VBCSCompiler` holds a generated assembly open.

## Important invariants

- Official game files are read-only.
- Source identity and reusable artifacts are hash-bound.
- Persistent writes are atomic or transactional.
- Every changed DAT block is validated; untouched blocks remain byte-exact.
- XIPivot changes are staged, recoverable, and refused while the affected client is
  running.
- Completed work remains resumable across stops and restarts.
