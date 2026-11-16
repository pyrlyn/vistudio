using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vistudio.Core.Testing;

/// <summary>Test runners for Zig, Rust, Dart, Kotlin, C and C++: settings, runner detection, source scanning, output parsing, planning and matching.</summary>
internal static partial class TestingTests
{
    internal static void Run(string root, Action<bool, string> check)
    {
        TestRunnerDetector.UseLanguageSettings = false;
        try
        {
            Settings(Path.Combine(root, "settings"), check);
            Masking(check);
            ScanZig(check);
            ScanRust(Path.Combine(root, "rust-scan"), check);
            ScanDart(check);
            ScanJvm(Path.Combine(root, "jvm-scan"), check);
            ScanNative(check);
            DetectZig(Path.Combine(root, "detect-zig"), check);
            DetectRust(Path.Combine(root, "detect-rust"), check);
            DetectDart(Path.Combine(root, "detect-dart"), check);
            DetectKotlin(Path.Combine(root, "detect-kotlin"), check);
            DetectNative(Path.Combine(root, "detect-native"), check);
            ParseZig(check);
            ParseLibtest(check);
            ParseNextest(check);
            ParseDart(check);
            ParseJUnit(check);
            ParseCheck(check);
            ParseCMocka(check);
            ParseGoogleTest(check);
            ParseCatch2(check);
            ParseCTestAndRunnables(check);
            Planning(Path.Combine(root, "planning"), check);
            FakeRunsAsync(Path.Combine(root, "fake-runs"), check).GetAwaiter().GetResult();
        }
        finally { TestRunnerDetector.UseLanguageSettings = true; }
    }

    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static TestToolLocator Tools(params (string Name, string Path)[] tools) =>
        new TestToolLocator(name => tools.FirstOrDefault(t => t.Name == name).Path);

    private static LanguageTestSettings For(string language, Action<TestSettings>? edit = null)
    {
        var settings = new TestSettings();
        edit?.Invoke(settings);
        return settings.For(language);
    }

    // ------------------------------------------------------------------ settings

    private static void Settings(string folder, Action<bool, string> check)
    {
        var defaults = new TestSettings();
        check(TestLanguages.All.All(l => defaults.For(l).Enabled && defaults.For(l).Runner == TestRunnerKind.Auto && defaults.For(l).RunnerPath.Length == 0),
            "Every language runs tests with automatic detection by default");
        check(defaults.CodeLens && defaults.BuildNativeTestsFirst, "Test lenses and build-before-native-tests are on by default");
        var path = Path.Combine(folder, "test-settings.xml");
        var saved = new TestSettings { RustRunner = TestRunnerKind.CargoNextest, CppRunnerPath = "build\\Debug\\tests.exe", ZigRunTests = false, KotlinArguments = "--offline" };
        saved.Save(path);
        var loaded = TestSettings.Load(path);
        check(loaded.RustRunner == TestRunnerKind.CargoNextest && loaded.For("cpp").RunnerPath == "build\\Debug\\tests.exe" && !loaded.For("zig").Enabled && loaded.For("kotlin").Arguments == "--offline",
            "Test settings survive a save and load");
        var wrong = new TestSettings { ZigRunner = TestRunnerKind.CargoTest };
        try { wrong.Save(Path.Combine(folder, "wrong.xml")); check(false, "A runner of another language is rejected"); }
        catch (ArgumentException e) { check(e.Message.Contains("Zig") && e.Message.Contains("cargo test"), "A runner of another language is rejected: " + e.Message); }
        try { new TestSettings { DartArguments = "\"unterminated" }.Validate(); check(false, "Unsplittable arguments are rejected"); }
        catch (ArgumentException) { check(true, "Unsplittable arguments are rejected"); }
        check(TestLanguages.Runners("c").SequenceEqual(new[] { TestRunnerKind.Auto, TestRunnerKind.CTest, TestRunnerKind.Check, TestRunnerKind.CMocka }), "C runners");
        check(TestLanguages.Runners("cpp").Contains(TestRunnerKind.GoogleTest) && TestLanguages.Runners("cpp").Contains(TestRunnerKind.Catch2), "C++ runners");
        check(TestLanguages.ForFile("a.kt") == "kotlin" && TestLanguages.ForFile("a.java") == "kotlin" && TestLanguages.ForFile("a.cc") == "cpp" && TestLanguages.ForFile("a.h") == null, "Test languages by file");
    }

    // ------------------------------------------------------------------ scanning

    private static void Masking(Action<bool, string> check)
    {
        var rust = "let s = \"#[test] fn fake() {}\"; // #[test] fn comment() {}\n/* #[test] /* nested */ fn block() {} */ let c = '{'; fn f<'a>(x: &'a str) {}";
        var masked = SourceMask.Mask(rust, "rust");
        check(masked.Length == rust.Length && !masked.Contains("fake") && !masked.Contains("comment") && !masked.Contains("block") && masked.Contains("<'a>") && !masked.Contains("'{'"),
            "Masking blanks Rust strings, nested comments and char literals but keeps lifetimes: " + masked);
        var zig = "const s = \\\\test \"not a test\" {\n;\ntest \"real\" {}\n";
        check(TestSourceScanner.Scan("zig", "C:\\p\\a.zig", zig).Select(t => t.Name).SequenceEqual(new[] { "real" }), "A Zig multiline string is not a test");
        var cpp = "auto r = R\"x(TEST(Fake, Test) {})x\";\nTEST(Real, Test) {}\n";
        check(TestSourceScanner.Scan("cpp", "C:\\p\\a.cpp", cpp).Select(t => t.Id).SequenceEqual(new[] { "Real.Test" }), "A C++ raw string is not a test");
        check(SourceMask.ReadString("x \"a\\\"b\\n\" y", 2) == "a\"b\n", "String literals are unescaped");
    }

    private static void ScanZig(Action<bool, string> check)
    {
        var text = "const std = @import(\"std\");\n\ntest \"adds numbers\" {\n    try std.testing.expect(true);\n}\n// test \"commented\" {}\ntest add {\n}\ntest {\n}\ntest @\"quoted name\" {}\n";
        var tests = TestSourceScanner.Scan("zig", @"C:\proj\src\math.zig", text, context: new TestFileContext { RelativePath = "src/math.zig" });
        check(tests.Select(t => t.Name).SequenceEqual(new[] { "adds numbers", "add", "quoted name" }), "Zig test blocks and decltests: " + string.Join(", ", tests));
        check(tests[0].Line == 3 && tests[0].Suite == "math" && tests[0].Selector == "adds numbers" && tests[0].Target == "src/math.zig" && tests[1].Line == 7, "Zig test lines, module and target");
        check(TestSourceScanner.SplitZigName("main.test.adds numbers") == ("main", "adds numbers") && TestSourceScanner.SplitZigName("root.decltest.add") == ("root", "add")
            && TestSourceScanner.SplitZigName("test.x") == ("", "x"), "Zig runner names split into module and test");
    }

    private static void ScanRust(string folder, Action<bool, string> check)
    {
        Write(Path.Combine(folder, "Cargo.toml"), "[package]\nname = \"calc-lib\"\nversion = \"0.1.0\"\n\n[dependencies]\n");
        var lib = Write(Path.Combine(folder, "src", "lib.rs"), "pub fn add(a: i32, b: i32) -> i32 { a + b }\n\n#[cfg(test)]\nmod tests {\n    use super::*;\n\n    #[test]\n    fn adds() { assert_eq!(add(1, 2), 3); }\n\n    #[test]\n    #[ignore]\n    fn slow() {}\n\n    mod nested {\n        #[tokio::test(flavor = \"multi_thread\")]\n        async fn async_one() {}\n    }\n\n    fn helper() {}\n}\n\n#[test]\npub fn top_level() {}\n");
        var parser = Write(Path.Combine(folder, "src", "parser", "mod.rs"), "#[test]\nfn parses() {}\n");
        var lexer = Write(Path.Combine(folder, "src", "parser", "lexer.rs"), "#[cfg(test)]\nmod tests {\n    #[rstest]\n    fn cases() {}\n}\n");
        var it = Write(Path.Combine(folder, "tests", "it.rs"), "#[test]\nfn integration() {}\n");
        var common = Write(Path.Combine(folder, "tests", "common", "mod.rs"), "#[test]\nfn shared() {}\n");
        var bin = Write(Path.Combine(folder, "src", "bin", "tool.rs"), "#[test]\nfn tool_test() {}\nfn main() {}\n");
        var project = TestProject.ForDirectory("rust", folder);
        var tests = project.DiscoverFile(lib, File.ReadAllText(lib), TestFramework.Libtest);
        check(tests.Select(t => t.Selector).SequenceEqual(new[] { "tests::adds", "tests::slow", "tests::nested::async_one", "top_level" }), "Rust tests with inline module paths: " + string.Join(", ", tests));
        check(tests.All(t => t.Target == "calc-lib@lib") && tests[1].Ignored && !tests[0].Ignored && tests[0].Line == 8, "Rust lib target, #[ignore] and lines");
        check(project.DiscoverFile(parser, File.ReadAllText(parser), TestFramework.Libtest).Single().Selector == "parser::parses", "Rust mod.rs module path");
        var rstest = project.DiscoverFile(lexer, File.ReadAllText(lexer), TestFramework.Libtest).Single();
        check(rstest.Selector == "parser::lexer::tests::cases" && rstest.Parameterized, "Rust nested file module path and rstest");
        var integration = project.DiscoverFile(it, File.ReadAllText(it), TestFramework.Libtest).Single();
        check(integration.Target == "calc-lib@test:it" && integration.Selector == "integration", "Rust integration test target");
        check(project.ContextFor(common).Target == null, "A shared module under tests/ is not a test target");
        check(project.DiscoverFile(bin, File.ReadAllText(bin), TestFramework.Libtest).Single().Target == "calc-lib@bin:tool", "Rust src/bin target");
        check(TestProject.CargoPackageName("[workspace]\nmembers = [\"a\"]\n") == null && TestProject.CargoPackageName("[package]\nname='x'\n") == "x", "Cargo package names");
        check(project.Discover(TestFramework.Libtest).Count == 8, "Whole Rust project discovery: " + project.Discover(TestFramework.Libtest).Count);
    }

