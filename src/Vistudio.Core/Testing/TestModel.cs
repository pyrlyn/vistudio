using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Vistudio.Core.Testing
{
    /// <summary>
    /// The program that runs a language's tests. C and C++ distinguish CTest (the registered tests of a CMake build
    /// folder) from running a framework's test program directly (Check, CMocka, GoogleTest, Catch2).
    /// </summary>
    public enum TestRunnerKind
    {
        Auto,
        ZigTest,
        ZigBuildTest,
        CargoTest,
        CargoNextest,
        DartTest,
        FlutterTest,
        GradleTest,
        CTest,
        Check,
        CMocka,
        GoogleTest,
        Catch2,
    }

    /// <summary>The test framework the sources use; it decides how tests are found in sources and how output is read.</summary>
    public enum TestFramework
    {
        Unknown,
        ZigStd,
        Libtest,
        DartTest,
        FlutterTest,
        JUnit5,
        JUnit4,
        Check,
        CMocka,
        GoogleTest,
        Catch2,
    }

    /// <summary>Where the runner choice came from, in the order they are consulted.</summary>
    public enum TestRunnerSource { UserSetting, ProjectConfiguration, Default }

    /// <summary>The machine-readable form a runner reports results in.</summary>
    public enum TestOutputFormat
    {
        ZigText,
        Libtest,
        Nextest,
        DartJson,
        JUnitXml,
        CheckText,
        CMockaText,
        GoogleTestText,
        Catch2Text,
    }

    public enum TestOutcome { None, Passed, Failed, Skipped, NotFound }

    /// <summary>The languages with test support, by <see cref="Languages.LanguageInfo.Id"/>.</summary>
    public static class TestLanguages
    {
        public const string Zig = "zig", Rust = "rust", Dart = "dart", Kotlin = "kotlin", C = "c", Cpp = "cpp";
        public static IReadOnlyList<string> All { get; } = new[] { Zig, Rust, Dart, Kotlin, C, Cpp };

        public static string DisplayName(string language) => language switch
        {
            Zig => "Zig", Rust => "Rust", Dart => "Dart", Kotlin => "Kotlin", C => "C", Cpp => "C++", _ => language,
        };

        /// <summary>The runners a language accepts (Auto first), for the options page and validation.</summary>
        public static IReadOnlyList<TestRunnerKind> Runners(string language) => language switch
        {
            Zig => new[] { TestRunnerKind.Auto, TestRunnerKind.ZigTest, TestRunnerKind.ZigBuildTest },
            Rust => new[] { TestRunnerKind.Auto, TestRunnerKind.CargoTest, TestRunnerKind.CargoNextest },
            Dart => new[] { TestRunnerKind.Auto, TestRunnerKind.DartTest, TestRunnerKind.FlutterTest },
            Kotlin => new[] { TestRunnerKind.Auto, TestRunnerKind.GradleTest },
            C => new[] { TestRunnerKind.Auto, TestRunnerKind.CTest, TestRunnerKind.Check, TestRunnerKind.CMocka },
            Cpp => new[] { TestRunnerKind.Auto, TestRunnerKind.CTest, TestRunnerKind.GoogleTest, TestRunnerKind.Catch2 },
            _ => new[] { TestRunnerKind.Auto },
        };

        /// <summary>The language of a source file; null for files no test runner reads.</summary>
        public static string? ForFile(string path)
        {
            switch (Path.GetExtension(path ?? "").ToLowerInvariant())
            {
                case ".zig": return Zig;
                case ".rs": return Rust;
                case ".dart": return Dart;
                case ".kt": case ".java": return Kotlin;
                case ".c": return C;
                case ".cpp": case ".cc": case ".cxx": case ".c++": return Cpp;
                default: return null;
            }
        }

        public static string RunnerName(TestRunnerKind kind) => kind switch
        {
            TestRunnerKind.Auto => "Automatic",
            TestRunnerKind.ZigTest => "zig test",
            TestRunnerKind.ZigBuildTest => "zig build test",
            TestRunnerKind.CargoTest => "cargo test",
            TestRunnerKind.CargoNextest => "cargo nextest",
            TestRunnerKind.DartTest => "dart test",
            TestRunnerKind.FlutterTest => "flutter test",
            TestRunnerKind.GradleTest => "Gradle test (JUnit)",
            TestRunnerKind.CTest => "CTest",
            TestRunnerKind.Check => "Check test program",
            TestRunnerKind.CMocka => "CMocka test program",
            TestRunnerKind.GoogleTest => "GoogleTest program",
            TestRunnerKind.Catch2 => "Catch2 program",
            _ => kind.ToString(),
        };

        public static string FrameworkName(TestFramework framework) => framework switch
        {
            TestFramework.ZigStd => "Zig test blocks",
            TestFramework.Libtest => "Rust #[test]",
            TestFramework.DartTest => "package:test",
            TestFramework.FlutterTest => "flutter_test",
            TestFramework.JUnit5 => "JUnit 5",
            TestFramework.JUnit4 => "JUnit 4",
            TestFramework.Check => "Check",
            TestFramework.CMocka => "CMocka",
            TestFramework.GoogleTest => "GoogleTest",
            TestFramework.Catch2 => "Catch2",
            _ => "unknown framework",
        };
    }

    /// <summary>One test found in sources (or reported by a runner or a language server).</summary>
    public sealed class TestCaseInfo
    {
        public TestCaseInfo(string language, string file, int line, string suite, string name, string selector, string? target = null, string? displayName = null)
        {
            Language = language;
            File = file;
            Line = line;
            Suite = suite;
            Name = name;
            Selector = selector;
            Target = target;
            DisplayName = displayName ?? name;
        }

        public string Language { get; }
        /// <summary>Absolute source file; empty when only the runner knows the test.</summary>
        public string File { get; }
        /// <summary>1-based line of the declaration; 0 when unknown.</summary>
        public int Line { get; }
        /// <summary>Group of the test: Rust module path, Kotlin class, GoogleTest suite, Dart groups; may be empty.</summary>
        public string Suite { get; }
        public string Name { get; }
        public string DisplayName { get; }
        /// <summary>What the runner's filter takes to run exactly this test.</summary>
        public string Selector { get; }
        /// <summary>
        /// The build target holding the test when the runner needs it: Rust <c>lib</c>, <c>bin:x</c>, <c>test:x</c>;
        /// Kotlin the Gradle project path (<c>:app</c>).
        /// </summary>
        public string? Target { get; }
        public bool Ignored { get; set; }
        /// <summary>A parameterized test (GoogleTest TEST_P, typed tests): the runner reports one result per instance.</summary>
        public bool Parameterized { get; set; }

        /// <summary>Unique within its project: target, file and selector.</summary>
        public string Id => (Target == null ? "" : Target + "|") + Selector;

        public override string ToString() => Id + (File.Length == 0 ? "" : " (" + Path.GetFileName(File) + ":" + Line + ")");
    }

    /// <summary>One result reported by a runner.</summary>
    public sealed class TestResultInfo
    {
        public TestResultInfo(string name, TestOutcome outcome)
        {
            Name = name;
            Outcome = outcome;
        }

        /// <summary>The runner's name for the test (matched against <see cref="TestCaseInfo"/> by the runner's rules).</summary>
        public string Name { get; set; }
        /// <summary>Suite or class the runner reported, when it reports one separately.</summary>
        public string Suite { get; set; } = "";
        /// <summary>Rust: the source of the test binary (<c>src\lib.rs</c>, <c>tests\it.rs</c>); empty when unknown.</summary>
        public string Binary { get; set; } = "";
        public TestOutcome Outcome { get; set; }
        public TimeSpan Duration { get; set; }
        public string Message { get; set; } = "";
        public string StackTrace { get; set; } = "";
        public List<string> Output { get; } = new List<string>();
        /// <summary>Absolute file and 1-based line of the failure, when the output names one.</summary>
        public string FailureFile { get; set; } = "";
        public int FailureLine { get; set; }
        /// <summary>The discovered test this result belongs to; null for tests discovery did not list.</summary>
        public TestCaseInfo? Test { get; set; }

        public override string ToString() => Outcome + " " + (Suite.Length == 0 ? "" : Suite + "::") + Name;
    }

    /// <summary>What to run: the whole project, the tests of some files, or some tests.</summary>
    public sealed class TestScope
    {
        private TestScope(IReadOnlyList<string> files, IReadOnlyList<TestCaseInfo> tests)
        {
            Files = files;
            Tests = tests;
        }

        public static TestScope Project { get; } = new TestScope(Array.Empty<string>(), Array.Empty<TestCaseInfo>());
        public static TestScope ForFiles(IEnumerable<string> files, IEnumerable<TestCaseInfo> tests) => new TestScope(files.ToList(), tests.ToList());
        public static TestScope ForTests(IEnumerable<TestCaseInfo> tests) => new TestScope(Array.Empty<string>(), tests.ToList());

        /// <summary>Files whose tests run (with the tests found in them in <see cref="Tests"/>).</summary>
        public IReadOnlyList<string> Files { get; }
        public IReadOnlyList<TestCaseInfo> Tests { get; }
        public bool IsProject => Files.Count == 0 && Tests.Count == 0;
        public bool IsFiles => Files.Count != 0;
    }
}
