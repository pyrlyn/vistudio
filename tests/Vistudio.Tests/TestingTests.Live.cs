using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vistudio.Core;
using Vistudio.Core.Dart;
using Vistudio.Core.Testing;
using Vistudio.Core.Zig;

/// <summary>
/// Integration tests on minimal sample projects with the real toolchains: each language is skipped with a message
/// when its toolchain is not installed. C and C++ fetch their test frameworks with CMake FetchContent (network).
/// </summary>
internal static partial class TestingTests
{
    private static readonly string[] LiveStages = { "zig", "rust", "dart", "flutter", "kotlin", "c", "cpp" };

    /// <returns>The stages that ran against a real toolchain.</returns>
    internal static async Task<IReadOnlyList<string>> RunLiveAsync(string root, Action<bool, string> check, string stages)
    {
        var selected = stages == "all" ? LiveStages : stages.Split(',').Select(s => s.Trim()).ToArray();
        var ran = new List<string>();
        foreach (var stage in selected)
        {
            var watch = Stopwatch.StartNew();
            string? skipped;
            try
            {
                skipped = stage switch
                {
                    "zig" => await LiveZigAsync(Path.Combine(root, "live-zig"), check),
                    "rust" => await LiveRustAsync(Path.Combine(root, "live-rust"), check),
                    "dart" => await LiveDartAsync(Path.Combine(root, "live-dart"), check, flutter: false),
                    "flutter" => await LiveDartAsync(Path.Combine(root, "live-flutter"), check, flutter: true),
                    "kotlin" => await LiveKotlinAsync(Path.Combine(root, "live-kotlin"), check),
                    "c" => await LiveCAsync(Path.Combine(root, "live-c"), check),
                    "cpp" => await LiveCppAsync(Path.Combine(root, "live-cpp"), check),
                    _ => "unknown stage",
                };
            }
            catch (Exception e)
            {
                check(false, "Live " + stage + " test runner checks stopped: " + e);
                skipped = null;
            }
            if (skipped != null) Console.WriteLine("SKIP: " + stage + " test runner integration - " + skipped);
            else { ran.Add(stage); Console.WriteLine("  live " + stage + " finished in " + watch.Elapsed.TotalSeconds.ToString("0") + " s"); }
        }
        return ran;
    }

    private static async Task<(TestProject Project, TestRunnerChoice Choice, IReadOnlyList<TestCaseInfo> Tests, TestRunResult Run, List<string> Log)> LiveRunAsync(
        TestProject project, TestSettings settings, TestScope? scope = null, IReadOnlyList<TestCaseInfo>? tests = null)
    {
        var choice = TestRunnerDetector.Detect(project, settings.For(project.Language), TestToolLocator.ForProject(project));
        var discovered = tests ?? project.Discover(choice.Framework);
        var log = new List<string>();
        var run = await TestRunner.RunAsync(project, choice, scope ?? TestScope.Project, discovered, settings, l => { lock (log) log.Add(l); }, CancellationToken.None);
        if (run.Problem != null || run.Results.Count == 0) foreach (var line in log.Skip(Math.Max(0, log.Count - 60))) Console.WriteLine("    | " + line);
        return (project, choice, discovered, run, log);
    }

    private static TestResultInfo? Result(TestRunResult run, string name) => run.Results.FirstOrDefault(r => r.Test?.Name == name) ?? run.Results.FirstOrDefault(r => r.Name.EndsWith(name, StringComparison.Ordinal));