    private static void ScanDart(Action<bool, string> check)
    {
        var text = "import 'package:test/test.dart';\n\nvoid main() {\n  group('Calculator', () {\n    test('adds', () {\n      expect(1 + 1, 2);\n    });\n  });\n  test('top', () {});\n  test('dynamic $x', () {});\n}\n";
        var tests = TestSourceScanner.Scan("dart", @"C:\p\test\calc_test.dart", text);
        check(tests.Select(t => t.Selector).SequenceEqual(new[] { "Calculator adds", "top" }), "Dart tests with group names; interpolated names skipped: " + string.Join(", ", tests));
        check(tests[0].Line == 5 && tests[0].Suite == "Calculator" && tests[0].Name == "adds", "Dart test line and group");
    }

    private static void ScanJvm(string folder, Action<bool, string> check)
    {
        var kotlin = "package calc\n\nimport org.junit.jupiter.api.*\n\nclass CalculatorTest {\n    @Test\n    fun adds() { }\n\n    @Test\n    @Disabled(\"later\")\n    fun `adds big numbers`() { }\n\n    @ParameterizedTest\n    @ValueSource(ints = [1, 2])\n    fun positive(n: Int) { }\n\n    fun helper() { @Test val x = 1 }\n\n    @Nested\n    inner class Division {\n        @Test fun divides() { }\n    }\n}\n\n@Test fun topLevel() {}\n";
        var tests = TestSourceScanner.Scan("kotlin", Path.Combine(folder, "src", "test", "kotlin", "calc", "CalculatorTest.kt"), kotlin, context: new TestFileContext { Target = ":app" });
        check(tests.Select(t => t.Selector).SequenceEqual(new[] { "calc.CalculatorTest.adds", "calc.CalculatorTest.adds big numbers", "calc.CalculatorTest.positive", "calc.CalculatorTest$Division.divides" }),
            "Kotlin JUnit 5 tests, backtick names, parameterized and nested classes: " + string.Join(", ", tests));
        check(tests[1].Ignored && !tests[0].Ignored && tests[2].Parameterized && tests[3].Suite == "calc.CalculatorTest.Division" && tests[0].Line == 7 && tests[0].Target == ":app", "Kotlin ignored, parameterized, suites, lines");
        var java = "package calc;\n\nimport org.junit.Test;\n\npublic class LegacyTest {\n    @Test\n    public void works() throws Exception { }\n\n    @org.junit.jupiter.api.Test\n    void jupiter() { }\n}\n";
        var javaTests = TestSourceScanner.Scan("kotlin", @"C:\p\src\test\java\calc\LegacyTest.java", java);
        check(javaTests.Select(t => t.Selector).SequenceEqual(new[] { "calc.LegacyTest.works", "calc.LegacyTest.jupiter" }), "Java JUnit 4 and 5 tests: " + string.Join(", ", javaTests));
        Write(Path.Combine(folder, "settings.gradle.kts"), "include(\"app\")\n");
        Write(Path.Combine(folder, "build.gradle.kts"), "");
        Write(Path.Combine(folder, "app", "build.gradle.kts"), "");
        var file = Write(Path.Combine(folder, "app", "src", "test", "kotlin", "calc", "CalculatorTest.kt"), kotlin);
        Write(Path.Combine(folder, "app", "src", "main", "kotlin", "calc", "Calculator.kt"), "package calc\nclass Calculator { @Test fun notATestFolder() {} }\n");
        var project = TestProject.ForFile(file)!;
        check(project.Language == "kotlin" && string.Equals(project.Directory, folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase), "A Kotlin file's project is the Gradle build root: " + project.Directory);
        check(project.GradleProjectPath(file) == ":app" && project.Discover(TestFramework.JUnit5).Count == 4, "Gradle project path and test-source-set-only discovery");
        check(TestProject.IsJvmTestSource(@"C:\p\src\jvmTest\kotlin\A.kt") && TestProject.IsJvmTestSource(@"C:\p\src\commonTest\A.kt") && !TestProject.IsJvmTestSource(@"C:\p\src\main\A.kt"), "JVM test source sets");
        check(TestRunner.GradleTestTask(@"C:\p\src\test\kotlin\A.kt") == "test" && TestRunner.GradleTestTask(@"C:\p\src\commonTest\A.kt") == "jvmTest" && TestRunner.GradleTestTask(@"C:\p\src\integrationTest\A.kt") == "integrationTest",
            "Gradle test task per source set");
    }

    private static void ScanNative(Action<bool, string> check)
    {
        var gtest = "#include <gtest/gtest.h>\n\nTEST(MathTest, Adds) {\n  EXPECT_EQ(2, 1 + 1);\n}\n\nTEST_F(Fixture, Uses) {}\nTEST_P(ParamTest, Each) {}\nTYPED_TEST(TypedTest, Works) {}\n// TEST(Commented, Out) {}\n  FRIEND_TEST(A, B);\n";
        var g = TestSourceScanner.Scan("cpp", @"C:\p\tests\math_test.cpp", gtest, TestFramework.GoogleTest);
        check(g.Select(t => t.Selector).SequenceEqual(new[] { "MathTest.Adds", "Fixture.Uses", "*/ParamTest.Each/*", "TypedTest/*.Works" }), "GoogleTest macros and filters: " + string.Join(", ", g.Select(t => t.Selector)));
        check(g[0].Line == 3 && g[0].DisplayName == "MathTest.Adds" && g[2].Parameterized && !g[0].Parameterized, "GoogleTest lines, names, parameterized");
        var catch2 = "#include <catch2/catch_test_macros.hpp>\n\nTEST_CASE(\"adds, numbers [fast]\", \"[math]\") {\n  REQUIRE(1 + 1 == 2);\n}\nSCENARIO(\"vectors grow\") {}\nTEST_CASE_METHOD(Fixture, \"with fixture\") {}\n";
        var c = TestSourceScanner.Scan("cpp", @"C:\p\tests\t.cpp", catch2, TestFramework.Catch2);
        check(c.Select(t => t.Name).SequenceEqual(new[] { "adds, numbers [fast]", "Scenario: vectors grow", "with fixture" }), "Catch2 test cases, scenarios and fixtures: " + string.Join(" | ", c.Select(t => t.Name)));
        check(c[0].Selector == "adds\\, numbers \\[fast\\]" && TestSourceScanner.EscapeCatch2("~x*") == "\\~x\\*", "Catch2 test specs are escaped");
        var check_ = "#include <check.h>\n\nSTART_TEST(test_money_create)\n{\n    ck_assert_int_eq(5, 5);\n}\nEND_TEST\n\nSTART_TEST(test_money_neg) { } END_TEST\n";
        var k = TestSourceScanner.Scan("c", @"C:\p\tests\check_money.c", check_, TestFramework.Check);
        check(k.Select(t => t.Name).SequenceEqual(new[] { "test_money_create", "test_money_neg" }) && k[0].Line == 3, "Check START_TEST");
        var cmocka = "#include <cmocka.h>\n\nstatic void test_add(void **state) {\n    assert_int_equal(2, 2);\n}\nstatic void test_sub(void **state) {}\n\nint main(void) {\n    const struct CMUnitTest tests[] = {\n        cmocka_unit_test(test_add),\n        cmocka_unit_test_setup_teardown(test_sub, setup, teardown),\n    };\n    return cmocka_run_group_tests_name(\"math\", tests, NULL, NULL);\n}\n";
        var m = TestSourceScanner.Scan("c", @"C:\p\tests\test_math.c", cmocka, TestFramework.CMocka);
        check(m.Select(t => t.Name).SequenceEqual(new[] { "test_add", "test_sub" }) && m[0].Line == 3 && m[1].Line == 6 && m[0].Suite == "math", "CMocka tests at their definitions with the group name");
        check(TestSourceScanner.Scan("c", "x.c", cmocka).Count == 2 && TestSourceScanner.Scan("cpp", "x.cpp", gtest).Count == 4, "Native frameworks are recognized without a detected framework");
    }

    // ------------------------------------------------------------------ detection

