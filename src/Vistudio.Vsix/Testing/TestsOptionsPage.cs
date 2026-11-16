using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using Vistudio.Core.Testing;

namespace Vistudio.Testing
{
    public enum ZigTestRunner { Automatic, ZigTest, ZigBuildTest }
    public enum RustTestRunner { Automatic, CargoTest, CargoNextest }
    public enum DartTestRunner { Automatic, DartTest, FlutterTest }
    public enum KotlinTestRunner { Automatic, GradleTest }
    public enum CTestRunner { Automatic, CTest, Check, CMocka }
    public enum CppTestRunner { Automatic, CTest, GoogleTest, Catch2 }

    /// <summary>
    /// Tools &gt; Options &gt; Vistudio &gt; Tests. Per language: Run Tests on/off, the runner (Automatic detects it from
    /// the project: build.zig, Cargo.toml, pubspec.yaml, the Gradle build, CMakeLists.txt...), the runner's path and
    /// extra arguments; "Detected runner" shows what Automatic picks for the open project. Saved to
    /// <see cref="TestSettings.FilePath"/> with OK; the Test Explorer adapter reads the same file.
    /// </summary>
    // The property grid reads the "Detected runner" properties on the UI thread; Detected returns nothing elsewhere.
#pragma warning disable VSTHRD010
    [ComVisible(true)]
    [Guid("fe9a9712-e04d-46ae-ad53-b64a83f2bff9")]
    public sealed class TestsOptionsPage : DialogPage
    {
        private TestSettings settings = TestSettings.LoadGlobal();

        private static TestRunnerKind Kind<T>(T value) where T : struct, Enum =>
            Convert.ToInt32(value) == 0 ? TestRunnerKind.Auto : (TestRunnerKind)Enum.Parse(typeof(TestRunnerKind), value.ToString());

        private static T Option<T>(TestRunnerKind kind) where T : struct, Enum =>
            kind != TestRunnerKind.Auto && Enum.TryParse<T>(kind.ToString(), out var value) ? value : default;

        private const string PathHelp = " Empty finds it (PATH, the project's tool folders, the language's own settings). Relative paths are under the project folder.";

        // Zig ---------------------------------------------------------------
        [Category("Zig"), DisplayName("Run Tests"), Description("Test lenses, Run Tests commands and Test Explorer entries for Zig test blocks.")]
        public bool ZigRunTests { get => settings.ZigRunTests; set => settings.ZigRunTests = value; }
        [Category("Zig"), DisplayName("Test runner"), Description("Automatic: zig build test when build.zig declares a test step, otherwise zig test per file.")]
        public ZigTestRunner ZigRunner { get => Option<ZigTestRunner>(settings.ZigRunner); set => settings.ZigRunner = Kind(value); }
        [Category("Zig"), DisplayName("Runner path"), Description("zig.exe." + PathHelp)]
        public string ZigRunnerPath { get => settings.ZigRunnerPath; set => settings.ZigRunnerPath = value ?? ""; }
        [Category("Zig"), DisplayName("Extra arguments"), Description("Added to zig test / zig build test, for example -lc.")]
        public string ZigArguments { get => settings.ZigArguments; set => settings.ZigArguments = value ?? ""; }
        [Category("Zig"), DisplayName("Detected runner"), Description("What the settings above choose for the first open Zig project."), ReadOnly(true)]
        public string ZigDetected => Detected(TestLanguages.Zig);

