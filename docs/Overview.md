---
title: Overview
tags:
  - vistudio
  - overview
---

# Overview

Vistudio is an installable C# VSIX for classic Visual Studio. It is built on the Visual Studio SDK
(`AsyncPackage`, MEF) and brings Kotlin into the IDE: file types and coloring, language-server
features, Gradle builds with Error List diagnostics, a Solution Explorer project and Kotlin/JVM
debugging. The same extension also covers Java, Zig, Dart/Flutter, Rust, C, C++ and WebAssembly
projects, Bazel build files and mise tool versions.

It is for developers who work in Visual Studio on Windows and want to edit, build, test and debug
these languages there without leaving the IDE.

## Principles

The rules in [AGENTS.md](../AGENTS.md) and [[architecture]] shape the whole code base:

- Kotlin compilation stays on Gradle and the JVM. MSBuild builds only the C# extension and is never
  called for a user's Kotlin build.
- The extension's build toolchain and the user's project toolchain are separate.
- Language-server, debug-adapter and IDE responsibilities stay separate.
- Language servers, debug adapters, SDKs and build tools are the user's own installs, configured in
  **Tools > Options** or found on `PATH`. The VSIX bundles none of them
  (see [toolchain.md](../toolchain.md)).

## Current state

The package version is 0.1.0 (`src/Vistudio.Vsix/source.extension.vsixmanifest`). The manifest
targets Visual Studio 18.12 up to, not including, 19.0, on x64 and ARM64, and needs .NET Framework
4.7.2 or later. Visual Studio 2022 compatibility is not declared.

Implemented, as described in the [[user-guide]] and backed by the validation notes linked from
[[Home]]:

| Area | What exists |
| --- | --- |
| Kotlin editing | `.kt`/`.kts` TextMate grammar, LSP client for a user-installed Kotlin language server, rainbow braces, Error Lens, inlay hints, Sticky Scroll, scroll bar map, CodeLens |
| Gradle | Build, Clean, Test, Run and Cancel through the project's wrapper; compiler diagnostics in the Error List; Gradle task discovery for Multiplatform targets |
| Project model | `vistudio.kotlinproj` metadata file, Solution Explorer project, resolved Gradle import, New Project templates ([[project-file]]) |
| Debugging | Kotlin/JVM debugging through the Kotlin server's DAP backend and Visual Studio's Debug Adapter Host, Watch and Immediate evaluation and completion, hot reload |
| Previews | Compose Multiplatform `@Preview` window with an interactive mode; Flutter widget preview |
| Tests | One VSTest adapter for Kotlin, Java, Zig, Rust, Dart, C and C++ in Test Explorer, plus Run test and Debug test lenses ([[test-runners]]) |
| Other languages | Java through Eclipse JDT LS, Zig through ZLS, Dart/Flutter through the SDK's analysis server and debug adapters, Rust through rust-analyzer, WebAssembly text through `wat_server`, language project types with a Packages node |
| Tooling | Bazel/Starlark file editing and checks, build caches, mise tool detection and updates, CPU and memory while debugging, ETW runtime events |

The exact per-language state, including explicit stubs and open cells, is in the
[[feature-matrix]].

Not implemented, according to the [README](../README.md): debug adapters for Kotlin/Native,
Kotlin/JS and Kotlin/Wasm, Android device management, and automatic installation of language
servers.

> [!note]
> [[architecture]] contains two layers: the implemented paths at the top and, below them, the
> original design proposal. The proposal describes a larger feature set and a different file
> layout than the code has; [[Modules]] describes the code as it is.

## Planned

[roadmap.md](../roadmap.md) lists the approved future work: Kotlin/JS and Kotlin/Wasm debugging on
Node through a user-installed `vscode-js-debug`, Kotlin/Native with C on Windows through
`lldb-dap`, and failed-test marks in the scroll bar map. [ideas.md](../ideas.md) names Android
device debugging as a possible scope that is not approved.

## Relation to other Pyrlyn projects

The extension has no build or run-time dependency on another Pyrlyn repository. The logo in
[brand/](../brand/README.md) follows the Pyrlyn brand family.