    private static void ExpectStandard(Action<bool, string> check, string language, TestRunResult run, string pass, string fail, string? skip, int failLine)
    {
        var passed = Result(run, pass);
        var failed = Result(run, fail);
        check(run.Problem == null, language + ": the run started: " + run.Problem);
        check(passed?.Outcome == TestOutcome.Passed, language + ": '" + pass + "' passed (" + passed?.Outcome + ")");
        check(failed?.Outcome == TestOutcome.Failed && failed.Message.Length != 0, language + ": '" + fail + "' failed with a message (" + failed?.Outcome + ": " + failed?.Message + ")");
        check(failed?.FailureLine == failLine && failed.FailureFile.Length != 0, language + ": the failure points at line " + failLine + " (" + failed?.FailureFile + ":" + failed?.FailureLine + ")");
        if (skip != null) check(Result(run, skip)?.Outcome == TestOutcome.Skipped, language + ": '" + skip + "' skipped (" + Result(run, skip)?.Outcome + ")");
    }

    // ------------------------------------------------------------------ Zig

    private static async Task<string?> LiveZigAsync(string folder, Action<bool, string> check)
    {
        var configured = Environment.GetEnvironmentVariable("VISTUDIO_ZIG");
        var zig = ZigToolchain.FindExecutable(configured, Environment.GetEnvironmentVariable("PATH"));
        var mise = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mise", "installs", "zig");
        zig ??= Directory.Exists(mise) ? Directory.GetFiles(mise, "zig.exe", SearchOption.AllDirectories).OrderByDescending(p => p, StringComparer.Ordinal).FirstOrDefault() : null;
        if (zig == null) return "zig.exe not found (set VISTUDIO_ZIG, add zig to PATH or install it with mise)";
        Write(Path.Combine(folder, "src", "math.zig"),
            "const std = @import(\"std\");\n\nfn add(a: i32, b: i32) i32 {\n    return a + b;\n}\n\ntest \"adds\" {\n    try std.testing.expectEqual(@as(i32, 3), add(1, 2));\n}\n\ntest \"subtracts\" {\n    try std.testing.expectEqual(@as(i32, 3), add(1, 1));\n}\n\ntest \"skipped\" {\n    return error.SkipZigTest;\n}\n");
        var settings = new TestSettings { ZigRunnerPath = zig };
        var (project, choice, tests, run, _) = await LiveRunAsync(TestProject.ForDirectory("zig", folder), settings);
        check(choice.Kind == TestRunnerKind.ZigTest && tests.Count == 3, "Zig: zig test with 3 discovered tests: " + choice.Description);
        ExpectStandard(check, "Zig", run, "adds", "subtracts", "skipped", 12);
        var single = await LiveRunAsync(project, settings, TestScope.ForTests(tests.Where(t => t.Name == "adds")), tests);
        check(single.Run.Results.Count == 1 && single.Run.Results[0].Outcome == TestOutcome.Passed, "Zig: one test through --test-filter: " + single.Run.Summary());
        var target = await TestDebugPlanner.PrepareAsync(project, choice, tests.First(t => t.Name == "adds"), settings, _ => { }, CancellationToken.None);
        check(File.Exists(target.Program), "Zig: Debug Test builds a test program for the native debugger: " + target.Program);
        return null;
    }

    // ------------------------------------------------------------------ Rust