    private static void DetectZig(string folder, Action<bool, string> check)
    {
        Directory.CreateDirectory(folder);
        var zig = Write(Path.Combine(folder, "tools", "zig.exe"), "");
        var project = TestProject.ForDirectory("zig", folder);
        var plain = TestRunnerDetector.Detect(project, For("zig"), Tools(("zig", zig)));
        check(plain.Kind == TestRunnerKind.ZigTest && plain.Source == TestRunnerSource.Default && plain.CanRun && plain.Executable == zig, "Zig without build.zig: zig test (default): " + plain.Description);
        Write(Path.Combine(folder, "build.zig"), "pub fn build(b: *std.Build) void {\n    const filter = b.option([]const u8, \"test-filter\", \"\");\n    const step = b.step(\"test\", \"Run unit tests\");\n}\n");
        var build = TestRunnerDetector.Detect(project, For("zig"), Tools(("zig", zig)));
        check(build.Kind == TestRunnerKind.ZigBuildTest && build.Source == TestRunnerSource.ProjectConfiguration && build.ZigHasTestStep && build.ZigTestFilterOption, "build.zig with a test step: zig build test: " + build.Description);
        var user = TestRunnerDetector.Detect(project, For("zig", s => s.ZigRunner = TestRunnerKind.ZigTest), Tools(("zig", zig)));
        check(user.Kind == TestRunnerKind.ZigTest && user.Source == TestRunnerSource.UserSetting, "The user's Zig runner wins over build.zig");
        var missing = TestRunnerDetector.Detect(project, For("zig"), Tools());
        check(!missing.CanRun && missing.Problem!.Contains("zig.exe was not found") && missing.Problem.Contains("Tools > Options"), "Missing zig.exe gives a clear message: " + missing.Problem);
        var configured = TestRunnerDetector.Detect(project, For("zig", s => s.ZigRunnerPath = "tools\\zig.exe"), Tools());
        check(configured.CanRun && string.Equals(configured.Executable, zig, StringComparison.OrdinalIgnoreCase), "A relative runner path resolves under the project");
        var off = TestRunnerDetector.Detect(project, For("zig", s => s.ZigRunTests = false), Tools(("zig", zig)));
        check(!off.CanRun && off.Problem!.Contains("turned off"), "Run Tests off is reported");
    }

    private static void DetectRust(string folder, Action<bool, string> check)
    {
        var cargo = Write(Path.Combine(folder, "bin", "cargo.exe"), "");
        var nextest = Path.Combine(folder, "bin", "cargo-nextest.exe");
        var project = TestProject.ForDirectory("rust", folder);
        var none = TestRunnerDetector.Detect(project, For("rust"), Tools(("cargo", cargo)));
        check(!none.CanRun && none.Problem!.Contains("No Cargo.toml"), "Rust without Cargo.toml is reported");
        Write(Path.Combine(folder, "Cargo.toml"), "[package]\nname = \"x\"\n");
        var plain = TestRunnerDetector.Detect(project, For("rust"), Tools(("cargo", cargo)));
        check(plain.Kind == TestRunnerKind.CargoTest && plain.Source == TestRunnerSource.ProjectConfiguration && plain.CanRun && !plain.RustWorkspace, "Cargo.toml without nextest: cargo test");
        var withNextest = TestRunnerDetector.Detect(project, For("rust"), Tools(("cargo", cargo), ("cargo-nextest", nextest)));
        check(withNextest.Kind == TestRunnerKind.CargoNextest && withNextest.Source == TestRunnerSource.Default, "An installed cargo-nextest is preferred");
        Write(Path.Combine(folder, ".config", "nextest.toml"), "");
        var configured = TestRunnerDetector.Detect(project, For("rust"), Tools(("cargo", cargo), ("cargo-nextest", nextest)));
        check(configured.Kind == TestRunnerKind.CargoNextest && configured.Source == TestRunnerSource.ProjectConfiguration, "nextest.toml makes nextest the project's runner");
        var forced = TestRunnerDetector.Detect(project, For("rust", s => s.RustRunner = TestRunnerKind.CargoNextest), Tools(("cargo", cargo)));
        check(!forced.CanRun && forced.Problem!.Contains("cargo install cargo-nextest"), "nextest chosen but missing: install hint");
        var userCargo = TestRunnerDetector.Detect(project, For("rust", s => s.RustRunner = TestRunnerKind.CargoTest), Tools(("cargo", cargo), ("cargo-nextest", nextest)));
        check(userCargo.Kind == TestRunnerKind.CargoTest && userCargo.Source == TestRunnerSource.UserSetting, "The user's cargo test wins over nextest");
        var noCargo = TestRunnerDetector.Detect(project, For("rust"), Tools());
        check(!noCargo.CanRun && noCargo.Problem!.Contains("rustup"), "Missing cargo gives the rustup hint");
        Write(Path.Combine(folder, "Cargo.toml"), "[workspace]\nmembers = [\"a\"]\n");
        check(TestRunnerDetector.Detect(project, For("rust"), Tools(("cargo", cargo))).RustWorkspace, "A workspace manifest is recognized");
    }

    private static void DetectDart(string folder, Action<bool, string> check)
    {
        var dart = Write(Path.Combine(folder, "sdk", "bin", "dart.exe"), "");
        var flutter = Write(Path.Combine(folder, "sdk", "bin", "flutter.bat"), "");
        Write(Path.Combine(folder, "console", "pubspec.yaml"), "name: console\ndev_dependencies:\n  test: ^1.25.0\n");
        Write(Path.Combine(folder, "app", "pubspec.yaml"), "name: app\ndependencies:\n  flutter:\n    sdk: flutter\ndev_dependencies:\n  flutter_test:\n    sdk: flutter\n");
        var console = TestRunnerDetector.Detect(TestProject.ForDirectory("dart", Path.Combine(folder, "console")), For("dart"), Tools(("dart", dart), ("flutter", flutter)));
        check(console.Kind == TestRunnerKind.DartTest && console.Framework == TestFramework.DartTest && console.Executable == dart && console.CanRun, "Dart package: dart test: " + console.Description);
        var app = TestRunnerDetector.Detect(TestProject.ForDirectory("dart", Path.Combine(folder, "app")), For("dart"), Tools(("dart", dart), ("flutter", flutter)));
        check(app.Kind == TestRunnerKind.FlutterTest && app.Source == TestRunnerSource.ProjectConfiguration && app.Executable == flutter, "Flutter app: flutter test");
        var noFlutter = TestRunnerDetector.Detect(TestProject.ForDirectory("dart", Path.Combine(folder, "app")), For("dart"), Tools(("dart", dart)));
        check(!noFlutter.CanRun && noFlutter.Problem!.Contains("flutter was not found"), "Flutter app without the Flutter SDK: clear message");
        var user = TestRunnerDetector.Detect(TestProject.ForDirectory("dart", Path.Combine(folder, "app")), For("dart", s => { s.DartRunner = TestRunnerKind.DartTest; s.DartRunnerPath = dart; }), Tools());
        check(user.Kind == TestRunnerKind.DartTest && user.Executable == dart && user.Source == TestRunnerSource.UserSetting, "The user's Dart runner and path win");
        var none = TestRunnerDetector.Detect(TestProject.ForDirectory("dart", folder), For("dart"), Tools(("dart", dart)));
        check(!none.CanRun && none.Problem!.Contains("pubspec.yaml"), "No pubspec.yaml is reported");
    }

    private static void DetectKotlin(string folder, Action<bool, string> check)
    {
        var junit5 = Path.Combine(folder, "junit5");
        Write(Path.Combine(junit5, "settings.gradle.kts"), "rootProject.name = \"x\"\n");
        Write(Path.Combine(junit5, "build.gradle.kts"), "dependencies { testImplementation(kotlin(\"test\")) }\ntasks.test { useJUnitPlatform() }\n");
        var wrapper = Write(Path.Combine(junit5, "gradlew.bat"), "@echo off\n");
        var choice = TestRunnerDetector.Detect(TestProject.ForDirectory("kotlin", junit5), For("kotlin"), Tools());
        check(choice.Kind == TestRunnerKind.GradleTest && choice.Framework == TestFramework.JUnit5 && choice.Executable == wrapper && choice.CanRun && choice.Source == TestRunnerSource.ProjectConfiguration,
            "Gradle with the JUnit Platform: " + choice.Description);
        var junit4 = Path.Combine(folder, "junit4");
        Write(Path.Combine(junit4, "build.gradle"), "dependencies { testImplementation 'junit:junit:4.13.2' }\n");
        var four = TestRunnerDetector.Detect(TestProject.ForDirectory("kotlin", junit4), For("kotlin"), Tools(("gradle", @"C:\gradle\bin\gradle.bat")));
        check(four.Framework == TestFramework.JUnit4 && four.Executable == @"C:\gradle\bin\gradle.bat", "Gradle with JUnit 4 and gradle from PATH");
        var none = TestRunnerDetector.Detect(TestProject.ForDirectory("kotlin", junit4), For("kotlin"), Tools());
        check(!none.CanRun && none.Problem!.Contains("gradlew.bat"), "No wrapper and no gradle: clear message");
        var empty = TestRunnerDetector.Detect(TestProject.ForDirectory("kotlin", Path.Combine(folder, "empty")), For("kotlin"), Tools());
        check(!empty.CanRun && empty.Problem!.Contains("No Gradle build"), "No Gradle build is reported");
    }

