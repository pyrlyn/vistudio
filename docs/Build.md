---
title: Build and test
tags:
  - vistudio
  - guide
---

# Build and test

The extension builds only on Windows with Visual Studio's full-framework MSBuild. MSBuild builds
the C# projects; it is never used for a user's Kotlin project. Part of the checks runs on GitHub,
the rest only locally: see [[#Checks on GitHub]].

## Toolchain

[toolchain.md](../toolchain.md) is the authoritative list of programs and packages with the reason
for each. To build the VSIX and run the default checks you need:

- Windows with Visual Studio 2026 and the **Visual Studio extension development** workload.
- .NET Framework 4.7.2 targeting tools.
- NuGet access for the package restore.

All projects target `net472`. The VSIX compiles against `Microsoft.VisualStudio.SDK` 17.14 and is
installed into Visual Studio 18.12 or later.

The samples and the live checks need more: JDK 11 and the samples' checksum-pinned Gradle 8.14.7
wrapper, a separately installed Kotlin language server, and for the other languages the tools named
in [toolchain.md](../toolchain.md) (Zig, the Flutter SDK, Eclipse JDT LS, and so on). None of them
is bundled with the extension.

## Build

```powershell
./build.ps1
```

[build.ps1](../build.ps1) takes `-Configuration Debug|Release` (default `Release`) and
`-SkipTests`. It:

1. Finds MSBuild with `vswhere` and builds `src/Vistudio.Vsix/Vistudio.Vsix.csproj` with restore.
2. Builds `tests/Vistudio.Tests/Vistudio.Tests.csproj` and runs `Vistudio.Tests.exe`.
3. Copies the package to `artifacts/Vistudio.Kotlin.vsix`.
4. Runs `tests/verify-vsix.ps1` on the packaged file and `tests/verify-icon-rendering.ps1`.

With `-SkipTests`, steps 2 and 4 are skipped. You can also open [Vistudio.sln](../Vistudio.sln) in
Visual Studio.

Installing the built package and the isolated test profile are described in the
[README](../README.md) and in [[validation#Reproduce the test installation]].

## Checks on GitHub

| Check | When | What it covers |
| --- | --- | --- |
| [ci.yml](../.github/workflows/ci.yml) | a pull request is opened, reopened or leaves draft; by hand | Builds the regression executable with `dotnet build` on `windows-2025` and runs the `--bazel` and the default checks. It does not build the VSIX |
| SonarCloud Code Analysis | pull requests, drafts included, and `master` | SonarCloud reads the sources itself (automatic analysis). No workflow, build or token of this repository is involved |

Building and checking the VSIX is still a local step. It can move to GitHub without a runner of our
own: on 23 December 2026 `build.ps1` built the VSIX and the tests on a `windows-2025` runner. That
run then stopped in one Bazel check, which found the runner's own Bazel; the check no longer looks
at it. `verify-vsix.ps1` and `verify-icon-rendering.ps1` have not run there yet.

## Regression executable

`tests/Vistudio.Tests/bin/<Configuration>/net472/Vistudio.Tests.exe` uses no test framework. Run
without arguments it executes the default checks and prints `PASS` with the assertion count, or
writes the failure and returns 1.

A first argument selects one group instead:

| Argument | Group |
| --- | --- |
| `--jvm-languages`, `--target-features`, `--codelens`, `--structure`, `--testing` | Kotlin and Java editor, target, CodeLens, structure and test logic |
| `--template-checks`, `--feature-matrix` | Project template generators; the [[feature-matrix]] data, which this mode also prints |
| `--zig`, `--rust-wasm`, `--dart`, `--flutter-preview`, `--mise`, `--packages`, `--bazel` | The other languages and tools |
| `--diagnostics`, `--hot-reload`, `--etw` | CPU and memory sampling, hot reload, ETW providers |
| `--gradle-import`, `--multiplatform`, `--compose-preview`, `--compose-live`, `--kotlin-targets`, `--kotlin-tests`, `--templates` | Runs that take paths as further arguments: template generation, and integration runs against real Gradle builds |

Several groups have live stages that need the corresponding tool installed. The validation notes
linked from [[Home]] record the exact command lines that were used for each feature.

## Acceptance scripts

The scripts in [tests/](../tests) check the extension inside a real Visual Studio or against real
tools. Each one states its requirements in its header.

| Script | Checks |
| --- | --- |
| `verify-vsix.ps1` | Content of the packaged VSIX (run by `build.ps1`) |
| `verify-icon-rendering.ps1` | Every icon in `src/Vistudio.Vsix/Icons` renders (run by `build.ps1`) |
| `test-gradle-import.ps1`, `test-multiplatform.ps1`, `test-kotlin-targets.ps1` | Gradle import and Multiplatform runs through the regression executable |
| `verify-project-metadata.ps1` | Project metadata for a given Gradle root and JDK |
| `verify-solution-project.ps1`, `verify-templates.ps1`, `verify-kotlin-targets-native.ps1`, `verify-language-projects.ps1` | Solution Explorer projects, New Project templates, Multiplatform targets and language projects in Visual Studio |
| `verify-compose-live.ps1`, `verify-flutter-preview.ps1` | The preview windows in Visual Studio |
| `verify-dart.ps1`, `verify-hot-reload.ps1`, `verify-diagnostics.ps1` | Dart and Flutter, hot reload, diagnostics windows in Visual Studio |
| `verify-etw.ps1` | A real ETW trace of both runtime providers |
| `integration/verify-*.py` | Probes against a real Kotlin language server or Eclipse JDT LS, run from the repository root |
| `lsp_proxy.py`, `mock_lsp.py`, `verify_navigation_log.py` | LSP recorder, protocol fixture and the check of recorded navigation traffic |

The Visual Studio scripts install the VSIX into an isolated root suffix and drive the IDE through
DTE and UI Automation, so they need Windows PowerShell in STA mode and an interactive desktop.
