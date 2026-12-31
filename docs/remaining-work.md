---
title: Remaining work
tags:
  - vistudio
  - plan
---

# Remaining work

As of 2026-12-31 Vistudio is in development: version 0.1.0 can be built from source and no VSIX is
published. Most planned features are written and covered by the regression executable. What is left is
mainly acceptance inside Visual Studio, the parts for Rust, WebAssembly, Zig, C and C++ that need their
tools installed, and a first release.

The task cards (T12 to T75) stay in [plan.md](../plan.md), and later phases in
[roadmap.md](../roadmap.md). This note groups them by theme.

## P1: before the first release

- [ ] **Publish the first VSIX.** Done when a versioned VSIX is attached to a GitHub release, a newer one
  installs over it without an uninstall, and [[Status]] links to it. Source: [[Status]],
  [README](../README.md).
- [ ] **Accept the Kotlin and Java features in Visual Studio.** The code exists, the check in the IDE is
  open. Cards T12, T22, T30, T34, T35, T36, T38, T40, T43, T50, T51, T72, T73. Done when the
  "Not verified" part of each validation note is empty or says why an item stays out. Source:
  [[test-validation]], [[codelens-validation]], [[hot-reload-validation]],
  [[compose-preview-validation]], [[scrollbar-map-validation]], [[diagnostics-validation]].

## P2: planned scope

- [ ] **Accept Rust, Zig and WebAssembly with their tools installed.** Project builds, runs, debugging and
  the newer editor features have unit checks only, because the tools were not installed. Cards T45, T58 to
  T62, T64, T71, T74, T75. Done when each language builds, runs and stops at a breakpoint in Visual Studio,
  or its limit is written down. Source:
  [[language-projects-validation]], [[feature-matrix]].
- [ ] **Finish the Dart, Java, Bazel and build cache acceptance.** Cards T57, T65 to T70. Done when their
  open checks in Visual Studio are recorded. Source: [[dart-validation]], [[bazel-validation]],
  [[language-projects-validation]].
- [ ] **Close the open cells of the feature matrix.** CodeLens for C and C++ (T63), Restart Language Server
  for Java, Rust and WebAssembly, and Java errors in `.kotlinproj` builds. Done when the matrix has no open
  cell for them. Source: [[feature-matrix#Open after this change|Open after this change]].
- [ ] **Debug Kotlin/JS, Kotlin/Wasm and Kotlin/Native.** Approved phases T31, T32 and T33, one at a time.
  Done when a breakpoint in Kotlin stops for each target. Source: [roadmap.md](../roadmap.md).
- [ ] **Build the VSIX and run code analysis in CI.** CI builds and runs the regression executable only.
  Done when the package is built and checked in CI and the analysis runs, or both are recorded as local
  steps. Source: [ci.yml](../.github/workflows/ci.yml),
  [#8](https://github.com/pyrlyn/vistudio/pull/8).

## P3: polish

- [ ] **Show failed tests in the scroll bar map.** Approved as T41, after the Test Explorer acceptance.
  Source: [roadmap.md](../roadmap.md).
- [ ] **Bring the task files up to date.** `plan.md` keeps finished cards open and low readiness for
  written features, and `todo.md` ends at T51. Done when the finished cards are in
  [done.md](../done.md) and both lists match. Source: [plan.md](../plan.md), [todo.md](../todo.md).

## In progress

- [#8](https://github.com/pyrlyn/vistudio/pull/8) adds a code analysis workflow. It is a backup branch that
  needs to be redone or closed.
