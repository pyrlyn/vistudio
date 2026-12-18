---
title: "Test Explorer and test lenses validation (T34)"
tags:
  - vistudio
  - reference
---

# Test Explorer and test lenses validation (T34)

> **Merged adapter.** The checks below were performed (2026-11-14) with the standalone `Vistudio.Kotlin.TestAdapter.dll`. The adapter was later merged with the one for Zig, Rust, Dart, C and C++ into `Vistudio.TestAdapter.dll` (same Kotlin/Java discovery, Gradle run and debugger attach code, now behind one discoverer and one executor), and the checks that need Windows, Visual Studio and a JDK have not been repeated since the merge.

Date: 2026-11-14. Machine: Windows 11 (x64 emulation on ARM64), Visual Studio Community 2026 18.12.12405.243 with VSTest 18.12.0, Temurin JDK 21.0.12, Gradle 8.14.7 (sample wrapper), Kotlin 2.4.21. No Kotlin language server, JDT LS, Zig, mise or Python is installed on this machine. The shell had `NoDefaultCurrentDirectoryInExePath=1` set during every run below.

## Performed

### Unit checks (`Vistudio.Tests.exe --testing`, also in the default run)

59 assertions pass:

- Scanner: JUnit 5 (`@Test`, `@ParameterizedTest`, `@Disabled`, `@DisplayName`, `@Nested` inner class), JUnit 4 (`@Ignore`), kotlin.test, qualified annotations, the default package, Java tests with static nested classes, Kotest `FunSpec` (`test`, `xtest`), `StringSpec` (`"…" { }`, `.config`), a `DescribeSpec` with containers listed as one test; comments, strings, helpers and local functions are not tests; `MarkTests` adds the `Test` trait and it survives the CodeLens identity.
- Protocol: started/finished/output/debug lines, escapes, durations, malformed lines, the JDWP "Listening" line (with and without a host).
- Project model: imported JVM module `:app` and Multiplatform module `:kmp` (jvm, js, mingwX64): test roots exclude main source sets; `<module>:test`; `commonTest` runs on `:kmp:jvmTest :kmp:jsTest :kmp:mingwX64Test` with only the JVM task debuggable; target source sets run on their target; convention fallback (`src/test`, `src/integrationTest`, not `testFixtures`); stack frames with the JDK 9+ `app//` loader prefix become `in <file>:line N`, library frames stay; first project frame.
- Plans: one run invocation with every task and per-test filters; run all without filters; debug as one invocation per JVM task; a JS-only test reported as not debuggable; a test without a task reported; Kotest tests filtered by spec; a class filter covering its methods; more than 200 filters collapse to classes. Result matching: direct, JUnit 5 parentheses, parameterized invocations (`[2] 5` with a parent, and Gradle's `parses(int)[3]`), Kotest tests, specs listed as a whole, unlisted tests.
- Command: `--init-script … --continue <tasks>`, filters and debug port in environment variables only, rejection of shell metacharacters, control characters, invalid ports and oversized filters.
- Regression: a handler that throws (VSTest rejects empty messages) no longer stops reading Gradle's output; a fake wrapper printing 3000 lines after the failure runs to its exit code.

### Real Gradle runs (`Vistudio.Tests.exe --kotlin-tests samples\kotlin-tests src\Vistudio.Vsix\Build\TestRun.gradle`)

20 checks pass against `samples/kotlin-tests` (JUnit 5, JUnit 4 through the Vintage engine, kotlin.test, Kotest 6.2.7 and a Java JUnit 5 test on one JUnit Platform run):

- 12 test cases discovered, all four frameworks and the Java test among them.
- Run all: Gradle exit 0 although `failsOnPurpose` fails (`ignoreFailures`); outcomes passed/failed/skipped as written; failure message and stack trace, rewritten frame pointing at `src\test\kotlin\calc\JUnit5CalculatorTest.kt`; three parameterized invocations with their parent method; `@Nested` test under `calc.JUnit5CalculatorTest$Division`; `@DisplayName` reported; per-test standard output (`2 + 3 = 5`); every reported result maps to a discovered test.
- Filtered run: only `addsNumbers` and `adds with kotlin test` are reported.
- Debug run: the JVM test fork waited on the chosen port; a minimal JDWP client completed the handshake and sent `VirtualMachine.Resume`; the debug marker was printed and the test passed. This proves the suspended fork and the port, not the Kotlin debugger attach (see "Not verified").

### The adapter in Visual Studio's test host (`vstest.console.exe`)

`vstest.console.exe <copy of the sample>\vistudio.kotlinproj /TestAdapterPath:<adapter build>` (VSTest 18.12.0 loads the adapter by its `.kotlinproj` file extension in the same test host Test Explorer uses):

- `/ListTests`: 12 tests.
- Run All: 14 results (11 passed including the three parameterized invocations as separate results, 1 failed on purpose, 2 skipped); the failure's stack frame in the sample is `at calc.JUnit5CalculatorTest.failsOnPurpose() in …\src\test\kotlin\calc\JUnit5CalculatorTest.kt:line 31`; the TRX file holds `2 + 3 = 5` as `addsNumbers`' standard output. The run without run settings found `Build/TestRun.gradle` next to the adapter.
- Found by this check and fixed: the first runs hung because `IFrameworkHandle.SendMessage` throws on Gradle's empty output lines and the exception stopped reading Gradle's output (Gradle then blocked on a full pipe; a `jstack` dump showed it writing to stdout). The runner now catches handler exceptions and the adapter skips empty lines.

### Package and builds

- VSIX (Debug and Release) builds without new warnings; `verify-vsix.ps1` passes and now also requires `Build/TestRun.gradle`, `Vistudio.TestAdapter.dll` as a `UnitTestExtension` asset and `Vistudio.Core.dll`; `.vsextension/extension.json` lists `JvmRunTestCodeLensProvider` and `JvmDebugTestCodeLensProvider`; no `Microsoft.VisualStudio.*` assembly ships.
- Full default unit run: 1145 assertions, four consecutive runs clean after fixing a pre-existing race in `OwnedProcess` (its `Exited` handler read `ExitCode` after `Dispose` and printed an unhandled exception at exit in about every second run, also on the unchanged code).

## Not verified

- Anything inside a running Visual Studio: the Test Explorer tree from the container discoverer, Run/Debug from Test Explorer, run settings injection, the debug pipe, the Run test | Debug test lenses and their output. No isolated Visual Studio profile was prepared on this machine.
- The Kotlin debugger attach (`KotlinDebugCoordinator.AttachAsync`, DAP `attach` with `type intellij_jvm`, `hostName`, `port`): the request shape follows the earlier probe recorded in `plan.md`; no Kotlin language server is installed here, so neither the attach nor a breakpoint stop in a test was exercised.
- A real Kotlin Multiplatform test run (js, wasmJs, mingwX64 test tasks) and TestNG; Multiplatform task selection is covered by unit checks only.
- Kotest tests inside containers (`context`, `describe`) are run with their spec and appear as tests reported at run time; not exercised with a real spec.