    private static void DetectNative(string folder, Action<bool, string> check)
    {
        var ctest = Write(Path.Combine(folder, "cmake", "ctest.exe"), "");
        var c = Path.Combine(folder, "c-check");
        Write(Path.Combine(c, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)\nproject(money C)\nfind_package(Check REQUIRED)\nenable_testing()\nadd_test(NAME money COMMAND check_money)\n");
        var choice = TestRunnerDetector.Detect(TestProject.ForDirectory("c", c), For("c"), Tools(("ctest", ctest)));
        check(choice.Kind == TestRunnerKind.CTest && choice.Framework == TestFramework.Check && choice.Executable == ctest && choice.CanRun && choice.BuildDirectory == "build" && choice.Configuration == "Debug",
            "C with CMake tests and Check: CTest: " + choice.Description);
        var noCtest = TestRunnerDetector.Detect(TestProject.ForDirectory("c", c), For("c"), Tools());
        check(!noCtest.CanRun && noCtest.Problem!.Contains("ctest was not found"), "Missing ctest is reported");
        var cmocka = Path.Combine(folder, "c-cmocka");
        Write(Path.Combine(cmocka, "conanfile.txt"), "[requires]\ncmocka/1.1.7\n");
        Write(Path.Combine(cmocka, "Makefile"), "test: test_math\n\t./test_math\n");
        var program = Write(Path.Combine(cmocka, "build", "Debug", "test_math.exe"), "");
        var direct = TestRunnerDetector.Detect(TestProject.ForDirectory("c", cmocka), For("c"), Tools(("ctest", ctest)));
        check(direct.Kind == TestRunnerKind.CMocka && direct.Framework == TestFramework.CMocka && direct.TestPrograms.Single() == program && direct.CanRun, "C with CMocka and no CTest: the test program runs directly: " + direct.Description);
        var nothing = Path.Combine(folder, "c-nothing");
        Write(Path.Combine(nothing, "CMakeLists.txt"), "project(x C)\nadd_executable(x main.c)\n");
        var unknown = TestRunnerDetector.Detect(TestProject.ForDirectory("c", nothing), For("c"), Tools(("ctest", ctest)));
        check(!unknown.CanRun && unknown.Problem!.Contains("No tests are registered"), "A C project without tests or a framework: clear message: " + unknown.Problem);
        var includes = Path.Combine(folder, "c-includes");
        Write(Path.Combine(includes, "Makefile"), "all:\n");
        Write(Path.Combine(includes, "tests", "t.c"), "#include <check.h>\nSTART_TEST(a) {} END_TEST\n");
        check(TestRunnerDetector.Detect(TestProject.ForDirectory("c", includes), For("c"), Tools()).Framework == TestFramework.Check, "Check found through the sources' includes");

        var gtest = Path.Combine(folder, "cpp-gtest");
        Write(Path.Combine(gtest, "CMakeLists.txt"), "project(x CXX)\nfind_package(GTest REQUIRED)\nenable_testing()\nadd_executable(t t.cpp)\ntarget_link_libraries(t GTest::gtest_main)\ninclude(GoogleTest)\ngtest_discover_tests(t)\n");
        Write(Path.Combine(gtest, "x.cppproj"), "");
        var g = TestRunnerDetector.Detect(TestProject.ForDirectory("cpp", gtest), For("cpp"), Tools(("ctest", ctest)));
        check(g.Kind == TestRunnerKind.CTest && g.Framework == TestFramework.GoogleTest, "C++ with gtest_discover_tests: CTest + GoogleTest");
        var catch2 = Path.Combine(folder, "cpp-catch2");
        Write(Path.Combine(catch2, "vcpkg.json"), "{ \"dependencies\": [ \"catch2\" ] }\n");
        var catchProgram = Write(Path.Combine(catch2, "build", "unit_tests.exe"), "");
        var k = TestRunnerDetector.Detect(TestProject.ForDirectory("cpp", catch2), For("cpp"), Tools());
        check(k.Kind == TestRunnerKind.Catch2 && k.TestPrograms.Single() == catchProgram, "C++ with Catch2 from vcpkg.json: the program runs directly");
        var user = TestRunnerDetector.Detect(TestProject.ForDirectory("cpp", catch2), For("cpp", s => { s.CppRunner = TestRunnerKind.GoogleTest; s.CppRunnerPath = "build\\missing.exe"; }), Tools());
        check(user.Kind == TestRunnerKind.GoogleTest && user.Source == TestRunnerSource.UserSetting && !user.CanRun && user.Problem!.Contains("missing.exe"), "The user's runner and a missing test program");
        check(TestRunnerDetector.CTestLocation("cmake --build out && ctest --test-dir out/build -C Release --output-on-failure") == ("out/build", "Release")
            && TestRunnerDetector.CTestLocation("") == ("build", "Debug"), "CTest folder and configuration from the project's Test command");
        check(TestRunnerDetector.DetectNativeFramework("cpp", "FetchContent_Declare(googletest URL x)", "") == TestFramework.GoogleTest
            && TestRunnerDetector.DetectNativeFramework("cpp", "", "#include <catch2/catch_all.hpp>") == TestFramework.Catch2
            && TestRunnerDetector.DetectNativeFramework("c", "pkg_check_modules(CHECK REQUIRED check)", "") == TestFramework.Check
            && TestRunnerDetector.DetectNativeFramework("c", "", "") == TestFramework.Unknown, "Native framework detection from build files and includes");
    }

    // ------------------------------------------------------------------ parsing

    private static IReadOnlyList<string> Lines(string text) => text.Replace("\r\n", "\n").Split('\n');

    private static void ParseZig(Action<bool, string> check)
    {
        var terminal = TestOutputParsers.ZigText(Lines(
            "1/3 math.test.adds numbers...OK\n" +
            "2/3 math.test.subtracts...expected 3, found 2\n" +
            "FAIL (TestExpectedEqual)\n" +
            @"C:\zig\lib\std\testing.zig:93:17: 0x7ff6 in expectEqual__anon_1 (test.exe.obj)" + "\n" +
            "                return error.TestExpectedEqual;\n" +
            @"C:\proj\src\math.zig:12:5: 0x7ff7 in test.subtracts (test.exe.obj)" + "\n" +
            "    try std.testing.expectEqual(3, sub(5, 3));\n" +
            "3/3 math.test.later...SKIP\n" +
            "1 passed; 1 skipped; 1 failed.\n"), @"C:\proj");
        check(terminal.Results.Count == 3 && terminal.Results[0].Outcome == TestOutcome.Passed && terminal.Results[2].Outcome == TestOutcome.Skipped, "zig test progress lines");
        var failed = terminal.Results[1];
        check(failed.Outcome == TestOutcome.Failed && failed.Message.Contains("expected 3, found 2") && failed.Message.Contains("TestExpectedEqual")
            && failed.FailureFile == @"C:\proj\src\math.zig" && failed.FailureLine == 12, "zig test failure message and the first frame outside std: " + failed.Message + " @ " + failed.FailureFile + ":" + failed.FailureLine);
        check(terminal.Passed == 1 && terminal.Failed == 1 && terminal.Skipped == 1, "zig test totals");
        var build = TestOutputParsers.ZigText(Lines(
            "test\n└─ run test 1 pass, 1 fail (2 total)\n" +
            "error: 'main.test.sub' failed: expected 3, found 2\n" +
            @"src\main.zig:10:5: 0x7ff6 in test.sub (test.exe.obj)" + "\n" +
            "error: while executing test 'main.test.sub', the following test command failed:\n" +
            "Build Summary: 1/3 steps succeeded; 1 failed; 1/2 tests passed; 1 failed\n"), @"C:\proj");
        check(build.Results.Single().Name == "main.test.sub" && build.Results[0].Outcome == TestOutcome.Failed && build.Results[0].Message == "expected 3, found 2"
            && build.Results[0].FailureLine == 10 && build.Passed == 1 && build.Failed == 1 && build.ReportsFailuresOnly, "zig build test failures and summary");
        var passed = TestOutputParsers.ZigText(Lines("All 4 tests passed.\n"), @"C:\proj");
        check(passed.Passed == 4 && passed.Failed == 0 && passed.Results.Count == 0, "zig test 'All N tests passed'");
        var compile = TestOutputParsers.ZigText(Lines(@"src\main.zig:3:5: error: use of undeclared identifier 'x'" + "\n"), @"C:\proj");
        check(compile.Errors.Count == 1 && compile.Results.Count == 0, "Zig compile errors are errors, not results");
    }

    private static void ParseLibtest(Action<bool, string> check)
    {
        var parse = TestOutputParsers.Libtest(Lines(
            "   Compiling calc v0.1.0 (C:\\proj)\n" +
            "    Finished `test` profile [unoptimized + debuginfo] target(s) in 0.50s\n" +
            "     Running unittests src\\lib.rs (target\\debug\\deps\\calc-1a2b.exe)\n\n" +
            "running 3 tests\n" +
            "test tests::adds ... ok\n" +
            "test tests::slow ... ignored, needs network\n" +
            "test tests::subtracts ... FAILED\n\n" +
            "failures:\n\n" +
            "---- tests::subtracts stdout ----\n" +
            "printed by the test\n" +
            "\nthread 'tests::subtracts' panicked at src\\lib.rs:14:9:\n" +
            "assertion `left == right` failed\n  left: 1\n right: 2\n" +
            "note: run with `RUST_BACKTRACE=1` environment variable to display a backtrace\n\n\n" +
            "failures:\n    tests::subtracts\n\n" +
            "test result: FAILED. 1 passed; 1 failed; 1 ignored; 0 measured; 0 filtered out; finished in 0.00s\n\n" +
            "     Running tests\\it.rs (target\\debug\\deps\\it-3c4d.exe)\n\n" +
            "running 1 test\ntest integration ... ok\n\n" +
            "test result: ok. 1 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s\n" +
            "error: test failed, to rerun pass `--lib`\n"), @"C:\proj");
        check(parse.Results.Count == 4 && parse.Results.Count(r => r.Outcome == TestOutcome.Passed) == 2 && parse.Results[1].Outcome == TestOutcome.Skipped && parse.Results[1].Message == "needs network",
            "cargo test results per binary: " + string.Join(", ", parse.Results));
        var failed = parse.Results[2];
        check(failed.Outcome == TestOutcome.Failed && failed.Message.StartsWith("assertion `left == right` failed") && failed.Message.Contains("right: 2") && !failed.Message.Contains("RUST_BACKTRACE")
            && failed.FailureFile == @"C:\proj\src\lib.rs" && failed.FailureLine == 14 && failed.Output.Contains("printed by the test"), "Rust panic message, location and captured output: " + failed.Message);
        check(parse.Results[0].Binary == @"src\lib.rs" && parse.Results[3].Binary == @"tests\it.rs" && parse.Passed == 2 && parse.Failed == 1 && parse.Skipped == 1 && parse.Errors.Count == 0, "Rust binaries and totals");
        var old = TestOutputParsers.Libtest(Lines("test t ... FAILED\nfailures:\n---- t stdout ----\nthread 't' panicked at 'boom', src/main.rs:3:5\nfailures:\n"), @"C:\proj");
        check(old.Results[0].Message == "boom" && old.Results[0].FailureLine == 3, "Old panic format (before Rust 1.73)");
        var compile = TestOutputParsers.Libtest(Lines("error[E0425]: cannot find value `x` in this scope\n --> src\\lib.rs:3:5\n  |\nerror: could not compile `calc` (lib test) due to 1 previous error\n"), @"C:\proj");
        check(compile.Errors.Count == 2 && compile.Errors[0].StartsWith(@"src\lib.rs(3,5): error[E0425]"), "Rust compile errors with their location: " + string.Join(" | ", compile.Errors));
    }

    private static void ParseNextest(Action<bool, string> check)
    {
        var parse = TestOutputParsers.Nextest(Lines(
            "    Starting 3 tests across 2 binaries\n" +
            "        PASS [   0.004s] calc tests::adds\n" +
            "        FAIL [   0.012s] calc tests::subtracts\n" +
            "--- STDOUT:              calc tests::subtracts ---\n\nrunning 1 test\ntest tests::subtracts ... FAILED\n" +
            "--- STDERR:              calc tests::subtracts ---\nthread 'tests::subtracts' panicked at src\\lib.rs:14:9:\nassertion failed: false\n\n" +
            "        SKIP [         ] calc::it slow\n" +
            "------------\n     Summary [   0.020s] 3 tests run: 1 passed, 1 failed, 1 skipped\n"), @"C:\proj");
        check(parse.Results.Count == 3 && parse.Results[0].Duration == TimeSpan.FromMilliseconds(4) && parse.Results[2].Outcome == TestOutcome.Skipped, "nextest per-test status and time");
        check(parse.Results[1].Outcome == TestOutcome.Failed && parse.Results[1].Message == "assertion failed: false" && parse.Results[1].FailureLine == 14, "nextest failure output");
        check(parse.Passed == 1 && parse.Failed == 1 && parse.Skipped == 1, "nextest summary");
        check(TestOutputParsers.NextestTarget("calc") == "calc@lib" && TestOutputParsers.NextestTarget("calc::bin/tool") == "calc@bin:tool" && TestOutputParsers.NextestTarget("calc::it") == "calc@test:it", "nextest binary ids");
    }

    private static void ParseDart(Action<bool, string> check)
    {
        var lines = new[]
        {
            "{\"protocolVersion\":\"0.1.1\",\"runnerVersion\":\"1.25.0\",\"type\":\"start\",\"time\":0}",
            "{\"suite\":{\"id\":0,\"platform\":\"vm\",\"path\":\"test\\\\calc_test.dart\"},\"type\":\"suite\",\"time\":0}",
            "{\"test\":{\"id\":1,\"name\":\"loading test\\\\calc_test.dart\",\"suiteID\":0,\"groupIDs\":[],\"line\":null,\"column\":null,\"url\":null},\"type\":\"testStart\",\"time\":1}",
            "{\"testID\":1,\"result\":\"success\",\"skipped\":false,\"hidden\":true,\"type\":\"testDone\",\"time\":100}",
            "{\"test\":{\"id\":3,\"name\":\"Calculator adds\",\"suiteID\":0,\"groupIDs\":[2],\"line\":5,\"column\":5,\"url\":\"file:///C:/proj/test/calc_test.dart\"},\"type\":\"testStart\",\"time\":110}",
            "{\"testID\":3,\"messageType\":\"print\",\"message\":\"hello\",\"type\":\"print\",\"time\":111}",
            "{\"testID\":3,\"result\":\"success\",\"skipped\":false,\"hidden\":false,\"type\":\"testDone\",\"time\":120}",
            "{\"test\":{\"id\":4,\"name\":\"top\",\"suiteID\":0,\"groupIDs\":[],\"line\":9,\"column\":3,\"url\":\"file:///C:/proj/test/calc_test.dart\"},\"type\":\"testStart\",\"time\":121}",
            "{\"testID\":4,\"error\":\"Expected: <3>\\n  Actual: <2>\\n\",\"stackTrace\":\"package:matcher                expect\\ntest\\\\calc_test.dart 10:5  main.<fn>\\n\",\"isFailure\":true,\"type\":\"error\",\"time\":130}",
            "{\"testID\":4,\"result\":\"failure\",\"skipped\":false,\"hidden\":false,\"type\":\"testDone\",\"time\":131}",
            "{\"success\":false,\"type\":\"done\",\"time\":140}",
        };
        var parse = TestOutputParsers.DartJson(lines, @"C:\proj");
        check(parse.Results.Count == 2 && parse.Results[0].Name == "Calculator adds" && parse.Results[0].Outcome == TestOutcome.Passed && parse.Results[0].Output.Contains("hello")
            && parse.Results[0].Duration == TimeSpan.FromMilliseconds(10) && string.Equals(parse.Results[0].Binary, @"C:\proj\test\calc_test.dart", StringComparison.OrdinalIgnoreCase), "Dart JSON results, output and time");
        var failed = parse.Results[1];
        check(failed.Outcome == TestOutcome.Failed && failed.Message.Contains("Actual: <2>") && !failed.Message.Contains("main.<fn>") && failed.StackTrace.Contains("main.<fn>")
            && failed.FailureLine == 10 && failed.FailureFile.EndsWith(@"test\calc_test.dart", StringComparison.OrdinalIgnoreCase), "Dart failure message, stack and location: " + failed.Message + " @ " + failed.FailureFile + ":" + failed.FailureLine);
    }

    private static void ParseJUnit(Action<bool, string> check)
    {
        var gradle = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuite name=\"calc.CalculatorTest\" tests=\"3\" skipped=\"1\" failures=\"1\" errors=\"0\" timestamp=\"2026-11-16T10:00:00\" hostname=\"h\" time=\"0.05\">\n" +
            "  <properties/>\n  <testcase name=\"adds()\" classname=\"calc.CalculatorTest\" time=\"0.012\"/>\n" +
            "  <testcase name=\"subtracts()\" classname=\"calc.CalculatorTest\" time=\"0.003\">\n    <failure message=\"org.opentest4j.AssertionFailedError: expected: &lt;3&gt; but was: &lt;2&gt;\" type=\"org.opentest4j.AssertionFailedError\">org.opentest4j.AssertionFailedError: expected: &lt;3&gt; but was: &lt;2&gt;\n\tat app//org.junit.jupiter.api.AssertionUtils.fail(AssertionUtils.java:151)\n\tat app//calc.CalculatorTest.subtracts(CalculatorTest.kt:14)\n</failure>\n  </testcase>\n" +
            "  <testcase name=\"later()\" classname=\"calc.CalculatorTest\" time=\"0.0\">\n    <skipped/>\n  </testcase>\n  <system-out><![CDATA[]]></system-out>\n</testsuite>\n";
        var parse = TestOutputParsers.JUnitXml(gradle, @"C:\proj");
        check(parse.Results.Count == 3 && parse.Results[0].Outcome == TestOutcome.Passed && parse.Results[0].Duration == TimeSpan.FromMilliseconds(12) && parse.Results[2].Outcome == TestOutcome.Skipped, "Gradle JUnit XML");
        check(parse.Results[1].Outcome == TestOutcome.Failed && parse.Results[1].Message.Contains("expected: <3> but was: <2>") && parse.Results[1].Suite == "calc.CalculatorTest", "Gradle failure message");
        check(TestOutputParsers.FindJvmFrame(parse.Results[1].StackTrace, "calc.CalculatorTest") == ("CalculatorTest.kt", 14), "Kotlin failure line from the stack frame in the test class");
        check(TestOutputParsers.JvmMethodName("sum(int, int)[1]") == "sum" && TestOutputParsers.JvmMethodName("adds big numbers()") == "adds big numbers", "JUnit method names");
        check(parse.Passed == 1 && parse.Failed == 1 && parse.Skipped == 1, "JUnit totals");
        var gtest = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuites tests=\"3\" failures=\"1\" disabled=\"0\" errors=\"0\" time=\"0.01\" name=\"AllTests\">\n  <testsuite name=\"MathTest\" tests=\"2\" failures=\"1\" disabled=\"0\" skipped=\"0\" errors=\"0\" time=\"0\">\n" +
            "    <testcase name=\"Adds\" file=\"C:\\p\\t.cpp\" line=\"3\" status=\"run\" result=\"completed\" time=\"0.001\" classname=\"MathTest\" />\n" +
            "    <testcase name=\"Subtracts\" status=\"run\" result=\"completed\" time=\"0\" classname=\"MathTest\">\n      <failure message=\"C:\\p\\t.cpp:12&#x0A;Expected equality of these values:&#x0A;  1&#x0A;  2\" type=\"\"><![CDATA[C:\\p\\t.cpp:12\nExpected equality of these values:\n  1\n  2]]></failure>\n    </testcase>\n  </testsuite>\n" +
            "  <testsuite name=\"Inst/ParamTest\" tests=\"1\"><testcase name=\"Each/0\" value_param=\"1\" status=\"run\" result=\"skipped\" time=\"0\" classname=\"Inst/ParamTest\"><skipped message=\"later\"/></testcase></testsuite>\n</testsuites>\n";
        var g = TestOutputParsers.JUnitXml(gtest, @"C:\p");
        check(g.Results.Count == 3 && g.Results[1].Outcome == TestOutcome.Failed && g.Results[1].FailureFile == @"C:\p\t.cpp" && g.Results[1].FailureLine == 12 && g.Results[2].Outcome == TestOutcome.Skipped, "GoogleTest XML with failure location");
        check(TestOutputParsers.GoogleTestBaseName("Inst/ParamTest", "Each/0") == "ParamTest.Each" && TestOutputParsers.GoogleTestBaseName("TypedTest/0", "Works") == "TypedTest.Works", "GoogleTest parameterized names");
        var catch2 = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuites>\n  <testsuite name=\"tests.exe\" errors=\"0\" failures=\"1\" skipped=\"0\" tests=\"3\" hostname=\"tbd\" time=\"0.01\">\n" +
            "    <testcase classname=\"tests.exe.global\" name=\"adds\" time=\"0.001\" status=\"run\"/>\n" +
            "    <testcase classname=\"tests.exe.global\" name=\"subtracts\" time=\"0.001\" status=\"run\">\n      <failure message=\"sub(3, 1) == 3\" type=\"REQUIRE\">\nFAILED:\n  REQUIRE( sub(3, 1) == 3 )\nwith expansion:\n  2 == 3\nat C:\\p\\tests\\t.cpp:12\n      </failure>\n    </testcase>\n  </testsuite>\n</testsuites>\n";
        var k = TestOutputParsers.JUnitXml(catch2, @"C:\p");
        check(k.Results[1].Outcome == TestOutcome.Failed && k.Results[1].Message == "sub(3, 1) == 3" && k.Results[1].FailureLine == 12 && k.Results[1].FailureFile == @"C:\p\tests\t.cpp", "Catch2 JUnit failure location");
        var ctest = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuite name=\"Linux-c++\" tests=\"2\" failures=\"1\" disabled=\"0\" skipped=\"0\" hostname=\"\" time=\"0\" timestamp=\"2026-11-16T10:00:00\" >\n" +
            "\t<testcase name=\"smoke\" classname=\"smoke\" time=\"0.02\" status=\"run\">\n\t\t<system-out>ok</system-out>\n\t</testcase>\n" +
            "\t<testcase name=\"broken\" classname=\"broken\" time=\"0.03\" status=\"fail\">\n\t\t<failure message=\"Failed\"/>\n\t\t<system-out>C:\\p\\broken.c(7): assertion failed</system-out>\n\t</testcase>\n</testsuite>\n";
        var c = TestOutputParsers.JUnitXml(ctest, @"C:\p");
        check(c.Results[0].Outcome == TestOutcome.Passed && c.Results[1].Outcome == TestOutcome.Failed && c.Results[1].FailureLine == 7 && c.Results[0].Output.Single() == "ok", "CTest JUnit status and output");
        check(TestOutputParsers.JUnitXml("<not xml", "C:\\").Errors.Count == 1, "An unreadable report is an error, not a crash");
    }

    private static void ParseCheck(Action<bool, string> check)
    {
        var parse = TestOutputParsers.CheckText(Lines(
            "Running suite(s): Money\n" +
            "66%: Checks: 3, Failures: 1, Errors: 0\n" +
            @"C:\p\tests\check_money.c:20:P:Core:test_money_create:0: Passed" + "\n" +
            @"C:\p\tests\check_money.c:31:F:Core:test_money_neg:0: Assertion 'm != NULL' failed" + "\n" +
            @"tests/check_money.c:40:P:Limits:test_limits:0: Passed" + "\n"), @"C:\p");
        check(parse.Results.Count == 3 && parse.Results[0].Outcome == TestOutcome.Passed && parse.Results[0].Suite == "Core", "Check verbose log");
        check(parse.Results[1].Outcome == TestOutcome.Failed && parse.Results[1].Message == "Assertion 'm != NULL' failed" && parse.Results[1].FailureFile == @"C:\p\tests\check_money.c" && parse.Results[1].FailureLine == 31,
            "Check failure with its location");
        check(parse.Passed == 2 && parse.Failed == 1 && !parse.ReportsFailuresOnly, "Check totals");
        var normal = TestOutputParsers.CheckText(Lines("100%: Checks: 2, Failures: 0, Errors: 0\n"), @"C:\p");
        check(normal.ReportsFailuresOnly && normal.Passed == 2, "Check without verbose output reports failures only");
    }

    private static void ParseCMocka(Action<bool, string> check)
    {
        var parse = TestOutputParsers.CMockaText(Lines(
            "[==========] math: Running 3 test(s).\n" +
            "[ RUN      ] test_add\n[       OK ] test_add\n" +
            "[ RUN      ] test_sub\n[  ERROR   ] --- 0x1 != 0x2\n[   LINE   ] --- C:\\p\\tests\\test_math.c:15: error: Failure!\n[  FAILED  ] test_sub\n" +
            "[ RUN      ] test_skip\n[  SKIPPED ] test_skip\n" +
            "[==========] math: 3 test(s) run.\n[  PASSED  ] 1 test(s).\n[  SKIPPED ] 1 test(s), listed below:\n[  SKIPPED ] test_skip\n[  FAILED  ] 1 test(s), listed below:\n[  FAILED  ] test_sub\n\n 1 FAILED TEST(S)\n"), @"C:\p");
        check(parse.Results.Count == 3 && parse.Results[0].Outcome == TestOutcome.Passed && parse.Results[2].Outcome == TestOutcome.Skipped && parse.Results[0].Suite == "math", "CMocka results; the summary list is not counted twice");
        check(parse.Results[1].Outcome == TestOutcome.Failed && parse.Results[1].Message == "0x1 != 0x2" && parse.Results[1].FailureLine == 15 && parse.Results[1].FailureFile == @"C:\p\tests\test_math.c", "CMocka failure with its location");
        check(parse.Passed == 1 && parse.Failed == 1 && parse.Skipped == 1, "CMocka totals");
    }

    private static void ParseGoogleTest(Action<bool, string> check)
    {
        var parse = TestOutputParsers.GoogleTestText(Lines(
            "[==========] Running 2 tests from 1 test suite.\n[----------] 2 tests from MathTest\n" +
            "[ RUN      ] MathTest.Adds\n[       OK ] MathTest.Adds (0 ms)\n" +
            "[ RUN      ] MathTest.Subtracts\n" + @"C:\p\t.cpp(12): error: Expected equality of these values:" + "\n  sub(3, 1)\n    Which is: 2\n  3\n[  FAILED  ] MathTest.Subtracts (1 ms)\n" +
            "[----------] 2 tests from MathTest (1 ms total)\n\n[==========] 2 tests from 1 test suite ran. (1 ms total)\n[  PASSED  ] 1 test.\n[  FAILED  ] 1 test, listed below:\n[  FAILED  ] MathTest.Subtracts\n"), @"C:\p");
        check(parse.Results.Count == 2 && parse.Results[0].Outcome == TestOutcome.Passed && parse.Results[1].Duration == TimeSpan.FromMilliseconds(1), "GoogleTest console results");
        check(parse.Results[1].Outcome == TestOutcome.Failed && parse.Results[1].Message.StartsWith(@"C:\p\t.cpp(12): error: Expected equality") && parse.Results[1].FailureLine == 12, "GoogleTest console failure");
        check(parse.Passed == 1 && parse.Failed == 1, "GoogleTest totals");
    }

    private static void ParseCatch2(Action<bool, string> check)
    {
        var rule = new string('-', 79);
        var parse = TestOutputParsers.Catch2Text(Lines(
            "\n" + rule + "\nsubtracts\n" + rule + "\n" + @"C:\p\tests\t.cpp(10)" + "\n" + new string('.', 79) + "\n\n" +
            @"C:\p\tests\t.cpp(12): FAILED:" + "\n  REQUIRE( sub(3, 1) == 3 )\nwith expansion:\n  2 == 3\n\n" +
            new string('=', 79) + "\ntest cases: 2 | 1 passed | 1 failed\nassertions: 2 | 1 passed | 1 failed\n"), @"C:\p");
        check(parse.Results.Single().Name == "subtracts" && parse.Results[0].Outcome == TestOutcome.Failed && parse.Results[0].FailureLine == 12 && parse.Results[0].Message.Contains("REQUIRE( sub(3, 1) == 3 )"),
            "Catch2 console failure: " + parse.Results.FirstOrDefault()?.Message);
        check(parse.Passed == 1 && parse.Failed == 1 && parse.ReportsFailuresOnly, "Catch2 totals, failures only");
        var all = TestOutputParsers.Catch2Text(Lines("All tests passed (5 assertions in 2 test cases)\n"), @"C:\p");
        check(all.Passed == 2 && all.Failed == 0, "Catch2 all passed");
    }

    private static void ParseCTestAndRunnables(Action<bool, string> check)
    {
        var json = "{\"kind\":\"ctestInfo\",\"version\":{\"major\":1,\"minor\":0},\"tests\":[{\"name\":\"MathTest.Adds\",\"command\":[\"C:\\\\p\\\\build\\\\Debug\\\\t.exe\",\"--gtest_filter=MathTest.Adds\"]},{\"name\":\"other\"}]}";
        var entries = TestRunner.ParseCTestJson(json);
        check(entries.Count == 2 && entries[0].Command[1] == "--gtest_filter=MathTest.Adds" && entries[1].Command.Count == 0, "ctest --show-only=json-v1");
        check(TestRunner.ParseCTestJson("garbage").Count == 0, "Unreadable CTest JSON gives no tests");
        // A CTest test that runs a whole CMocka program is replaced by the program's own results.
        var parse = new TestOutputParse();
        var whole = new TestResultInfo("math_tests", TestOutcome.Failed);
        whole.Output.AddRange(new[] { "[==========] Running 2 test(s).", "[ RUN      ] test_add", "[       OK ] test_add", "[ RUN      ] test_sub", "[  FAILED  ] test_sub", "[==========] 2 test(s) run." });
        parse.Results.Add(whole);
        TestRunner.ExpandCTestResults(parse, TestFramework.CMocka, @"C:\p");
        check(parse.Results.Select(r => r.Name + ":" + r.Outcome).SequenceEqual(new[] { "test_add:Passed", "test_sub:Failed" }) && parse.Results.All(r => r.Binary == "math_tests"), "CTest result expanded into CMocka tests");
        var runnables = JArray.Parse("[{\"label\":\"test tests::adds\",\"kind\":\"cargo\",\"location\":{\"targetUri\":\"file:///C:/p/src/lib.rs\",\"targetRange\":{\"start\":{\"line\":7,\"character\":4},\"end\":{\"line\":9,\"character\":5}}},\"args\":{\"workspaceRoot\":\"C:\\\\p\",\"cargoArgs\":[\"test\",\"--package\",\"calc\",\"--lib\"],\"executableArgs\":[\"tests::adds\",\"--exact\",\"--nocapture\"]}}," +
            "{\"label\":\"test-mod tests\",\"kind\":\"cargo\",\"args\":{\"cargoArgs\":[\"test\",\"--package\",\"calc\",\"--lib\"],\"executableArgs\":[\"tests\",\"--nocapture\"]}}," +
            "{\"label\":\"test it\",\"kind\":\"cargo\",\"location\":{\"targetRange\":{\"start\":{\"line\":0,\"character\":0}}},\"args\":{\"cargoArgs\":[\"test\",\"--package\",\"calc\",\"--test\",\"it\"],\"executableArgs\":[\"integration\",\"--exact\"]}}," +
            "{\"label\":\"run main\",\"kind\":\"cargo\",\"args\":{\"cargoArgs\":[\"run\",\"--package\",\"calc\"],\"executableArgs\":[]}}]");
        var rust = RustRunnables.Parse(runnables, @"C:\p\src\lib.rs");
        check(rust.Count == 2 && rust[0].Selector == "tests::adds" && rust[0].Target == "calc@lib" && rust[0].Line == 8 && rust[0].Suite == "tests" && rust[1].Target == "calc@test:it", "rust-analyzer runnables become tests (modules and run targets skipped)");
        check(TestDebugPlanner.CargoTestExecutable(new[]
        {
            "{\"reason\":\"compiler-artifact\",\"target\":{\"kind\":[\"lib\"],\"name\":\"calc\"},\"profile\":{\"test\":true},\"executable\":\"C:\\\\p\\\\target\\\\debug\\\\deps\\\\calc-1.exe\"}",
            "{\"reason\":\"compiler-artifact\",\"target\":{\"kind\":[\"test\"],\"name\":\"it\"},\"profile\":{\"test\":true},\"executable\":\"C:\\\\p\\\\target\\\\debug\\\\deps\\\\it-2.exe\"}",
            "not json",
        }, "calc@test:it") == @"C:\p\target\debug\deps\it-2.exe", "The test executable of a Cargo target for debugging");
        check(TestRunner.CargoTargetFlags("calc@test:it", true).SequenceEqual(new[] { "-p", "calc", "--test", "it" }) && TestRunner.CargoTargetFlags("calc@lib", false).SequenceEqual(new[] { "--lib" }), "Cargo target flags");
    }

    // ------------------------------------------------------------------ planning

    private static void Planning(string folder, Action<bool, string> check)
    {
        var zigDir = Path.Combine(folder, "zig");
        var zigFile = Write(Path.Combine(zigDir, "src", "main.zig"), "const std = @import(\"std\");\ntest \"a\" {}\ntest \"b\" {}\n");
        var depFile = Write(Path.Combine(zigDir, "src", "uses_dep.zig"), "const dep = @import(\"dep\");\ntest \"c\" {}\n");
        Write(Path.Combine(zigDir, "build.zig"), "const s = b.step(\"test\", \"\");\n");
        var zig = Write(Path.Combine(zigDir, "zig.exe"), "");
        var project = TestProject.ForDirectory("zig", zigDir);
        var choice = TestRunnerDetector.Detect(project, For("zig"), Tools(("zig", zig)));
        var discovered = project.Discover(TestFramework.ZigStd);
        var settings = new TestSettings();
        var whole = TestRunner.PlanAsync(project, choice, TestScope.Project, discovered, settings, CancellationToken.None).Result;
        check(whole.Commands.Single().Display == "zig.exe build test --summary all", "Zig project: zig build test: " + whole.Commands[0].Display);
        var one = TestRunner.PlanAsync(project, choice, TestScope.ForTests(discovered.Where(t => t.Name == "b")), discovered, settings, CancellationToken.None).Result;
        check(one.Commands.Single().Display == "zig.exe test src\\main.zig --test-filter b", "A standalone Zig file runs with zig test and a filter: " + one.Commands[0].Display);
        var dep = TestRunner.PlanAsync(project, choice, TestScope.ForTests(discovered.Where(t => t.Name == "c")), discovered, settings, CancellationToken.None).Result;
        check(dep.Commands.Single().Display.StartsWith("zig.exe build test") && dep.Notes.Count == 1, "A Zig file importing build.zig modules runs through zig build test");
        check(TestRunner.ZigFileStandsAlone("@import(\"std\"); @import(\"x.zig\");") && !TestRunner.ZigFileStandsAlone("@import(\"known-folders\");"), "Standalone Zig files");

        var rustDir = Path.Combine(folder, "rust");
        Write(Path.Combine(rustDir, "Cargo.toml"), "[package]\nname = \"calc\"\n");
        var lib = Write(Path.Combine(rustDir, "src", "lib.rs"), "#[cfg(test)]\nmod tests {\n    #[test]\n    fn adds() {}\n}\n");
        Write(Path.Combine(rustDir, "tests", "it.rs"), "#[test]\nfn integration() {}\n");
        var rust = TestProject.ForDirectory("rust", rustDir);
        var cargo = Write(Path.Combine(rustDir, "cargo.exe"), "");
        var rustChoice = TestRunnerDetector.Detect(rust, For("rust", s => s.RustArguments = "--release"), Tools(("cargo", cargo)));
        var rustTests = rust.Discover(TestFramework.Libtest);
        var rustPlan = TestRunner.PlanAsync(rust, rustChoice, TestScope.ForTests(rustTests), rustTests, settings, CancellationToken.None).Result;
        check(rustPlan.Commands.Select(c => c.Display).SequenceEqual(new[] { "cargo.exe test --no-fail-fast --color never --release --lib -- --exact tests::adds", "cargo.exe test --no-fail-fast --color never --release --test it -- --exact integration" }),
            "Rust tests run per target with exact filters: " + string.Join(" | ", rustPlan.Commands.Select(c => c.Display)));

        var gradleDir = Path.Combine(folder, "gradle");
        Write(Path.Combine(gradleDir, "settings.gradle.kts"), "include(\"app\")\n");
        Write(Path.Combine(gradleDir, "gradle", "wrapper", "gradle-wrapper.properties"), "distributionUrl=https\\://services.gradle.org/distributions/gradle-7.4-bin.zip\n");
        var gradlew = Write(Path.Combine(gradleDir, "gradlew.bat"), "@echo off\n");
        Write(Path.Combine(gradleDir, "app", "build.gradle.kts"), "tasks.test { useJUnitPlatform() }\n");
        var kt = Write(Path.Combine(gradleDir, "app", "src", "test", "kotlin", "CalcTest.kt"), "package calc\nclass CalcTest {\n    @Test fun adds() {}\n    @Test fun subs() {}\n}\n");
        var gradle = TestProject.ForFile(kt)!;
        var gradleChoice = TestRunnerDetector.Detect(gradle, For("kotlin"), Tools());
        var ktTests = gradle.Discover(TestFramework.JUnit5);
        var single = TestRunner.PlanAsync(gradle, gradleChoice, TestScope.ForTests(ktTests.Take(1)), ktTests, settings, CancellationToken.None).Result.Commands.Single();
        check(single.Display == "gradlew.bat --console=plain --no-daemon --continue :app:cleanTest :app:test --tests calc.CalcTest.adds" && single.ReportRoot != null,
            "Gradle 7.4: one test through --tests and cleanTest: " + single.Display);
        var file = TestRunner.PlanAsync(gradle, gradleChoice, TestScope.ForFiles(new[] { kt }, ktTests), ktTests, settings, CancellationToken.None).Result.Commands.Single();
        check(file.Display.EndsWith(":app:test --tests calc.CalcTest"), "Gradle: a file's tests by class filter: " + file.Display);
        check(TestRunner.GradleWrapperVersion(gradleDir) == new Version(7, 4), "Gradle wrapper version");

        var gtest = TestRunner.DirectCommand(@"C:\b\t.exe", TestFramework.GoogleTest, new[] { new TestCaseInfo("cpp", "t.cpp", 1, "MathTest", "Adds", "MathTest.Adds"), new TestCaseInfo("cpp", "t.cpp", 2, "MathTest", "Subs", "MathTest.Subs") }, Array.Empty<string>(), @"C:\p", @"C:\r.xml");
        check(gtest.Display == "t.exe --gtest_output=xml:C:\\r.xml --gtest_color=no --gtest_filter=MathTest.Adds:MathTest.Subs" && gtest.ReportFile == @"C:\r.xml" && gtest.Format == TestOutputFormat.JUnitXml, "GoogleTest program with filter and XML report: " + gtest.Display);
        var catch2 = TestRunner.DirectCommand(@"C:\b\t.exe", TestFramework.Catch2, new[] { new TestCaseInfo("cpp", "t.cpp", 1, "", "a, b", "a\\, b") }, Array.Empty<string>(), @"C:\p", @"C:\r.xml");
        check(catch2.Display == "t.exe --reporter junit --out C:\\r.xml \"a\\, b\"" || catch2.Display == "t.exe --reporter junit --out C:\\r.xml a\\,", "Catch2 program with escaped spec: " + catch2.Display);
        var cmocka = TestRunner.DirectCommand(@"C:\b\t.exe", TestFramework.CMocka, Array.Empty<TestCaseInfo>(), Array.Empty<string>(), @"C:\p", @"C:\r.xml");
        check(cmocka.Format == TestOutputFormat.CMockaText && cmocka.Start.EnvironmentVariables["CK_VERBOSITY"] == "verbose", "CMocka program reads text output");
    }

    // ------------------------------------------------------------------ end-to-end with stand-in runners

    /// <summary>Runs <see cref="TestRunner.RunAsync"/> against batch files that print recorded runner output: planning, process I/O, parsing and matching together.</summary>
    private static async Task FakeRunsAsync(string folder, Action<bool, string> check)
    {
        var settings = new TestSettings();
        // Rust: a stand-in cargo.cmd prints libtest output.
        var rustDir = Path.Combine(folder, "rust");
        Write(Path.Combine(rustDir, "Cargo.toml"), "[package]\nname = \"calc\"\n");
        Write(Path.Combine(rustDir, "src", "lib.rs"), "#[cfg(test)]\nmod tests {\n    #[test]\n    fn adds() {}\n    #[test]\n    fn subtracts() {}\n    #[test]\n    fn never_reported() {}\n}\n");
        Write(Path.Combine(rustDir, "out.txt"),
            "     Running unittests src\\lib.rs (target\\debug\\deps\\calc-1.exe)\r\ntest tests::adds ... ok\r\ntest tests::subtracts ... FAILED\r\n\r\nfailures:\r\n\r\n---- tests::subtracts stdout ----\r\n\r\nthread 'tests::subtracts' panicked at src\\lib.rs:6:9:\r\nboom\r\n\r\nfailures:\r\n    tests::subtracts\r\n\r\ntest result: FAILED. 1 passed; 1 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.00s\r\n");
        var cargo = Write(Path.Combine(rustDir, "fake", "cargo.cmd"), "@echo off\r\necho ARGS: %*\r\ntype \"%~dp0..\\out.txt\"\r\nexit /b 101\r\n");
        var rust = TestProject.ForDirectory("rust", rustDir);
        var choice = TestRunnerDetector.Detect(rust, For("rust"), Tools(("cargo", cargo)));
        var discovered = rust.Discover(TestFramework.Libtest);
        var log = new List<string>();
        var run = await TestRunner.RunAsync(rust, choice, TestScope.Project, discovered, settings, l => { lock (log) log.Add(l); }, CancellationToken.None);
        var byName = run.Results.ToDictionary(r => r.Test?.Name ?? r.Name);
        check(run.Problem == null && run.ExitCode == 101 && byName["adds"].Outcome == TestOutcome.Passed && byName["subtracts"].Outcome == TestOutcome.Failed && byName["subtracts"].Message == "boom"
            && byName["subtracts"].FailureLine == 6 && byName["never_reported"].Outcome == TestOutcome.None, "End-to-end Rust run with a stand-in cargo: " + run.Summary());
        check(log.Any(l => l.StartsWith("ARGS: ") && l.Contains("--no-fail-fast")) && log.Any(l => l.StartsWith("Runner: cargo test")), "The run logs the runner and its arguments");

        // Zig terminal runner prints failures only: unmentioned tests of the file passed when the totals add up.
        var zigDir = Path.Combine(folder, "zig");
        Write(Path.Combine(zigDir, "src", "main.zig"), "test \"one\" {}\ntest \"two\" {}\ntest \"three\" {}\n");
        Write(Path.Combine(zigDir, "out.txt"), "2/3 main.test.two...FAIL (TestUnexpectedResult)\r\n2 passed; 0 skipped; 1 failed.\r\n");
        var zig = Write(Path.Combine(zigDir, "fake", "zig.cmd"), "@echo off\r\ntype \"%~dp0..\\out.txt\"\r\nexit /b 1\r\n");
        var zigProject = TestProject.ForDirectory("zig", zigDir);
        var zigChoice = TestRunnerDetector.Detect(zigProject, For("zig"), Tools(("zig", zig)));
        var zigTests = zigProject.Discover(TestFramework.ZigStd);
        var zigRun = await TestRunner.RunAsync(zigProject, zigChoice, TestScope.ForFiles(new[] { Path.Combine(zigDir, "src", "main.zig") }, zigTests), zigTests, settings, _ => { }, CancellationToken.None);
        check(zigRun.Count(TestOutcome.Passed) == 2 && zigRun.Count(TestOutcome.Failed) == 1 && zigRun.Results.Single(r => r.Outcome == TestOutcome.Failed).Test?.Name == "two", "Zig failures-only output: the other tests passed: " + zigRun.Summary());

        // A runner that cannot start reports a problem instead of throwing.
        var missing = TestRunnerDetector.Detect(zigProject, For("zig"), Tools());
        var none = await TestRunner.RunAsync(zigProject, missing, TestScope.Project, zigTests, settings, _ => { }, CancellationToken.None);
        check(none.Problem != null && none.Problem.Contains("zig.exe was not found") && none.Results.Count == 0, "A missing runner is a message, not a crash: " + none.Problem);

        // Check program through CTest-less direct run, with a stand-in program printing Check's verbose log.
        var cDir = Path.Combine(folder, "c");
        Write(Path.Combine(cDir, "Makefile"), "LDLIBS=-lcheck\n");
        Write(Path.Combine(cDir, "tests", "check_money.c"), "#include <check.h>\nSTART_TEST(test_create) {} END_TEST\nSTART_TEST(test_neg) {} END_TEST\n");
        Write(Path.Combine(cDir, "out.txt"), "Running suite(s): Money\r\n50%: Checks: 2, Failures: 1, Errors: 0\r\ntests\\check_money.c:2:P:Core:test_create:0: Passed\r\ntests\\check_money.c:3:F:Core:test_neg:0: Assertion 'x' failed\r\n");
        Write(Path.Combine(cDir, "build", "check_money_tests.cmd"), "@echo off\r\nif not \"%CK_VERBOSITY%\"==\"verbose\" echo CK_VERBOSITY missing\r\ntype \"%~dp0..\\out.txt\"\r\nexit /b 1\r\n");
        var cProject = TestProject.ForDirectory("c", cDir);
        var cChoice = TestRunnerDetector.Detect(cProject, For("c", s => s.CRunnerPath = "build\\check_money_tests.cmd"), Tools());
        var cTests = cProject.Discover(cChoice.Framework);
        var cRun = await TestRunner.RunAsync(cProject, cChoice, TestScope.Project, cTests, settings, _ => { }, CancellationToken.None);
        check(cChoice.Kind == TestRunnerKind.Check && cRun.Count(TestOutcome.Passed) == 1 && cRun.Count(TestOutcome.Failed) == 1
            && cRun.Results.Single(r => r.Outcome == TestOutcome.Failed).FailureFile.EndsWith(@"tests\check_money.c", StringComparison.OrdinalIgnoreCase), "End-to-end Check program run: " + cRun.Summary());
    }
}
