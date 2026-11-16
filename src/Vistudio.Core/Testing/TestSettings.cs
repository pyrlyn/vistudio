using System;
using System.Linq;

namespace Vistudio.Core.Testing
{
    /// <summary>The test settings of one language, as <see cref="TestSettings.For"/> returns them.</summary>
    public sealed class LanguageTestSettings
    {
        internal LanguageTestSettings(string language, bool enabled, TestRunnerKind runner, string runnerPath, string arguments)
        {
            Language = language;
            Enabled = enabled;
            Runner = runner;
            RunnerPath = runnerPath.Trim().Trim('"');
            Arguments = arguments.Trim();
        }

        public string Language { get; }
        /// <summary>"Run Tests": off hides the language's test lenses, commands and Test Explorer entries.</summary>
        public bool Enabled { get; }
        /// <summary><see cref="TestRunnerKind.Auto"/> detects the runner from the project.</summary>
        public TestRunnerKind Runner { get; }
        /// <summary>
        /// The runner program (zig.exe, cargo.exe, dart.exe or flutter.bat, gradlew.bat, ctest.exe), or for C/C++
        /// test programs run directly the test executable(s), separated by ';'. Empty finds it.
        /// </summary>
        public string RunnerPath { get; }
        /// <summary>Extra runner arguments, added before the test filter.</summary>
        public string Arguments { get; }
    }

    /// <summary>
    /// Tools &gt; Options &gt; Vistudio &gt; Tests: per language "Run Tests", the test runner (Automatic or a fixed one) and
    /// its path. Saved to <c>%LOCALAPPDATA%\Vistudio\test-settings.xml</c> when the options dialog closes with OK; the
    /// out-of-process test adapter reads the same file.
    /// </summary>
    public sealed class TestSettings : StoredSettings<TestSettings>
    {
        public bool ZigRunTests { get; set; } = true;
        public TestRunnerKind ZigRunner { get; set; }
        public string ZigRunnerPath { get; set; } = "";
        public string ZigArguments { get; set; } = "";

        public bool RustRunTests { get; set; } = true;
        public TestRunnerKind RustRunner { get; set; }
        public string RustRunnerPath { get; set; } = "";
        public string RustArguments { get; set; } = "";

        public bool DartRunTests { get; set; } = true;
        public TestRunnerKind DartRunner { get; set; }
        public string DartRunnerPath { get; set; } = "";
        public string DartArguments { get; set; } = "";

        public bool KotlinRunTests { get; set; } = true;
        public TestRunnerKind KotlinRunner { get; set; }
        public string KotlinRunnerPath { get; set; } = "";
        public string KotlinArguments { get; set; } = "";

        public bool CRunTests { get; set; } = true;
        public TestRunnerKind CRunner { get; set; }
        public string CRunnerPath { get; set; } = "";
        public string CArguments { get; set; } = "";

        public bool CppRunTests { get; set; } = true;
        public TestRunnerKind CppRunner { get; set; }
        public string CppRunnerPath { get; set; } = "";
        public string CppArguments { get; set; } = "";

        /// <summary>C and C++: build the project (its Build command) before its tests run, so CTest never runs stale programs.</summary>
        public bool BuildNativeTestsFirst { get; set; } = true;
        /// <summary>"Run Test" / "Debug Test" lenses above test functions.</summary>
        public bool CodeLens { get; set; } = true;

        public TestSettings() : base("test-settings.xml", null) { }

        public LanguageTestSettings For(string language) => language switch
        {
            TestLanguages.Zig => new LanguageTestSettings(language, ZigRunTests, ZigRunner, ZigRunnerPath, ZigArguments),
            TestLanguages.Rust => new LanguageTestSettings(language, RustRunTests, RustRunner, RustRunnerPath, RustArguments),
            TestLanguages.Dart => new LanguageTestSettings(language, DartRunTests, DartRunner, DartRunnerPath, DartArguments),
            TestLanguages.Kotlin => new LanguageTestSettings(language, KotlinRunTests, KotlinRunner, KotlinRunnerPath, KotlinArguments),
            TestLanguages.C => new LanguageTestSettings(language, CRunTests, CRunner, CRunnerPath, CArguments),
            TestLanguages.Cpp => new LanguageTestSettings(language, CppRunTests, CppRunner, CppRunnerPath, CppArguments),
            _ => throw new ArgumentException("No test support for language '" + language + "'."),
        };

        /// <summary>Rejects a runner that belongs to another language and arguments that cannot be split.</summary>
        public override void Validate()
        {
            foreach (var language in TestLanguages.All)
            {
                var settings = For(language);
                if (!TestLanguages.Runners(language).Contains(settings.Runner))
                    throw new ArgumentException(TestLanguages.DisplayName(language) + " tests cannot use the " + TestLanguages.RunnerName(settings.Runner) + " runner.");
                Zig.ZigArguments.Split(settings.Arguments, TestLanguages.DisplayName(language) + " test arguments");
                if (settings.RunnerPath.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
                    throw new ArgumentException(TestLanguages.DisplayName(language) + " runner path is not a valid path.");
            }
        }
    }
}