    private static async Task<string?> LiveRustAsync(string folder, Action<bool, string> check)
    {
        var cargo = TestToolLocator.Search("cargo", new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin") }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')));
        if (cargo == null) return "cargo not found (install Rust with rustup)";
        Write(Path.Combine(folder, "Cargo.toml"), "[package]\nname = \"calc\"\nversion = \"0.1.0\"\nedition = \"2021\"\n\n[dependencies]\n");
        Write(Path.Combine(folder, "src", "lib.rs"),
            "pub fn add(a: i32, b: i32) -> i32 {\n    a + b\n}\n\n#[cfg(test)]\nmod tests {\n    use super::*;\n\n    #[test]\n    fn adds() {\n        assert_eq!(add(1, 2), 3);\n    }\n\n    #[test]\n    fn subtracts() {\n        assert_eq!(add(1, 1), 3);\n    }\n\n    #[test]\n    #[ignore]\n    fn skipped() {}\n}\n");
        Write(Path.Combine(folder, "tests", "it.rs"), "#[test]\nfn integration() {\n    assert_eq!(calc::add(2, 2), 4);\n}\n");
        var settings = new TestSettings { RustRunner = TestRunnerKind.CargoTest };
        var (project, choice, tests, run, _) = await LiveRunAsync(TestProject.ForDirectory("rust", folder), settings);
        check(tests.Count == 4, "Rust: 4 discovered tests: " + string.Join(", ", tests));
        ExpectStandard(check, "Rust", run, "adds", "subtracts", "skipped", 16);
        check(Result(run, "integration")?.Outcome == TestOutcome.Passed, "Rust: the integration test target passed");
        var single = await LiveRunAsync(project, settings, TestScope.ForTests(tests.Where(t => t.Name == "integration")), tests);
        check(single.Run.Results.Count == 1 && single.Run.Results[0].Outcome == TestOutcome.Passed, "Rust: one test with --test it --exact: " + single.Run.Summary());
        var target = await TestDebugPlanner.PrepareAsync(project, choice, tests.First(t => t.Name == "adds"), settings, _ => { }, CancellationToken.None);
        check(File.Exists(target.Program) && target.Arguments[0] == "tests::adds", "Rust: Debug Test finds the lib test executable: " + target.Program);
        var nextest = TestToolLocator.Search("cargo-nextest", new[] { Path.GetDirectoryName(cargo)! });
        if (nextest == null) Console.WriteLine("SKIP: cargo-nextest not installed - nextest live run.");
        else
        {
            var next = await LiveRunAsync(project, new TestSettings { RustRunner = TestRunnerKind.CargoNextest });
            ExpectStandard(check, "Rust (nextest)", next.Run, "adds", "subtracts", null, 16);
        }
        return null;
    }

    // ------------------------------------------------------------------ Dart and Flutter

    private static DartSdk? FindDart()
    {
        var settings = new DartSettings { FlutterSdkPath = Environment.GetEnvironmentVariable("VISTUDIO_FLUTTER_SDK") ?? DartSettings.LoadGlobal().FlutterSdkPath, DartSdkPath = DartSettings.LoadGlobal().DartSdkPath };
        return DartToolchain.Find(settings);
    }

    private static async Task<string?> LiveDartAsync(string folder, Action<bool, string> check, bool flutter)
    {
        var sdk = FindDart();
        if (sdk == null) return "no Dart SDK (set VISTUDIO_FLUTTER_SDK or Tools > Options > Dart)";
        if (flutter && sdk.Flutter == null) return "no Flutter SDK (set VISTUDIO_FLUTTER_SDK)";
        Write(Path.Combine(folder, "pubspec.yaml"), flutter
            ? "name: live_flutter\npublish_to: none\nenvironment:\n  sdk: ^3.0.0\ndependencies:\n  flutter:\n    sdk: flutter\ndev_dependencies:\n  flutter_test:\n    sdk: flutter\n"
            : "name: live_dart\npublish_to: none\nenvironment:\n  sdk: ^3.0.0\ndev_dependencies:\n  test: any\n");
        var import = flutter ? "import 'package:flutter_test/flutter_test.dart';" : "import 'package:test/test.dart';";
        Write(Path.Combine(folder, "test", "calc_test.dart"),
            import + "\n\nint add(int a, int b) => a + b;\n\nvoid main() {\n  group('calc', () {\n    test('adds', () {\n      expect(add(1, 2), 3);\n    });\n    test('subtracts', () {\n      expect(add(1, 1), 3);\n    });\n    test('skipped', () {}, skip: 'later');\n  });\n}\n");
        var get = flutter ? DartCommandFactory.Flutter(sdk, new[] { "pub", "get", "--offline" }, folder) : DartCommandFactory.Dart(sdk, new[] { "pub", "get", "--offline" }, folder);
        var output = new List<string>();
        if (await OwnedProcess.RunAsync(get, output.Add, CancellationToken.None) != 0)
        {
            var online = flutter ? DartCommandFactory.Flutter(sdk, new[] { "pub", "get" }, folder) : DartCommandFactory.Dart(sdk, new[] { "pub", "get" }, folder);
            if (await OwnedProcess.RunAsync(online, output.Add, CancellationToken.None) != 0) return "pub get failed: " + string.Join(" / ", output.Skip(Math.Max(0, output.Count - 3)));
        }
        var settings = new TestSettings { DartRunnerPath = flutter ? sdk.Flutter! : sdk.Dart };
        var name = flutter ? "Flutter" : "Dart";
        var (project, choice, tests, run, _) = await LiveRunAsync(TestProject.ForDirectory("dart", folder), settings);
        check(choice.Kind == (flutter ? TestRunnerKind.FlutterTest : TestRunnerKind.DartTest) && tests.Count == 3, name + ": runner and 3 discovered tests: " + choice.Description);
        ExpectStandard(check, name, run, "adds", "subtracts", "skipped", 11);
        var single = await LiveRunAsync(project, settings, TestScope.ForTests(tests.Where(t => t.Name == "adds")), tests);
        check(single.Run.Results.Count == 1 && single.Run.Results[0].Outcome == TestOutcome.Passed && single.Run.Results[0].Duration > TimeSpan.Zero, name + ": one test with --plain-name: " + single.Run.Summary());
        return null;
    }

    // ------------------------------------------------------------------ Kotlin (Gradle, JUnit 5)

    private static async Task<string?> LiveKotlinAsync(string folder, Action<bool, string> check)
    {
        var repository = Path.GetDirectoryName(DartTests.FindRepositoryFile("AGENTS.md"))!;
        var sample = Path.Combine(repository, "samples", "kotlin-jvm");
        var java = TestToolLocator.Search("java", new[] { Path.Combine(Environment.GetEnvironmentVariable("JAVA_HOME") ?? "", "bin") }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')));
        if (java == null) return "no JDK (java) on PATH or JAVA_HOME";
        Directory.CreateDirectory(Path.Combine(folder, "gradle", "wrapper"));
        File.Copy(Path.Combine(sample, "gradlew.bat"), Path.Combine(folder, "gradlew.bat"));
        File.Copy(Path.Combine(sample, "gradle", "wrapper", "gradle-wrapper.jar"), Path.Combine(folder, "gradle", "wrapper", "gradle-wrapper.jar"));
        File.Copy(Path.Combine(sample, "gradle", "wrapper", "gradle-wrapper.properties"), Path.Combine(folder, "gradle", "wrapper", "gradle-wrapper.properties"));
        Write(Path.Combine(folder, "settings.gradle.kts"), "rootProject.name = \"live-kotlin-tests\"\n");
        Write(Path.Combine(folder, "build.gradle.kts"),
            "plugins {\n    kotlin(\"jvm\") version \"2.4.21\"\n}\n\nrepositories { mavenCentral() }\n\ndependencies {\n    testImplementation(kotlin(\"test\"))\n}\n\nkotlin {\n    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_11) }\n}\ntasks.withType<JavaCompile>().configureEach {\n    sourceCompatibility = \"11\"\n    targetCompatibility = \"11\"\n}\ntasks.test { useJUnitPlatform() }\n");
        Write(Path.Combine(folder, "src", "test", "kotlin", "calc", "CalculatorTest.kt"),
            "package calc\n\nimport kotlin.test.Ignore\nimport kotlin.test.Test\nimport kotlin.test.assertEquals\n\nclass CalculatorTest {\n    @Test\n    fun adds() {\n        assertEquals(3, 1 + 2)\n    }\n\n    @Test\n    fun subtracts() {\n        assertEquals(3, 1 + 1)\n    }\n\n    @Ignore\n    @Test\n    fun skipped() {}\n}\n");
        // Offline first (the Gradle cache of the samples); online when a dependency is not cached yet.
        var settings = new TestSettings { KotlinArguments = Environment.GetEnvironmentVariable("VISTUDIO_GRADLE_ONLINE") == "1" ? "" : "--offline" };
        var (project, choice, tests, run, log) = await LiveRunAsync(TestProject.ForDirectory("kotlin", folder), settings);
        if (run.Results.All(r => r.Outcome == TestOutcome.None) && log.Any(l => l.Contains("No cached version") || l.Contains("offline mode")))
            return "Gradle dependencies are not cached and --offline was used (set VISTUDIO_GRADLE_ONLINE=1 to download them)";
        check(choice.Kind == TestRunnerKind.GradleTest && choice.Framework == TestFramework.JUnit5 && tests.Count == 3, "Kotlin: Gradle + JUnit 5 with 3 discovered tests: " + choice.Description);
        ExpectStandard(check, "Kotlin", run, "adds", "subtracts", "skipped", 15);
        check(Result(run, "adds")!.Duration >= TimeSpan.Zero && run.Results.All(r => r.Test != null), "Kotlin: every result belongs to a discovered test");
        var single = await LiveRunAsync(project, settings, TestScope.ForTests(tests.Where(t => t.Name == "adds")), tests);
        check(single.Run.Results.Count == 1 && single.Run.Results[0].Outcome == TestOutcome.Passed, "Kotlin: one test with --tests: " + single.Run.Summary());
        return null;
    }

    // ------------------------------------------------------------------ C and C++ (CMake, MSVC)

    private static string? VisualStudioIde()
    {
        var ide = Environment.GetEnvironmentVariable("VSAPPIDDIR");
        if (!string.IsNullOrEmpty(ide) && Directory.Exists(ide)) return ide;
        var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return null;
        var start = ProcessCommands.CreateRedirected(vswhere, "-latest -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath", Path.GetTempPath());
        var lines = new List<string>();
        OwnedProcess.RunAsync(start, lines.Add, CancellationToken.None).GetAwaiter().GetResult();
        var install = lines.FirstOrDefault(l => l.Trim().Length != 0)?.Trim();
        return install == null ? null : Path.Combine(install, "Common7", "IDE") + "\\";
    }

    /// <summary>Configures a CMake project with Visual Studio's bundled CMake and generator; null when that worked, else why not.</summary>
    private static async Task<string?> ConfigureAsync(string folder)
    {
        var ide = VisualStudioIde();
        if (ide == null) return "Visual Studio with the C++ workload (MSVC) not found";
        Environment.SetEnvironmentVariable("VSAPPIDDIR", ide); // TestToolLocator then finds Visual Studio's cmake/ctest first
        var cmake = Path.Combine(ide, "CommonExtensions", "Microsoft", "CMake", "CMake", "bin", "cmake.exe");
        if (!File.Exists(cmake)) return "Visual Studio's CMake tools are not installed";
        var output = new List<string>();
        var code = await OwnedProcess.RunAsync(ProcessCommands.CreateRedirected(cmake, "-S . -B build", folder), output.Add, CancellationToken.None);
        if (code == 0) return null;
        var tail = string.Join(" / ", output.Skip(Math.Max(0, output.Count - 6)));
        return tail.Contains("FetchContent") || tail.Contains("download") || tail.Contains("Could not resolve") ? "CMake could not download the test framework (offline?): " + tail : "CMake configure failed: " + tail;
    }

    private static async Task<string?> LiveCAsync(string folder, Action<bool, string> check)
    {
        Write(Path.Combine(folder, "CMakeLists.txt"),
            "cmake_minimum_required(VERSION 3.21)\nproject(live_c C)\ninclude(FetchContent)\n" +
            "FetchContent_Declare(cmocka URL https://cmocka.org/files/1.1/cmocka-1.1.7.tar.xz DOWNLOAD_EXTRACT_TIMESTAMP TRUE)\n" +
            "set(WITH_EXAMPLES OFF CACHE BOOL \"\" FORCE)\nset(UNIT_TESTING OFF CACHE BOOL \"\" FORCE)\nFetchContent_MakeAvailable(cmocka)\n" +
            "enable_testing()\nadd_executable(math_tests tests/test_math.c)\ntarget_link_libraries(math_tests PRIVATE cmocka)\n" +
            "add_custom_command(TARGET math_tests POST_BUILD COMMAND ${CMAKE_COMMAND} -E copy_if_different $<TARGET_RUNTIME_DLLS:math_tests> $<TARGET_FILE_DIR:math_tests> COMMAND_EXPAND_LISTS)\n" +
            "add_test(NAME math_tests COMMAND math_tests)\n");
        Write(Path.Combine(folder, "tests", "test_math.c"),
            "#include <stdarg.h>\n#include <stddef.h>\n#include <setjmp.h>\n#include <stdint.h>\n#include <cmocka.h>\n\nstatic int add(int a, int b) { return a + b; }\n\nstatic void test_add(void **state) {\n    (void)state;\n    assert_int_equal(3, add(1, 2));\n}\n\nstatic void test_sub(void **state) {\n    (void)state;\n    assert_int_equal(3, add(1, 1));\n}\n\nstatic void test_skip(void **state) {\n    (void)state;\n    skip();\n}\n\nint main(void) {\n    const struct CMUnitTest tests[] = {\n        cmocka_unit_test(test_add),\n        cmocka_unit_test(test_sub),\n        cmocka_unit_test(test_skip),\n    };\n    return cmocka_run_group_tests(tests, NULL, NULL);\n}\n");
        var why = await ConfigureAsync(folder);
        if (why != null) return why;
        var settings = new TestSettings();
        var (project, choice, tests, run, _) = await LiveRunAsync(TestProject.ForDirectory("c", folder), settings);
        check(choice.Kind == TestRunnerKind.CTest && choice.Framework == TestFramework.CMocka && tests.Count == 3, "C: CTest + CMocka with 3 discovered tests: " + choice.Description);
        ExpectStandard(check, "C (CTest + CMocka)", run, "test_add", "test_sub", "test_skip", 16);
        var direct = await LiveRunAsync(project, new TestSettings { CRunner = TestRunnerKind.CMocka }, TestScope.ForTests(tests.Where(t => t.Name == "test_add")), tests);
        check(direct.Choice.TestPrograms.Count == 1 && direct.Run.Results.Count == 1 && direct.Run.Results[0].Outcome == TestOutcome.Passed, "C: the CMocka program directly, reporting the requested test: " + direct.Run.Summary());
        var target = await TestDebugPlanner.PrepareAsync(project, choice, tests[0], settings, _ => { }, CancellationToken.None);
        check(File.Exists(target.Program) && Path.GetFileNameWithoutExtension(target.Program) == "math_tests", "C: Debug Test starts the registered test program: " + target.Program);
        return null;
    }

    private static async Task<string?> LiveCppAsync(string folder, Action<bool, string> check)
    {
        // GoogleTest registered per test with gtest_discover_tests (CTest), Catch2 run directly (no CTest).
        var gtest = Path.Combine(folder, "gtest");
        Write(Path.Combine(gtest, "CMakeLists.txt"),
            "cmake_minimum_required(VERSION 3.21)\nproject(live_gtest CXX)\nset(CMAKE_CXX_STANDARD 17)\ninclude(FetchContent)\n" +
            "FetchContent_Declare(googletest URL https://github.com/google/googletest/archive/refs/tags/v1.15.2.tar.gz DOWNLOAD_EXTRACT_TIMESTAMP TRUE)\n" +
            "set(gtest_force_shared_crt ON CACHE BOOL \"\" FORCE)\nset(INSTALL_GTEST OFF CACHE BOOL \"\" FORCE)\nFetchContent_MakeAvailable(googletest)\n" +
            "enable_testing()\nadd_executable(math_test tests/math_test.cpp)\ntarget_link_libraries(math_test GTest::gtest_main)\ninclude(GoogleTest)\ngtest_discover_tests(math_test)\n");
        Write(Path.Combine(gtest, "tests", "math_test.cpp"),
            "#include <gtest/gtest.h>\n\nstatic int add(int a, int b) { return a + b; }\n\nTEST(MathTest, Adds) {\n  EXPECT_EQ(3, add(1, 2));\n}\n\nTEST(MathTest, Subtracts) {\n  EXPECT_EQ(3, add(1, 1));\n}\n\nTEST(MathTest, Skipped) {\n  GTEST_SKIP() << \"later\";\n}\n");
        var why = await ConfigureAsync(gtest);
        if (why != null) return why;
        var settings = new TestSettings();
        var (project, choice, tests, run, _) = await LiveRunAsync(TestProject.ForDirectory("cpp", gtest), settings);
        check(choice.Kind == TestRunnerKind.CTest && choice.Framework == TestFramework.GoogleTest && tests.Count == 3, "C++: CTest + GoogleTest with 3 discovered tests: " + choice.Description);
        ExpectStandard(check, "C++ (CTest + GoogleTest)", run, "Adds", "Subtracts", "Skipped", 10);
        var single = await LiveRunAsync(project, settings, TestScope.ForTests(tests.Where(t => t.Name == "Adds")), tests);
        check(single.Run.Results.Count == 1 && single.Run.Results[0].Outcome == TestOutcome.Passed, "C++: one GoogleTest test through ctest -R: " + single.Run.Summary());
        var target = await TestDebugPlanner.PrepareAsync(project, choice, tests.First(t => t.Name == "Adds"), settings, _ => { }, CancellationToken.None);
        check(File.Exists(target.Program) && target.Arguments.Any(a => a.Contains("MathTest.Adds")), "C++: Debug Test uses CTest's command for the test: " + target.Program + " " + target.CommandLine);

        var catch2 = Path.Combine(folder, "catch2");
        Write(Path.Combine(catch2, "CMakeLists.txt"),
            "cmake_minimum_required(VERSION 3.21)\nproject(live_catch2 CXX)\nset(CMAKE_CXX_STANDARD 17)\ninclude(FetchContent)\n" +
            "FetchContent_Declare(Catch2 URL https://github.com/catchorg/Catch2/archive/refs/tags/v3.8.1.tar.gz DOWNLOAD_EXTRACT_TIMESTAMP TRUE)\nFetchContent_MakeAvailable(Catch2)\n" +
            "add_executable(unit_tests tests/math_tests.cpp)\ntarget_link_libraries(unit_tests PRIVATE Catch2::Catch2WithMain)\n");
        Write(Path.Combine(catch2, "tests", "math_tests.cpp"),
            "#include <catch2/catch_test_macros.hpp>\n\nstatic int add(int a, int b) { return a + b; }\n\nTEST_CASE(\"adds\", \"[math]\") {\n  REQUIRE(add(1, 2) == 3);\n}\n\nTEST_CASE(\"subtracts, badly\", \"[math]\") {\n  REQUIRE(add(1, 1) == 3);\n}\n\nTEST_CASE(\"skipped\", \"[math]\") {\n  SKIP(\"later\");\n}\n");
        why = await ConfigureAsync(catch2);
        if (why != null) return why;
        var c = await LiveRunAsync(TestProject.ForDirectory("cpp", catch2), settings);
        check(c.Choice.Kind == TestRunnerKind.Catch2 && c.Tests.Count == 3, "C++: Catch2 program run directly: " + c.Choice.Description);
        ExpectStandard(check, "C++ (Catch2)", c.Run, "adds", "subtracts, badly", "skipped", 10);
        var one = await LiveRunAsync(c.Project, settings, TestScope.ForTests(c.Tests.Where(t => t.Name == "subtracts, badly")), c.Tests);
        check(one.Run.Results.Count == 1 && one.Run.Results[0].Outcome == TestOutcome.Failed, "C++: one Catch2 test through an escaped test spec: " + one.Run.Summary());
        return null;
    }
}
