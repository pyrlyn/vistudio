using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vistudio.Core.Dart;
using Vistudio.Core.Languages;
using Vistudio.Core.Zig;

namespace Vistudio.Core.Testing
{
    /// <summary>The runner chosen for a project, why, and what is missing when it cannot run.</summary>
    public sealed class TestRunnerChoice
    {
        internal TestRunnerChoice(string language, TestRunnerKind kind, TestFramework framework, TestRunnerSource source, string reason)
        {
            Language = language;
            Kind = kind;
            Framework = framework;
            Source = source;
            Reason = reason;
        }

        public string Language { get; }
        public TestRunnerKind Kind { get; }
        public TestFramework Framework { get; }
        public TestRunnerSource Source { get; }
        /// <summary>Why this runner: the setting or project file that decided it.</summary>
        public string Reason { get; }
        /// <summary>The runner program (zig.exe, cargo.exe, dart.exe, flutter.bat, gradlew.bat, ctest.exe); null when not found.</summary>
        public string? Executable { get; internal set; }
        /// <summary>C/C++ test programs run directly (configured paths or found in the build folder); may be empty until built.</summary>
        public IReadOnlyList<string> TestPrograms { get; internal set; } = Array.Empty<string>();
        /// <summary>CMake build folder and configuration (CTest and direct test programs).</summary>
        public string BuildDirectory { get; internal set; } = "";
        public string Configuration { get; internal set; } = "Debug";
        /// <summary>Zig: build.zig declares a <c>test</c> step; <see cref="ZigTestFilterOption"/> when it also takes <c>-Dtest-filter</c>.</summary>
        public bool ZigHasTestStep { get; internal set; }
        public bool ZigTestFilterOption { get; internal set; }
        /// <summary>Rust: the project root's Cargo.toml is a workspace (tests need <c>-p</c>).</summary>
        public bool RustWorkspace { get; internal set; }
        /// <summary>Extra runner arguments from the settings.</summary>
        public IReadOnlyList<string> Arguments { get; internal set; } = Array.Empty<string>();
        /// <summary>Set when the tests cannot run: a message that says what to install or configure.</summary>
        public string? Problem { get; internal set; }

        public bool CanRun => Problem == null;

        /// <summary>One line for the options page, the output pane and Test Explorer traits.</summary>
        public string Description =>
            TestLanguages.RunnerName(Kind) + " (" + TestLanguages.FrameworkName(Framework) + "; " + Reason + ")" +
            (Executable == null ? "" : " - " + Executable) + (Problem == null ? "" : " - not available: " + Problem);
    }

    /// <summary>Finds programs: settings first, then the project's tool folders, the language's install folders and PATH.</summary>
    public sealed class TestToolLocator
    {
        private readonly Func<string, string?> find;

        public TestToolLocator(Func<string, string?> find) => this.find = find;

        /// <summary>PATH plus the project's tool folders and the usual install folders of each language.</summary>
        public static TestToolLocator ForProject(TestProject project)
        {
            var folders = new List<string>();
            if (project.LanguageProject != null)
            {
                try { folders.AddRange(project.LanguageProject.ToolFolders); }
                catch (Exception e) when (e is ArgumentException || e is IOException) { }
            }
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            folders.Add(Path.Combine(home, ".cargo", "bin"));
            var language = LanguageCatalog.ById(project.Language);
            if (language != null) folders.AddRange(LanguageProjectDefaults.InstallFolders(language));
            folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
            return new TestToolLocator(name => Search(name, folders));
        }

        public string? Find(string name) => find(name);

