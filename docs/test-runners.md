# Test runners for Zig, Rust, Dart, Kotlin, C and C++

Vistudio finds the tests of a project in its sources, runs them with the language's own test runner and reports
per-test results in Test Explorer, the Vistudio Tests output pane and the Error List. The runner is never bundled: it
is the user's installed toolchain.

## Where tests come from

| Language | Discovery | Runner (automatic choice first) | Results read from |
|---|---|---|---|
| Zig | `test "name" {}` and decltests in `.zig` files | `zig build test --summary all` when `build.zig` declares a `test` step, else `zig test <file>` (`--test-filter` per test) | Terminal runner lines (`1/3 x.test.y...OK/FAIL/SKIP`), build runner failures (`error: 'x' failed`), totals |
| Rust | `#[test]`, `#[tokio::test]` and similar, `#[rstest]`, `#[test_case]`; inline `mod` paths; lib/bin/test targets. **With rust-analyzer running, a file's tests come from its `experimental/runnables` answer** (editor lenses and file commands) | `cargo nextest run` when cargo-nextest is installed, else `cargo test` (`--lib`/`--bin`/`--test`, `-- <path> --exact`) | libtest (`test x ... ok`, panic message and `panicked at file:line`) or nextest (`PASS [0.004s] crate x`) |
| Dart | `test()` / `testWidgets()` calls with their `group()` names (Vistudio's Dart scanner; the analysis server offers no test lenses) | `flutter test --machine` when `pubspec.yaml` depends on the Flutter SDK, else `dart test --reporter json` (`--plain-name` per test) | The JSON test protocol |
| Kotlin | JUnit 5/4 and kotlin.test methods (`@Test`, `@ParameterizedTest`, ...) in Kotlin and Java test source sets, nested classes | Gradle's test task of the source set (`:app:test`, `jvmTest`) with `--tests <class.method>` and `--rerun` (or `cleanTest` before Gradle 7.6) | `build/test-results/**/TEST-*.xml` written by the run |
| C | Check `START_TEST`, CMocka `cmocka_unit_test*` | `ctest --output-junit` when CMakeLists.txt registers tests, else the Check/CMocka test program | CTest JUnit XML; each CTest test's output is split into the program's own per-test results (Check verbose log, CMocka `[ RUN ]` lines) |
| C++ | GoogleTest `TEST`/`TEST_F`/`TEST_P`/`TYPED_TEST`, Catch2 `TEST_CASE`/`SCENARIO`/`TEST_CASE_METHOD` | `ctest` (filtered with `-R` when tests are registered one by one, e.g. `gtest_discover_tests`), else the GoogleTest (`--gtest_filter`, `--gtest_output=xml`) or Catch2 (escaped test spec, `--reporter junit`) program | JUnit XML, or the frameworks' console output inside CTest results |

Frameworks of C/C++ projects are detected from CMakeLists.txt (and `cmake/*.cmake`), Makefiles, meson.build,
conanfile.txt/py, vcpkg.json and CMakePresets.json, then from the sources' `#include`s. The CMake build folder and
configuration come from the project's Test command (`ctest --test-dir build -C Debug`), else `build`/`Debug`. C and
C++ tests build first (the project's Build command, else `cmake --build`) unless turned off.

## Choosing the runner

1. **Tools > Options > Vistudio > Tests** (per language): Run Tests on/off, the test runner (Automatic or a fixed one),
   the runner path (zig.exe, cargo, dart.exe/flutter.bat/SDK folder, gradlew.bat, ctest.exe, or the C/C++ test
   programs) and extra arguments. Saved to `%LOCALAPPDATA%\Vistudio\test-settings.xml` with OK; nothing is edited by hand.
2. The project's configuration: build.zig, Cargo.toml and `.config/nextest.toml`, pubspec.yaml, the Gradle build,
   the C/C++ build files above.
3. The language's default.

The page's read-only **Detected runner** row shows what the current settings choose for the first open project of each
language, with the reason (for example `cargo nextest (Rust #[test]; cargo-nextest is installed) - C:\...\cargo.exe`).
The Vistudio Tests pane prints the same line before every run, and Test Explorer shows the runner and framework as traits.

When a runner, SDK, build file or test program is missing, the run does not start and the message says what to install
or configure (for example `zig.exe was not found. Install Zig ... or set its path in Tools > Options > Vistudio > Tests`).
Test Explorer records the requested tests as Not Found with that message.

## In Visual Studio

- **Test Explorer**: one container per open `.zigproj`, `.rustproj`, `.dartproj`, `.kotlinproj`, `.cproj`, `.cppproj`;
  hierarchy project > file > suite (class, module, group) > test; outcome, duration, output, error message, and a link
  to the failing line. Edits under a project rediscover it. Debug from Test Explorer (Zig, Rust, C, C++) builds the
  test program and starts it under the native debugger; Dart and Kotlin tests run instead (use the lenses for Dart).
- **CodeLens** "Run Test" / "Debug Test" above each test in Zig, Rust, Kotlin, Java, C and C++ files. Dart keeps its
  existing "Run test" / "Debug test" lenses. Debug Test: native debugger for Zig/Rust/C/C++, the Dart debug adapter for
  Dart, and for Kotlin Gradle `--debug-jvm` (the test JVM waits on port 5005; attaching is manual, see below).
- **Run Tests in <file>** on a source file in Solution Explorer and in the editor's context menu; **Run Tests in
  <project>** on language and Kotlin projects now uses the runner above (the project's Test command stays for other
  languages and when Run Tests is off).

## Not covered

- Kotlin Debug Test cannot attach Vistudio's Kotlin debugger to the waiting test JVM: the Kotlin language server's
  debug adapter only launches programs. Attach a JDWP debugger to localhost:5005 by hand.
- Check and CMocka programs cannot select a single test from the command line: the whole program runs and only the
  requested tests are reported. Check has no Conan Center package; its live run was not tested.
- Zig files that import build.zig modules run through `zig build test` (all tests), which reports failures only; tests
  without a failure line pass when the totals agree.
- Results of lens and context-menu runs go to the output pane and Error List, not into Test Explorer's result list.
- Lenses on C/C++ files rely on Visual Studio showing VisualStudio.Extensibility CodeLens in its C++ editor; not checked
  in the IDE.
