---
title: Vistudio documentation
tags:
  - vistudio
  - moc
---

# Vistudio documentation

Map of the notes in this vault. Vistudio is a classic Visual Studio extension (VSIX) for Kotlin,
with support for Java, Zig, Dart/Flutter, Rust, C, C++, WebAssembly, Bazel files and mise.

## Start here

- [[Status|Installation and release status]]: availability of the source and locally built VSIX.
- [[Overview]]: what the project is, what works today and what is planned.
- [[user-guide|User guide]]: every feature from the user's side, with settings and commands.
- [[feature-matrix|Feature matrix]]: which feature exists for which language.
- [[remaining-work|Remaining work]]: what is left to do, by priority.

## Design

- [[architecture|Architecture]]: implemented debug, preview, hot reload, CodeLens and test paths,
  followed by the original design proposal.
- [[Modules]]: the projects in the solution, their entry points and dependencies.
- [[csharp-fragments|Key C# fragments]]: illustrative fragments from the original design.

## Build and test

- [[Build]]: toolchain, `build.ps1`, the regression executable and the acceptance scripts.
- [[validation|Validation of version 0.1.0]]: performed checks and how to reproduce the test
  installation.

## Reference

- [[project-file|Kotlin project metadata]]: the `vistudio.kotlinproj` format, Solution Explorer
  project, templates, targets and Gradle import.
- [[test-runners|Test runners for Zig, Rust, Dart, C and C++]]

## Validation records

One note per feature area. Each lists the checks that ran and what was not verified.

| Area | Note |
| --- | --- |
| Kotlin debugging, LSP navigation, Gradle Error List | [[validation]] |
| Solution Explorer project | [[solution-project-validation]] |
| Resolved Gradle import | [[gradle-import-validation]] |
| Multiplatform targets and editor features | [[multiplatform-validation]] |
| Compose preview | [[compose-preview-validation]] |
| Kotlin/JVM hot reload | [[hot-reload-validation]] |
| CodeLens | [[codelens-validation]] |
| Test Explorer and test lenses | [[test-validation]] |
| Scroll bar map | [[scrollbar-map-validation]] |
| CPU and memory while debugging | [[diagnostics-validation]] |
| Dart and Flutter | [[dart-validation]] |
| Flutter widget preview | [[flutter-preview-validation]] |
| Language projects and packages | [[language-projects-validation]] |
| Bazel, build caches, Dart/Flutter icons | [[bazel-validation]] |

## Repository files

These stay plain Markdown outside the vault's note conventions.

- [README](../README.md): install, build and current scope.
- [AGENTS.md](../AGENTS.md): working rules for this repository.
- [toolchain.md](../toolchain.md): every program and package the project uses, and why.
- [plan.md](../plan.md), [todo.md](../todo.md), [done.md](../done.md): task plans and history.
- [roadmap.md](../roadmap.md): approved future work. [ideas.md](../ideas.md): unapproved ideas.
- [brand/README.md](../brand/README.md): the logo files.
- Samples: [kotlin-jvm](../samples/kotlin-jvm/README.md),
  [kotlin-java-jvm](../samples/kotlin-java-jvm/README.md),
  [kotlin-multiplatform](../samples/kotlin-multiplatform/README.md),
  [kotlin-tests](../samples/kotlin-tests/README.md),
  [compose-multiplatform](../samples/compose-multiplatform/README.md),
  [dart-console](../samples/dart-console/README.md),
  [flutter-app](../samples/flutter-app/README.md),
  [flutter-preview](../samples/flutter-preview/README.md),
  [zig-hello](../samples/zig-hello/README.md).