        /// <summary>The first <paramref name="name"/>(.exe/.cmd/.bat) in <paramref name="folders"/>.</summary>
        public static string? Search(string name, IEnumerable<string> folders)
        {
            var candidates = Path.HasExtension(name) ? new[] { name } : new[] { name + ".exe", name + ".cmd", name + ".bat" };
            foreach (var folder in folders)
            {
                var trimmed = folder?.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed)) continue;
                foreach (var candidate in candidates)
                {
                    try
                    {
                        var path = Path.Combine(trimmed, candidate);
                        if (File.Exists(path)) return Path.GetFullPath(path);
                    }
                    catch (ArgumentException) { }
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Chooses a project's test runner: the user's setting first (Tools &gt; Options &gt; Vistudio &gt; Tests), then
    /// the project's own configuration (build.zig, Cargo.toml and cargo-nextest, pubspec.yaml, the Gradle build,
    /// CMakeLists.txt, Makefile, conanfile, vcpkg.json and the sources' includes), then the language's default.
    /// </summary>
    public static class TestRunnerDetector
    {
        /// <summary>Also consult Tools &gt; Options &gt; Zig and Dart for the SDKs (off in unit tests, which pass their own tools).</summary>
        public static bool UseLanguageSettings { get; set; } = true;

        public static TestRunnerChoice Detect(TestProject project, LanguageTestSettings settings, TestToolLocator tools)
        {
            var choice = project.Language switch
            {
                TestLanguages.Zig => Zig(project, settings, tools),
                TestLanguages.Rust => Rust(project, settings, tools),
                TestLanguages.Dart => Dart(project, settings, tools),
                TestLanguages.Kotlin => Kotlin(project, settings, tools),
                _ => Native(project, settings, tools),
            };
            try { choice.Arguments = ZigArguments.Split(settings.Arguments, TestLanguages.DisplayName(project.Language) + " test arguments"); }
            catch (ArgumentException e) { choice.Problem ??= e.Message; }
            if (!settings.Enabled) choice.Problem = "Run Tests is turned off for " + TestLanguages.DisplayName(project.Language) + " in Tools > Options > Vistudio > Tests.";
            return choice;
        }

        private static string OptionsHint(string language) => "Tools > Options > Vistudio > Tests (" + TestLanguages.DisplayName(language) + ": Runner path)";

        /// <summary>A configured runner path: absolute, or relative to the project folder; null when not set.</summary>
        private static string? Configured(TestProject project, LanguageTestSettings settings) =>
            settings.RunnerPath.Length == 0 ? null : Path.GetFullPath(Path.Combine(project.Directory, Environment.ExpandEnvironmentVariables(settings.RunnerPath)));

        private static string? Read(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return null; }
        }

        // ---------------------------------------------------------------- Zig

        private static TestRunnerChoice Zig(TestProject project, LanguageTestSettings settings, TestToolLocator tools)
        {
            var build = Read(Path.Combine(project.Directory, "build.zig"));
            var hasStep = build != null && Regex.IsMatch(build, @"\.step\s*\(\s*""test""");
            var filterOption = build != null && Regex.IsMatch(build, @"""test-filter""");
            TestRunnerChoice choice;
            if (settings.Runner != TestRunnerKind.Auto) choice = new TestRunnerChoice(project.Language, settings.Runner, TestFramework.ZigStd, TestRunnerSource.UserSetting, "set in options");
            else if (hasStep) choice = new TestRunnerChoice(project.Language, TestRunnerKind.ZigBuildTest, TestFramework.ZigStd, TestRunnerSource.ProjectConfiguration, "build.zig declares a test step");
            else choice = new TestRunnerChoice(project.Language, TestRunnerKind.ZigTest, TestFramework.ZigStd, TestRunnerSource.Default, build == null ? "no build.zig" : "build.zig has no test step");
            choice.ZigHasTestStep = hasStep;
            choice.ZigTestFilterOption = filterOption;
            if (choice.Kind == TestRunnerKind.ZigBuildTest && build == null) choice.Problem = "zig build test needs a build.zig in " + project.Directory + ".";
            var configured = Configured(project, settings);
            string? zig = null;
            if (configured != null) zig = File.Exists(configured) ? configured : null;
            else
            {
                try { if (UseLanguageSettings) zig = ZigToolchain.FindExecutable(ZigSettings.Load()); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException) { }
                zig ??= tools.Find("zig");
            }
            choice.Executable = zig;
            if (zig == null)
                choice.Problem ??= configured != null ? "The configured Zig runner " + configured + " does not exist."
                    : "zig.exe was not found. Install Zig (ziglang.org or mise) and add it to PATH, or set its path in " + OptionsHint(project.Language) + " or Tools > Options > Zig.";
            return choice;
        }

        // ---------------------------------------------------------------- Rust

        private static TestRunnerChoice Rust(TestProject project, LanguageTestSettings settings, TestToolLocator tools)
        {
            var manifest = Read(Path.Combine(project.Directory, "Cargo.toml"));
            var configured = Configured(project, settings);
            var cargo = configured != null ? (File.Exists(configured) ? configured : null) : tools.Find("cargo");
            var nextest = tools.Find("cargo-nextest") ?? (cargo == null ? null : TestToolLocator.Search("cargo-nextest", new[] { Path.GetDirectoryName(cargo)! }));
            var nextestConfig = File.Exists(Path.Combine(project.Directory, ".config", "nextest.toml"));
            TestRunnerChoice choice;
            if (settings.Runner != TestRunnerKind.Auto) choice = new TestRunnerChoice(project.Language, settings.Runner, TestFramework.Libtest, TestRunnerSource.UserSetting, "set in options");
            else if (nextest != null && nextestConfig) choice = new TestRunnerChoice(project.Language, TestRunnerKind.CargoNextest, TestFramework.Libtest, TestRunnerSource.ProjectConfiguration, ".config/nextest.toml and cargo-nextest found");
            else if (nextest != null) choice = new TestRunnerChoice(project.Language, TestRunnerKind.CargoNextest, TestFramework.Libtest, TestRunnerSource.Default, "cargo-nextest is installed");
            else choice = new TestRunnerChoice(project.Language, TestRunnerKind.CargoTest, TestFramework.Libtest, manifest != null ? TestRunnerSource.ProjectConfiguration : TestRunnerSource.Default,
                manifest != null ? "Cargo.toml" + (nextestConfig ? "; .config/nextest.toml found but cargo-nextest is not installed" : "") : "default");
            choice.Executable = cargo;
            choice.RustWorkspace = manifest != null && Regex.IsMatch(manifest, @"^\s*\[workspace\]", RegexOptions.Multiline);
            if (manifest == null) choice.Problem = "No Cargo.toml in " + project.Directory + ": cargo test needs a Cargo package.";
            else if (cargo == null)
                choice.Problem = configured != null ? "The configured cargo " + configured + " does not exist."
                    : "cargo was not found. Install Rust with rustup (rustup.rs), or set cargo's path in " + OptionsHint(project.Language) + ".";
            else if (choice.Kind == TestRunnerKind.CargoNextest && nextest == null)
                choice.Problem = "cargo-nextest is not installed. Run 'cargo install cargo-nextest --locked' or choose cargo test in Tools > Options > Vistudio > Tests.";
            return choice;
        }

        // ---------------------------------------------------------------- Dart

        private static TestRunnerChoice Dart(TestProject project, LanguageTestSettings settings, TestToolLocator tools)
        {
            var pubspec = Path.Combine(project.Directory, "pubspec.yaml");
            var flutter = LanguageProjectDefaults.IsFlutter(project.Directory);
            TestRunnerChoice choice;
            if (settings.Runner != TestRunnerKind.Auto)
                choice = new TestRunnerChoice(project.Language, settings.Runner, settings.Runner == TestRunnerKind.FlutterTest ? TestFramework.FlutterTest : TestFramework.DartTest, TestRunnerSource.UserSetting, "set in options");
            else if (flutter) choice = new TestRunnerChoice(project.Language, TestRunnerKind.FlutterTest, TestFramework.FlutterTest, TestRunnerSource.ProjectConfiguration, "pubspec.yaml depends on the Flutter SDK");
            else choice = new TestRunnerChoice(project.Language, TestRunnerKind.DartTest, TestFramework.DartTest, File.Exists(pubspec) ? TestRunnerSource.ProjectConfiguration : TestRunnerSource.Default,
                File.Exists(pubspec) ? "pubspec.yaml without Flutter" : "default");
            if (!File.Exists(pubspec)) choice.Problem = "No pubspec.yaml in " + project.Directory + ": dart test needs a Dart package.";
            var wantFlutter = choice.Kind == TestRunnerKind.FlutterTest;
            var configured = Configured(project, settings);
            string? executable = null;
            if (configured != null)
            {
                // A file (dart.exe, flutter.bat) or an SDK folder.
                if (File.Exists(configured)) executable = configured;
                else if (System.IO.Directory.Exists(configured))
                {
                    var sdk = DartToolchain.Find(new DartSettings { FlutterSdkPath = wantFlutter ? configured : "", DartSdkPath = wantFlutter ? "" : configured }, null);
                    executable = wantFlutter ? sdk?.Flutter : sdk?.Dart;
                }
            }
            else
            {
                DartSdk? sdk = null;
                try { if (UseLanguageSettings) sdk = DartToolchain.Find(DartSettings.Load()); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException) { }
                executable = wantFlutter ? sdk?.Flutter ?? tools.Find("flutter") : sdk?.Dart ?? tools.Find("dart");
            }
            choice.Executable = executable;
            if (executable == null)
                choice.Problem ??= configured != null ? "The configured " + (wantFlutter ? "Flutter" : "Dart") + " runner " + configured + " does not exist."
                    : wantFlutter ? "flutter was not found. Install the Flutter SDK and set its folder in Tools > Options > Dart, or set the runner path in " + OptionsHint(project.Language) + "."
                    : "dart was not found. Install the Dart or Flutter SDK and set its folder in Tools > Options > Dart, or set the runner path in " + OptionsHint(project.Language) + ".";
            return choice;
        }

        // ---------------------------------------------------------------- Kotlin

        private static TestRunnerChoice Kotlin(TestProject project, LanguageTestSettings settings, TestToolLocator tools)
        {
            var root = project.GradleRoot;
            var scripts = new[] { "build.gradle.kts", "build.gradle" }.Select(n => Path.Combine(root, n)).Where(File.Exists).ToList();
            var text = string.Join("\n", GradleScripts(root).Select(Read).Where(t => t != null));
            var framework = Regex.IsMatch(text, @"junit-jupiter|useJUnitPlatform|kotlin\(\s*""test""\s*\)|kotlin-test-junit5|junit-bom") ? TestFramework.JUnit5
                : Regex.IsMatch(text, @"junit:junit|kotlin-test-junit\b|useJUnit\(\)") ? TestFramework.JUnit4 : TestFramework.JUnit5;
            var choice = settings.Runner != TestRunnerKind.Auto
                ? new TestRunnerChoice(project.Language, settings.Runner, framework, TestRunnerSource.UserSetting, "set in options")
                : text.Length != 0
                    ? new TestRunnerChoice(project.Language, TestRunnerKind.GradleTest, framework, TestRunnerSource.ProjectConfiguration, "Gradle build" + (framework == TestFramework.JUnit4 ? " uses JUnit 4" : " uses the JUnit Platform"))
                    : new TestRunnerChoice(project.Language, TestRunnerKind.GradleTest, framework, TestRunnerSource.Default, "default");
            var configured = Configured(project, settings);
            var wrapper = Path.Combine(root, "gradlew.bat");
            choice.Executable = configured != null ? (File.Exists(configured) ? configured : null) : File.Exists(wrapper) ? wrapper : tools.Find("gradle");
            if (text.Length == 0 && scripts.Count == 0) choice.Problem = "No Gradle build (build.gradle.kts or build.gradle) was found in " + root + ".";
            else if (choice.Executable == null)
                choice.Problem = configured != null ? "The configured Gradle runner " + configured + " does not exist."
                    : "Neither gradlew.bat in " + root + " nor gradle on PATH was found. Add the Gradle wrapper (gradle wrapper) or set the runner path in " + OptionsHint(project.Language) + ".";
            return choice;
        }

        private static IEnumerable<string> GradleScripts(string root)
        {
            var result = new List<string>();
            foreach (var name in new[] { "build.gradle.kts", "build.gradle", Path.Combine("gradle", "libs.versions.toml") })
                result.Add(Path.Combine(root, name));
            try
            {
                foreach (var child in System.IO.Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(child);
                    if (name.StartsWith(".", StringComparison.Ordinal) || name == "build" || name == "gradle") continue;
                    result.Add(Path.Combine(child, "build.gradle.kts"));
                    result.Add(Path.Combine(child, "build.gradle"));
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return result;
        }

        // ---------------------------------------------------------------- C and C++

        /// <summary>The build files whose text decides the C/C++ framework (CMake, Make, Meson, Conan, vcpkg), project folder and one level down.</summary>
        internal static string NativeBuildText(string directory)
        {
            var names = new[] { "CMakeLists.txt", "Makefile", "makefile", "GNUmakefile", "meson.build", "conanfile.txt", "conanfile.py", "vcpkg.json", "CMakePresets.json" };
            var texts = new List<string>();
            void Add(string folder)
            {
                foreach (var name in names) { var t = Read(Path.Combine(folder, name)); if (t != null) texts.Add(t); }
                var cmake = Path.Combine(folder, "cmake");
                if (System.IO.Directory.Exists(cmake))
                    try { foreach (var file in System.IO.Directory.EnumerateFiles(cmake, "*.cmake")) { var t = Read(file); if (t != null) texts.Add(t); } }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
            Add(directory);
            try
            {
                foreach (var child in System.IO.Directory.EnumerateDirectories(directory))
                {
                    var name = Path.GetFileName(child);
                    if (name.StartsWith(".", StringComparison.Ordinal) || name.Equals("build", StringComparison.OrdinalIgnoreCase) || name.Equals("out", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase) || name.Equals("third_party", StringComparison.OrdinalIgnoreCase) || name.Equals("external", StringComparison.OrdinalIgnoreCase)) continue;
                    Add(child);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return string.Join("\n", texts);
        }

        /// <summary>The framework the build files (then the sources' includes) name for <paramref name="language"/>.</summary>
        public static TestFramework DetectNativeFramework(string language, string buildText, string sourcesText)
        {
            if (language == TestLanguages.Cpp)
            {
                if (Regex.IsMatch(buildText, @"GTest::|find_package\s*\(\s*GTest|gtest_discover_tests|gtest_add_tests|\bgtest/|""gtest""|googletest|-lgtest\b", RegexOptions.IgnoreCase)) return TestFramework.GoogleTest;
                if (Regex.IsMatch(buildText, @"Catch2::|find_package\s*\(\s*Catch2|catch_discover_tests|\bcatch2/|""catch2""|-lCatch2", RegexOptions.IgnoreCase)) return TestFramework.Catch2;
                if (Regex.IsMatch(sourcesText, @"#\s*include\s*[<""]gtest/gtest\.h[>""]")) return TestFramework.GoogleTest;
                if (Regex.IsMatch(sourcesText, @"#\s*include\s*[<""](?:catch2/|catch\.hpp)")) return TestFramework.Catch2;
            }
            if (Regex.IsMatch(buildText, @"cmocka", RegexOptions.IgnoreCase)) return TestFramework.CMocka;
            if (Regex.IsMatch(buildText, @"find_package\s*\(\s*Check\b|Check::check|pkg_check_modules\s*\([^)]*\bcheck\b|-lcheck\b|\bcheck/\d|""check""|libcheck", RegexOptions.IgnoreCase)) return TestFramework.Check;
            if (Regex.IsMatch(sourcesText, @"#\s*include\s*[<""]cmocka\.h[>""]")) return TestFramework.CMocka;
            if (Regex.IsMatch(sourcesText, @"#\s*include\s*[<""]check\.h[>""]")) return TestFramework.Check;
            if (language == TestLanguages.C)
            {
                // A C project tested with C++ frameworks is unusual but possible (GoogleTest testing C code).
                if (Regex.IsMatch(buildText, @"GTest::|gtest_discover_tests", RegexOptions.IgnoreCase)) return TestFramework.GoogleTest;
            }
            return TestFramework.Unknown;
        }

        /// <summary>CMake registers tests with CTest (enable_testing, include(CTest), add_test, gtest/catch discovery).</summary>
        public static bool UsesCTest(string buildText) =>
            Regex.IsMatch(buildText, @"enable_testing\s*\(|include\s*\(\s*CTest\s*\)|add_test\s*\(|gtest_discover_tests|catch_discover_tests|gtest_add_tests", RegexOptions.IgnoreCase);

        private static TestRunnerChoice Native(TestProject project, LanguageTestSettings settings, TestToolLocator tools)
        {
            var buildText = NativeBuildText(project.Directory);
            var sources = new System.Text.StringBuilder();
            foreach (var file in project.CandidateFiles().Take(200))
            {
                var t = Read(file);
                if (t != null && t.IndexOf("#include", StringComparison.Ordinal) >= 0) sources.AppendLine(string.Join("\n", t.Split('\n').Where(l => l.TrimStart().StartsWith("#", StringComparison.Ordinal))));
            }
            var framework = DetectNativeFramework(project.Language, buildText, sources.ToString());
            var ctest = UsesCTest(buildText);
            var (buildDirectory, configuration) = CTestLocation(project);
            TestRunnerChoice choice;
            if (settings.Runner != TestRunnerKind.Auto)
            {
                var kindFramework = settings.Runner switch
                {
                    TestRunnerKind.Check => TestFramework.Check, TestRunnerKind.CMocka => TestFramework.CMocka,
                    TestRunnerKind.GoogleTest => TestFramework.GoogleTest, TestRunnerKind.Catch2 => TestFramework.Catch2, _ => framework,
                };
                choice = new TestRunnerChoice(project.Language, settings.Runner, kindFramework, TestRunnerSource.UserSetting, "set in options");
            }
            else if (ctest)
                choice = new TestRunnerChoice(project.Language, TestRunnerKind.CTest, framework, TestRunnerSource.ProjectConfiguration,
                    "CMakeLists.txt registers tests" + (framework == TestFramework.Unknown ? "" : "; " + TestLanguages.FrameworkName(framework) + " from the build files"));
            else if (framework != TestFramework.Unknown)
                choice = new TestRunnerChoice(project.Language, Direct(framework), framework, TestRunnerSource.ProjectConfiguration, TestLanguages.FrameworkName(framework) + " from the build files or includes");
            else
                choice = new TestRunnerChoice(project.Language, TestRunnerKind.CTest, framework, TestRunnerSource.Default, "default");
            choice.BuildDirectory = buildDirectory;
            choice.Configuration = configuration;
            var configured = settings.RunnerPath;
            if (choice.Kind == TestRunnerKind.CTest)
            {
                var path = configured.Length == 0 ? null : Path.GetFullPath(Path.Combine(project.Directory, Environment.ExpandEnvironmentVariables(configured)));
                choice.Executable = path != null ? (File.Exists(path) ? path : null) : tools.Find("ctest");
                if (!ctest && choice.Source != TestRunnerSource.UserSetting)
                    choice.Problem = "No tests are registered: CMakeLists.txt has no enable_testing()/add_test(), and no Check, CMocka" + (project.Language == TestLanguages.Cpp ? ", GoogleTest or Catch2" : "") +
                        " was found in the build files or includes. Add tests to CMakeLists.txt, or choose a runner and test program in Tools > Options > Vistudio > Tests.";
                else if (choice.Executable == null)
                    choice.Problem = path != null ? "The configured ctest " + path + " does not exist."
                        : "ctest was not found. Install CMake (it includes CTest) or the Visual Studio C++ CMake tools, or set ctest's path in " + OptionsHint(project.Language) + ".";
            }
            else
            {
                // Direct test programs: configured paths, else executables named like tests in the build folder.
                var programs = configured.Length != 0
                    ? configured.Split(';').Select(p => p.Trim().Trim('"')).Where(p => p.Length != 0).Select(p => Path.GetFullPath(Path.Combine(project.Directory, Environment.ExpandEnvironmentVariables(p)))).ToList()
                    : FindTestPrograms(project.Directory, buildDirectory);
                choice.TestPrograms = programs.Where(File.Exists).ToList();
                choice.Executable = choice.TestPrograms.FirstOrDefault();
                // Not built yet is fine when the run can build first (a configured CMake folder or a project Build command).
                var canBuild = File.Exists(Path.Combine(project.Directory, buildDirectory, "CMakeCache.txt")) || (project.LanguageProject?.Get("BuildCommand").Length ?? 0) != 0;
                if (choice.TestPrograms.Count == 0 && (configured.Length != 0 || !canBuild))
                    choice.Problem = configured.Length != 0 ? "The configured test program " + string.Join(", ", programs) + " does not exist. Build the project first."
                        : "No " + TestLanguages.FrameworkName(choice.Framework) + " test program was found under " + Path.Combine(project.Directory, buildDirectory) + ". Build the project first, or set the test program in " + OptionsHint(project.Language) + ".";
            }
            return choice;
        }

        private static TestRunnerKind Direct(TestFramework framework) => framework switch
        {
            TestFramework.Check => TestRunnerKind.Check,
            TestFramework.CMocka => TestRunnerKind.CMocka,
            TestFramework.GoogleTest => TestRunnerKind.GoogleTest,
            _ => TestRunnerKind.Catch2,
        };

        /// <summary>
        /// The CMake build folder and configuration CTest reads: from the project's Test command (<c>ctest --test-dir build
        /// -C Debug</c>) when it has one, else <c>build</c> and <c>Debug</c> (the project templates' layout).
        /// </summary>
        public static (string Directory, string Configuration) CTestLocation(TestProject project)
        {
            var command = project.LanguageProject?.Get("TestCommand") ?? "";
            return CTestLocation(command);
        }

        public static (string Directory, string Configuration) CTestLocation(string testCommand)
        {
            string directory = "build", configuration = "Debug";
            IReadOnlyList<string> parts;
            try { parts = ZigArguments.Split(testCommand.Split(new[] { "&&" }, StringSplitOptions.None).FirstOrDefault(c => c.TrimStart().StartsWith("ctest", StringComparison.OrdinalIgnoreCase)) ?? ""); }
            catch (ArgumentException) { return (directory, configuration); }
            for (var i = 1; i < parts.Count; i++)
            {
                var part = parts[i];
                if (part == "--test-dir" && i + 1 < parts.Count) directory = parts[++i];
                else if (part.StartsWith("--test-dir=", StringComparison.Ordinal)) directory = part.Substring(11);
                else if ((part == "-C" || part == "--build-config") && i + 1 < parts.Count) configuration = parts[++i];
            }
            return (directory, configuration);
        }

        /// <summary>Executables whose name says test (<c>*test*.exe</c>) under the build folder; newest first.</summary>
        public static List<string> FindTestPrograms(string projectDirectory, string buildDirectory)
        {
            var root = Path.Combine(projectDirectory, buildDirectory);
            var found = new List<string>();
            if (!System.IO.Directory.Exists(root)) return found;
            try
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (file.IndexOf("CMakeFiles", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf("_deps", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.IndexOf("test", StringComparison.OrdinalIgnoreCase) >= 0) found.Add(file);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return found.OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch (IOException) { return DateTime.MinValue; } }).ToList();
        }
    }
}
