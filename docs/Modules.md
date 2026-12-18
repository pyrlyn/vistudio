---
title: Modules
tags:
  - vistudio
  - module
---

# Modules

The solution [Vistudio.sln](../Vistudio.sln) holds five C# projects, all targeting `net472`. The
feature paths that cross them (debugging, previews, hot reload, CodeLens, tests) are described in
[[architecture]]; this note says what each project is and where to start reading.

```mermaid
flowchart LR
    Vsix[Vistudio.Vsix<br/>packages, MEF parts, VSIX content] --> Core[Vistudio.Core<br/>no Visual Studio dependencies]
    Adapter[Vistudio.TestAdapter<br/>VSTest adapter] --> Core
    Vsix -. ships the DLL .-> Adapter
    Tests[Vistudio.Tests<br/>regression executable] --> Core
    Tests --> Etw[Vistudio.Etw<br/>runtime ETW providers]
    Tests -. links source files .-> Vsix
    Vsix -->|starts as owned processes| Tools[User's tools:<br/>Gradle wrapper, language servers,<br/>debug adapters, SDKs]
    Adapter -->|starts| Tools
```

## Vistudio.Core

[src/Vistudio.Core](../src/Vistudio.Core) is the logic that needs no Visual Studio assembly:
command lines, parsers, scanners, project models and settings. Its only package reference is
Newtonsoft.Json, compile-only, because Visual Studio supplies that assembly at run time. The test
adapter and the regression executable use this project directly, which is why logic is placed here
whenever it can be.

| Path | Content |
| --- | --- |
| `GradleCommand.cs`, `GradleTaskCatalog.cs`, `GradleSessionDaemon.cs` | Gradle wrapper invocations with validated task arguments, task discovery, the per-debug-session daemon |
| `OwnedProcess.cs`, `ProcessJob.cs`, `ProcessCommands.cs` | Running one process tree inside a Windows job object so that cancellation and IDE exit end exactly that tree |
| `GradleDiagnosticParser.cs`, `BuildDiagnostics.cs`, `BuildDiagnostic.cs` | Kotlin compiler output (1.x and 2.x location formats) turned into Error List entries |
| `KotlinSettings.cs`, `StoredSettings.cs`, `WorkspaceSettings.cs` | Tools > Options values stored as XML under `%LOCALAPPDATA%\Vistudio`, and per-window `.vs\settings.json` with `vistudio.*` keys |
| `Projects/` | `vistudio.kotlinproj` file and tree, Gradle model import, Kotlin targets, launch targets, JDK detection ([[project-file]]) |
| `Templates/`, `Languages/LanguageProjectTemplate.cs` | Generators behind the New Project templates |
| `Languages/` | Language catalog, language project files (`.rustproj`, `.zigproj`, `.dartproj`, `.cproj`, `.cppproj`, `.wasmproj`, `.javaproj`), the data of the [[feature-matrix]], build caches, tool output parsing |
| `Packages/` | Package managers for the Packages node: Gradle, Cargo, pub, Conan, Zig and `wkg` |
| `Testing/` | Test discovery in sources, runner detection and invocation, result parsing, the Gradle test protocol ([[test-runners]]) |
| `CodeLens/`, `Structure/`, `Editor/`, `KotlinBraceScanner.cs`, `ErrorLens.cs`, `InlayHints.cs`, `ScrollBarMap.cs` | Lexical scanners and option models behind the editor features |
| `Preview/`, `HotReload/`, `Diagnostics/` | Compose preview discovery and live-preview protocol, hot reload state, CPU and memory sampling |
| `Zig/`, `Dart/`, `Rust/`, `Wasm/`, `Bazel/`, `Mise/`, `JavaLanguageServer.cs` | Per-language and per-tool settings, command factories, parsers and server launch commands |

## Vistudio.Vsix

[src/Vistudio.Vsix](../src/Vistudio.Vsix) is the extension itself: the classic VSSDK packages, MEF
parts, in-process VisualStudio.Extensibility CodeLens parts, and the files shipped in the VSIX.
It references the Visual Studio SDK packages without their run-time assets, because the IDE
supplies them; versions and reasons are in [toolchain.md](../toolchain.md).

Packages (`AsyncPackage` classes), each with its own menu resource:

| Package | File | Scope |
| --- | --- | --- |
| `KotlinPackage` | `KotlinPackage.cs` | Tools > Kotlin commands, the `.kotlinproj` project type, Tools > Options > Kotlin, the Compose preview window, the shared Gradle gate |
| `LanguagesPackage` | `Languages/LanguagesPackage.cs` | Language project types and the package commands; option pages for Rust, WebAssembly and Bazel |
| `DartPackage` | `Dart/DartPackage.cs` | Dart and Flutter commands, options and the Flutter preview window |
| `ZigPackage` | `Zig/ZigPackage.cs` | Zig commands and options |
| `MisePackage` | `Mise/MisePackage.cs` | Tools > Mise menu, options and the workspace info bar |
| `TestsPackage` | `Testing/TestsPackage.cs` | Tools > Options > Vistudio > Tests, Run Tests and Cancel Tests on source files |
| `DiagnosticsPackage` | `Diagnostics/DiagnosticsPackage.cs` | The Vistudio Diagnostics tool window |

Other folders:

| Path | Content |
| --- | --- |
| `Language/` | LSP clients for Kotlin and Java, the shared `StdioLanguageClient`, and the compatibility layers for specific server releases |
| `Debug/` | Kotlin/JVM launch, DAP transport and session adaptation, Watch and Immediate evaluation and completion, hot reload |
| `Project/`, `Languages/`, `Packages/` | Solution Explorer project nodes, properties and package nodes |
| `Editor/`, `CodeLens/` | Content types, taggers, Error Lens, inlay hint options, CodeLens taggers and providers |
| `Preview/`, `Dart/Preview/` | Compose and Flutter preview tool windows |
| `Testing/` | Test container discoverers, run settings, the debug bridge to the test adapter |
| `Build/` | Gradle init scripts and JDK-only Java sources that the user's own Gradle build runs or compiles: model import, task discovery, test run, Compose preview renderer and live host, hot reload agent, outdated dependencies, Java/Kotlin interop for JDT LS |
| `Grammars/` | TextMate grammars: Kotlin, Java properties, Zig, Dart, Starlark, WebAssembly text |
| `Registration/` | `.pkgdef` files: file associations, grammars, debug adapters, inlay hint colors |
| `Icons/` | WPF vector icons and image manifests |
| `Templates/Projects/` | Twelve New Project templates, zipped into the VSIX by the `ZipProjectTemplates` target |
| `source.extension.vsixmanifest` | Identity, installation targets and assets |

## Vistudio.TestAdapter

[src/Vistudio.TestAdapter](../src/Vistudio.TestAdapter) is the VSTest adapter that Visual Studio's
test host loads from the VSIX (asset type `UnitTestExtension`). `LanguageTestDiscoverer` and
`LanguageTestExecutor` serve every language; `JvmTestDiscovery` and `JvmTestExecution` handle
`.kotlinproj` projects through Gradle. It depends on Vistudio.Core and compiles against
`Microsoft.TestPlatform.ObjectModel`, which the test host supplies.

## Vistudio.Etw

[src/Vistudio.Etw](../src/Vistudio.Etw) has no package dependencies and is not part of the VSIX.
It lets a language runtime emit profiling events for the Visual Studio Performance Profiler through
two providers that implement `IRuntimeEvents`: `RuntimeEtwProvider` (advapi32) and
`RuntimeEventSource` (`EventSource`). See
[[user-guide#Runtime ETW events for the Performance Profiler]].

## Vistudio.Tests

[tests/Vistudio.Tests](../tests/Vistudio.Tests) is a console executable without a test framework:
`Program.cs` runs every check and prints the number of assertions. It references Vistudio.Core and
Vistudio.Etw and compiles a number of Vistudio.Vsix source files that have no Visual Studio
dependency (LSP and DAP stream handling, debugger completion) by linking them. How to run it is in
[[Build]].

## Other folders

| Path | Content |
| --- | --- |
| [tests/](../tests) | PowerShell acceptance scripts that drive a real Visual Studio, their C# helpers (`*Acceptance.cs`), Python LSP fixtures and probes, Gradle import fixtures |
| [tests/integration/OwnerHarness](../tests/integration/OwnerHarness) | A small executable used by `verify-owner-completion.py`; not in the solution |
| [samples/](../samples) | Projects the validation runs against: Kotlin/JVM, Kotlin with Java, Kotlin Multiplatform, Kotlin tests, Compose Multiplatform, Dart console, Flutter app, Flutter preview, Zig |
| [brand/](../brand) | Logo files |