        // Rust --------------------------------------------------------------
        [Category("Rust"), DisplayName("Run Tests"), Description("Test lenses, Run Tests commands and Test Explorer entries for #[test] functions. With rust-analyzer running, a file's tests come from its runnables.")]
        public bool RustRunTests { get => settings.RustRunTests; set => settings.RustRunTests = value; }
        [Category("Rust"), DisplayName("Test runner"), Description("Automatic: cargo nextest when cargo-nextest is installed, otherwise cargo test.")]
        public RustTestRunner RustRunner { get => Option<RustTestRunner>(settings.RustRunner); set => settings.RustRunner = Kind(value); }
        [Category("Rust"), DisplayName("Runner path"), Description("cargo.exe." + PathHelp)]
        public string RustRunnerPath { get => settings.RustRunnerPath; set => settings.RustRunnerPath = value ?? ""; }
        [Category("Rust"), DisplayName("Extra arguments"), Description("Cargo arguments before the test filter, for example --release or --features x.")]
        public string RustArguments { get => settings.RustArguments; set => settings.RustArguments = value ?? ""; }
        [Category("Rust"), DisplayName("Detected runner"), Description("What the settings above choose for the first open Rust project."), ReadOnly(true)]
        public string RustDetected => Detected(TestLanguages.Rust);

        // Dart --------------------------------------------------------------
        [Category("Dart"), DisplayName("Run Tests"), Description("Test Explorer entries and Run Tests commands for Dart and Flutter tests (the Dart lenses have their own setting in Tools > Options > Dart).")]
        public bool DartRunTests { get => settings.DartRunTests; set => settings.DartRunTests = value; }
        [Category("Dart"), DisplayName("Test runner"), Description("Automatic: flutter test when pubspec.yaml depends on the Flutter SDK, otherwise dart test.")]
        public DartTestRunner DartRunner { get => Option<DartTestRunner>(settings.DartRunner); set => settings.DartRunner = Kind(value); }
        [Category("Dart"), DisplayName("Runner path"), Description("dart.exe, flutter.bat or an SDK folder." + PathHelp)]
        public string DartRunnerPath { get => settings.DartRunnerPath; set => settings.DartRunnerPath = value ?? ""; }
        [Category("Dart"), DisplayName("Extra arguments"), Description("Added to dart test / flutter test, for example --concurrency=1.")]
        public string DartArguments { get => settings.DartArguments; set => settings.DartArguments = value ?? ""; }
        [Category("Dart"), DisplayName("Detected runner"), Description("What the settings above choose for the first open Dart project."), ReadOnly(true)]
        public string DartDetected => Detected(TestLanguages.Dart);

        // Kotlin ------------------------------------------------------------
        [Category("Kotlin"), DisplayName("Run Tests"), Description("Test lenses, Run Tests commands and Test Explorer entries for JUnit tests in Kotlin and Java test sources.")]
        public bool KotlinRunTests { get => settings.KotlinRunTests; set => settings.KotlinRunTests = value; }
        [Category("Kotlin"), DisplayName("Test runner"), Description("Gradle's test task with --tests filters (JUnit 5 or JUnit 4 from the build).")]
        public KotlinTestRunner KotlinRunner { get => Option<KotlinTestRunner>(settings.KotlinRunner); set => settings.KotlinRunner = Kind(value); }
        [Category("Kotlin"), DisplayName("Runner path"), Description("gradlew.bat or gradle." + PathHelp)]
        public string KotlinRunnerPath { get => settings.KotlinRunnerPath; set => settings.KotlinRunnerPath = value ?? ""; }
        [Category("Kotlin"), DisplayName("Extra arguments"), Description("Gradle arguments, for example --offline or -PintegrationTests=true.")]
        public string KotlinArguments { get => settings.KotlinArguments; set => settings.KotlinArguments = value ?? ""; }
        [Category("Kotlin"), DisplayName("Detected runner"), Description("What the settings above choose for the first open Kotlin project."), ReadOnly(true)]
        public string KotlinDetected => Detected(TestLanguages.Kotlin);

        // C -----------------------------------------------------------------
        [Category("C"), DisplayName("Run Tests"), Description("Test lenses, Run Tests commands and Test Explorer entries for Check (START_TEST) and CMocka (cmocka_unit_test) tests.")]
        public bool CRunTests { get => settings.CRunTests; set => settings.CRunTests = value; }
        [Category("C"), DisplayName("Test runner"), Description("Automatic: CTest when CMakeLists.txt registers tests, otherwise the Check or CMocka test program found in the build files, conanfile or vcpkg.json.")]
        public CTestRunner CRunner { get => Option<CTestRunner>(settings.CRunner); set => settings.CRunner = Kind(value); }
        [Category("C"), DisplayName("Runner path"), Description("ctest.exe for CTest; for Check/CMocka the test program(s), separated by ';'." + PathHelp)]
        public string CRunnerPath { get => settings.CRunnerPath; set => settings.CRunnerPath = value ?? ""; }
        [Category("C"), DisplayName("Extra arguments"), Description("Added to ctest or the test program.")]
        public string CArguments { get => settings.CArguments; set => settings.CArguments = value ?? ""; }
        [Category("C"), DisplayName("Detected runner"), Description("What the settings above choose for the first open C project."), ReadOnly(true)]
        public string CDetected => Detected(TestLanguages.C);

        // C++ ---------------------------------------------------------------
        [Category("C++"), DisplayName("Run Tests"), Description("Test lenses, Run Tests commands and Test Explorer entries for GoogleTest (TEST, TEST_F, TEST_P) and Catch2 (TEST_CASE, SCENARIO) tests.")]
        public bool CppRunTests { get => settings.CppRunTests; set => settings.CppRunTests = value; }
        [Category("C++"), DisplayName("Test runner"), Description("Automatic: CTest when CMakeLists.txt registers tests, otherwise the GoogleTest or Catch2 program found through CMake, vcpkg or Conan.")]
        public CppTestRunner CppRunner { get => Option<CppTestRunner>(settings.CppRunner); set => settings.CppRunner = Kind(value); }
        [Category("C++"), DisplayName("Runner path"), Description("ctest.exe for CTest; for GoogleTest/Catch2 the test program(s), separated by ';'." + PathHelp)]
        public string CppRunnerPath { get => settings.CppRunnerPath; set => settings.CppRunnerPath = value ?? ""; }
        [Category("C++"), DisplayName("Extra arguments"), Description("Added to ctest or the test program.")]
        public string CppArguments { get => settings.CppArguments; set => settings.CppArguments = value ?? ""; }
        [Category("C++"), DisplayName("Detected runner"), Description("What the settings above choose for the first open C++ project."), ReadOnly(true)]
        public string CppDetected => Detected(TestLanguages.Cpp);

        // General -----------------------------------------------------------
        [Category("General"), DisplayName("Test lenses"), Description("Run Test and Debug Test above test functions (Zig, Rust, Kotlin, Java, C, C++). Reopen editors after changing.")]
        public bool CodeLens { get => settings.CodeLens; set => settings.CodeLens = value; }
        [Category("General"), DisplayName("Build C/C++ before tests"), Description("Run the project's Build command (or cmake --build on the build folder) before CTest or a test program, so tests never run stale programs.")]
        public bool BuildNativeTestsFirst { get => settings.BuildNativeTestsFirst; set => settings.BuildNativeTestsFirst = value; }

        /// <summary>The runner the current (unsaved) settings choose for the first open project of a language.</summary>
        private string Detected(string language)
        {
            if (!ThreadHelper.CheckAccess()) return "";
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var project = LanguageTestContainerDiscoverer.OpenProjectFiles()
                    .Select(file => { try { return TestProject.Load(file); } catch (Exception e) when (e is IOException || e is InvalidDataException || e is System.Xml.XmlException) { return null; } })
                    .FirstOrDefault(p => p != null && p.Language == language);
                if (project == null) return "No open " + TestLanguages.DisplayName(language) + " project.";
                var choice = TestRunnerDetector.Detect(project, settings.For(language), TestToolLocator.ForProject(project));
                return project.Name + ": " + choice.Description;
            }
            catch (Exception e) when (!(e is OutOfMemoryException)) { return "Cannot detect: " + e.Message; }
        }

        public override void LoadSettingsFromStorage() => settings = TestSettings.LoadGlobal();

        public override void SaveSettingsToStorage()
        {
            settings.Save();
            LanguageTestContainerDiscoverer.SettingsChanged();
        }

        public override void ResetSettings() => settings = new TestSettings();
    }
}
#pragma warning restore VSTHRD010
