using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vistudio.Core.Dart;
using Vistudio.Core.Zig;

namespace Vistudio.Core.Testing
{
    /// <summary>One runner invocation and where its results come from.</summary>
    public sealed class TestCommand
    {
        public TestCommand(ProcessStartInfo start, TestOutputFormat format, string display)
        {
            Start = start;
            Format = format;
            Display = display;
        }

        public ProcessStartInfo Start { get; }
        public TestOutputFormat Format { get; }
        /// <summary>The command line as shown in the output pane.</summary>
        public string Display { get; }
        /// <summary>A JUnit XML file the command writes (GoogleTest, Catch2, CTest); deleted before the run.</summary>
        public string? ReportFile { get; set; }
        /// <summary>Gradle: the root under which <c>build\test-results\**\TEST-*.xml</c> files newer than the run are read.</summary>
        public string? ReportRoot { get; set; }
        /// <summary>The tests this command was asked to run (for runners that only report failures).</summary>
        public IReadOnlyList<TestCaseInfo> Expected { get; set; } = Array.Empty<TestCaseInfo>();
        /// <summary>CTest: the framework whose console output each registered test prints (results inside one CTest test).</summary>
        public TestFramework InnerFramework { get; set; }
    }

    /// <summary>Everything a test run executes: build steps first, then the runner commands.</summary>
    public sealed class TestPlan
    {
        public List<(ProcessStartInfo Start, string Display)> Builds { get; } = new List<(ProcessStartInfo, string)>();
        public List<TestCommand> Commands { get; } = new List<TestCommand>();
        /// <summary>Remarks for the output pane: fallbacks taken, filters a runner cannot apply.</summary>
        public List<string> Notes { get; } = new List<string>();
        /// <summary>Commands known only after the builds ran (C/C++ test programs the build produces).</summary>
        public Func<IReadOnlyList<TestCommand>>? AfterBuild { get; set; }
    }

    /// <summary>The outcome of a run: matched results, results of tests discovery did not list, and what went wrong.</summary>
    public sealed class TestRunResult
    {
        public List<TestResultInfo> Results { get; } = new List<TestResultInfo>();
        public List<string> Errors { get; } = new List<string>();
        public int ExitCode { get; set; }
        public TimeSpan Elapsed { get; set; }
        /// <summary>The run did not start (runner missing, build failed); the message says why.</summary>
        public string? Problem { get; set; }
        public bool Canceled { get; set; }

        public int Count(TestOutcome outcome) => Results.Count(r => r.Outcome == outcome);

        public string Summary()
        {
            if (Problem != null) return Problem;
            var builder = new StringBuilder();
            builder.Append(Count(TestOutcome.Passed)).Append(" passed, ").Append(Count(TestOutcome.Failed)).Append(" failed");
            if (Count(TestOutcome.Skipped) != 0) builder.Append(", ").Append(Count(TestOutcome.Skipped)).Append(" skipped");
            var none = Count(TestOutcome.None) + Count(TestOutcome.NotFound);
            if (none != 0) builder.Append(", ").Append(none).Append(" without result");
            if (Errors.Count != 0) builder.Append(", ").Append(Errors.Count).Append(" error").Append(Errors.Count == 1 ? "" : "s");
            return builder.Append(" in ").Append(Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(" s").ToString();
        }
    }

    /// <summary>
    /// Plans and runs a project's tests with its chosen runner, reads the results in the runner's format and matches
    /// them to the discovered tests. Shared by the Test Explorer adapter (out of process) and the editor commands.
    /// </summary>
    public static class TestRunner
    {
        /// <summary>Runs <paramref name="scope"/>; never throws for a missing runner or a failed build (see <see cref="TestRunResult.Problem"/>).</summary>
        /// <param name="discovered">The project's known tests: matched against results and used to fill in tests the runner did not mention.</param>
        public static async Task<TestRunResult> RunAsync(TestProject project, TestRunnerChoice choice, TestScope scope, IReadOnlyList<TestCaseInfo> discovered,
            TestSettings settings, Action<string> log, CancellationToken token)
        {
            var result = new TestRunResult();
            var watch = Stopwatch.StartNew();
            if (!choice.CanRun)
            {
                result.Problem = TestLanguages.DisplayName(project.Language) + " tests cannot run: " + choice.Problem;
                return result;
            }
            TestPlan plan;
            try { plan = await PlanAsync(project, choice, scope, discovered, settings, token).ConfigureAwait(false); }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is InvalidOperationException || e is UnauthorizedAccessException)
            {
                result.Problem = TestLanguages.DisplayName(project.Language) + " tests cannot run: " + e.Message;
                return result;
            }
            log("Runner: " + choice.Description);
            foreach (var note in plan.Notes) log(note);
            try
            {
                foreach (var (start, display) in plan.Builds)
                {
                    log("> " + display);
                    var code = await OwnedProcess.RunAsync(start, log, log, token).ConfigureAwait(false);
                    if (code != 0)
                    {
                        result.Problem = "The build before the tests failed (exit code " + code + "); see the output above.";
                        result.ExitCode = code;
                        return result;
                    }
                }
                if (plan.AfterBuild != null)
                {
                    plan.Commands.AddRange(plan.AfterBuild());
                    if (plan.Commands.Count == 0)
                    {
                        result.Problem = "No " + TestLanguages.FrameworkName(choice.Framework) + " test program was found under " + Path.Combine(project.Directory, choice.BuildDirectory) +
                            " after building. Check that the build produces it, or set the test program in Tools > Options > Vistudio > Tests.";
                        return result;
                    }
                }
                var parse = new TestOutputParse();
                var expectedRan = new List<(TestOutputParse Parse, IReadOnlyList<TestCaseInfo> Expected, int Exit)>();
                foreach (var command in plan.Commands)
                {
                    if (command.ReportFile != null) TryDelete(command.ReportFile);
                    log("> " + command.Display);
                    var lines = new List<string>();
                    var started = DateTime.UtcNow.AddSeconds(-2);
                    Action<string> collect = line =>
                    {
                        lock (lines) lines.Add(line);
                        if (command.Format != TestOutputFormat.DartJson) log(line);
                    };
                    int exit;
                    try { exit = await OwnedProcess.RunAsync(command.Start, collect, collect, token).ConfigureAwait(false); }
                    catch (System.ComponentModel.Win32Exception e)
                    {
                        result.Problem = "Cannot start " + command.Start.FileName + ": " + e.Message;
                        return result;
                    }
                    result.ExitCode = result.ExitCode != 0 ? result.ExitCode : exit;
                    var own = ParseCommand(command, lines, project, started);
                    if (command.Format == TestOutputFormat.DartJson)
                        foreach (var r in own.Results) log((r.Outcome == TestOutcome.Passed ? "PASS  " : r.Outcome == TestOutcome.Skipped ? "SKIP  " : "FAIL  ") + r.Name + (r.Message.Length == 0 ? "" : ": " + r.Message.Split('\n')[0]));
                    expectedRan.Add((own, command.Expected, exit));
                    parse.Add(own);
                }
                result.Errors.AddRange(parse.Errors);
                Match(project, choice, scope, discovered, expectedRan, result);
            }
            catch (OperationCanceledException)
            {
                result.Canceled = true;
                result.Problem = "The test run was canceled.";
            }
            finally { result.Elapsed = watch.Elapsed; }
            return result;
        }

        // ---------------------------------------------------------------- planning

        public static async Task<TestPlan> PlanAsync(TestProject project, TestRunnerChoice choice, TestScope scope, IReadOnlyList<TestCaseInfo> discovered,
            TestSettings settings, CancellationToken token)
        {
            var plan = new TestPlan();
            // C/C++ test programs run directly may not exist before the build step; every other runner is a program found up front.
            var direct = choice.Kind == TestRunnerKind.Check || choice.Kind == TestRunnerKind.CMocka || choice.Kind == TestRunnerKind.GoogleTest || choice.Kind == TestRunnerKind.Catch2;
            var exe = choice.Executable ?? (direct ? "" : throw new InvalidOperationException("No runner program was found."));
            var extra = choice.Arguments;
            switch (choice.Kind)
            {
                case TestRunnerKind.ZigTest:
                case TestRunnerKind.ZigBuildTest:
                    PlanZig(project, choice, scope, discovered, exe, extra, plan);
                    break;
                case TestRunnerKind.CargoTest:
                case TestRunnerKind.CargoNextest:
                    PlanRust(project, choice, scope, exe, extra, plan);
                    break;
                case TestRunnerKind.DartTest:
                case TestRunnerKind.FlutterTest:
                    PlanDart(project, choice, scope, exe, extra, plan);
                    break;
                case TestRunnerKind.GradleTest:
                    PlanGradle(project, scope, discovered, exe, extra, plan);
                    break;
                default:
                    await PlanNativeAsync(project, choice, scope, discovered, settings, extra, plan, token).ConfigureAwait(false);
                    break;
            }
            return plan;
        }

        private static ProcessStartInfo Start(string exe, IEnumerable<string> arguments, string directory)
        {
            var list = arguments.ToList();
            var extension = Path.GetExtension(exe);
            if (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
                return ProcessCommands.CreateRedirected(Path.Combine(Environment.SystemDirectory, "cmd.exe"), DartArguments.BatchCommandLine(exe, list), directory);
            return ProcessCommands.CreateRedirected(exe, ZigArguments.Join(list), directory);
        }

        private static string Display(string exe, IEnumerable<string> arguments) => Path.GetFileName(exe) + " " + ZigArguments.Join(arguments);

        private static TestCommand Command(string exe, List<string> arguments, string directory, TestOutputFormat format, IReadOnlyList<TestCaseInfo>? expected = null)
        {
            var start = Start(exe, arguments, directory);
            start.EnvironmentVariables["NO_COLOR"] = "1";
            start.EnvironmentVariables.Remove("CLICOLOR_FORCE");
            return new TestCommand(start, format, Display(exe, arguments)) { Expected = expected ?? Array.Empty<TestCaseInfo>() };
        }

        private static IEnumerable<IGrouping<string, TestCaseInfo>> ByFile(IEnumerable<TestCaseInfo> tests) =>
            tests.Where(t => t.File.Length != 0).GroupBy(t => t.File, StringComparer.OrdinalIgnoreCase);

        // Zig ------------------------------------------------------------

        private static readonly Regex ZigImport = new Regex(@"@import\s*\(\s*""(?<name>[^""]+)""\s*\)", RegexOptions.CultureInvariant);

        /// <summary>A Zig file that imports only std, builtin and relative .zig/.zon files compiles on its own with <c>zig test</c>.</summary>
        public static bool ZigFileStandsAlone(string text) =>
            ZigImport.Matches(text).Cast<Match>().Select(m => m.Groups["name"].Value)
                .All(n => n == "std" || n == "builtin" || n == "root" || n.EndsWith(".zig", StringComparison.Ordinal) || n.EndsWith(".zon", StringComparison.Ordinal));

        private static void PlanZig(TestProject project, TestRunnerChoice choice, TestScope scope, IReadOnlyList<TestCaseInfo> discovered, string exe, IReadOnlyList<string> extra, TestPlan plan)
        {
            var build = choice.Kind == TestRunnerKind.ZigBuildTest;
            if (scope.IsProject && build)
            {
                var args = new List<string> { "build", "test", "--summary", "all" };
                args.AddRange(extra);
                plan.Commands.Add(Command(exe, args, project.Directory, TestOutputFormat.ZigText, discovered));
                return;
            }
            var files = scope.IsProject ? ByFile(discovered).Select(g => (g.Key, (IReadOnlyList<TestCaseInfo>)g.ToList(), false)).ToList()
                : scope.IsFiles ? scope.Files.Select(f => (f, (IReadOnlyList<TestCaseInfo>)scope.Tests.Where(t => string.Equals(t.File, f, StringComparison.OrdinalIgnoreCase)).ToList(), false)).ToList()
                : ByFile(scope.Tests).Select(g => (g.Key, (IReadOnlyList<TestCaseInfo>)g.ToList(), true)).ToList();
            var wholeBuild = false;
            foreach (var (file, tests, filtered) in files)
            {
                string text;
                try { text = File.ReadAllText(file); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { text = ""; }
                if (build && !ZigFileStandsAlone(text))
                {
                    if (filtered && tests.Count == 1 && choice.ZigTestFilterOption)
                    {
                        var args = new List<string> { "build", "test", "--summary", "all", "-Dtest-filter=" + tests[0].Selector };
                        args.AddRange(extra);
                        plan.Commands.Add(Command(exe, args, project.Directory, TestOutputFormat.ZigText, tests));
                    }
                    else wholeBuild = true;
                    continue;
                }
                var arguments = new List<string> { "test", project.Relative(file) };
                arguments.AddRange(extra);
                if (filtered) foreach (var test in tests) { arguments.Add("--test-filter"); arguments.Add(test.Selector); }
                plan.Commands.Add(Command(exe, arguments, project.Directory, TestOutputFormat.ZigText, tests));
            }
            if (wholeBuild)
            {
                plan.Notes.Add("Some files import build.zig modules, so zig build test runs every test; only the requested tests are reported.");
                var args = new List<string> { "build", "test", "--summary", "all" };
                args.AddRange(extra);
                plan.Commands.Add(Command(exe, args, project.Directory, TestOutputFormat.ZigText, scope.Tests));
            }
            if (plan.Commands.Count == 0) throw new InvalidOperationException("No Zig tests were found to run.");
        }

        // Rust -----------------------------------------------------------

        /// <summary>Cargo flags selecting a target (<c>pkg@lib</c> -> <c>-p pkg --lib</c>).</summary>
        public static List<string> CargoTargetFlags(string? target, bool withPackage)
        {
            var flags = new List<string>();
            if (string.IsNullOrEmpty(target)) return flags;
            var at = target!.IndexOf('@');
            var package = at < 0 ? "" : target.Substring(0, at);
            var kind = at < 0 ? target : target.Substring(at + 1);
            if (withPackage && package.Length != 0) { flags.Add("-p"); flags.Add(package); }
            if (kind == "lib") flags.Add("--lib");
            else if (kind.StartsWith("bin:", StringComparison.Ordinal)) { flags.Add("--bin"); flags.Add(kind.Substring(4)); }
            else if (kind.StartsWith("test:", StringComparison.Ordinal)) { flags.Add("--test"); flags.Add(kind.Substring(5)); }
            return flags;
        }

        private static void PlanRust(TestProject project, TestRunnerChoice choice, TestScope scope, string exe, IReadOnlyList<string> extra, TestPlan plan)
        {
            var nextest = choice.Kind == TestRunnerKind.CargoNextest;
            var format = nextest ? TestOutputFormat.Nextest : TestOutputFormat.Libtest;
            List<string> Base()
            {
                var args = nextest
                    ? new List<string> { "nextest", "run", "--no-fail-fast", "--status-level", "all", "--final-status-level", "none", "--hide-progress-bar", "--color", "never", "--failure-output", "immediate", "--success-output", "never" }
                    : new List<string> { "test", "--no-fail-fast", "--color", "never" };
                args.AddRange(extra);
                return args;
            }
            if (scope.IsProject)
            {
                var args = Base();
                if (choice.RustWorkspace) args.Add("--workspace");
                plan.Commands.Add(Command(exe, args, project.Directory, format));
                return;
            }
            var withPackage = choice.RustWorkspace || TestProject.RustCrate(Path.Combine(project.Directory, "Cargo.toml")) == null;
            foreach (var group in scope.Tests.GroupBy(t => t.Target ?? ""))
            {
                var args = Base();
                args.AddRange(CargoTargetFlags(group.Key, withPackage || !IsProjectPackage(project, group.Key)));
                args.Add("--");
                var tests = group.ToList();
                if (tests.All(t => !t.Parameterized)) args.Add("--exact");
                args.AddRange(tests.Select(t => t.Selector).Distinct());
                plan.Commands.Add(Command(exe, args, project.Directory, format, tests));
            }
            if (plan.Commands.Count == 0) throw new InvalidOperationException("No Rust tests were found to run.");
        }

        private static bool IsProjectPackage(TestProject project, string target)
        {
            var at = target.IndexOf('@');
            if (at < 0) return true;
            var root = TestProject.CargoPackageName(SafeRead(Path.Combine(project.Directory, "Cargo.toml")));
            return root == target.Substring(0, at);
        }

        // Dart -----------------------------------------------------------

        private static void PlanDart(TestProject project, TestRunnerChoice choice, TestScope scope, string exe, IReadOnlyList<string> extra, TestPlan plan)
        {
            var flutter = choice.Kind == TestRunnerKind.FlutterTest;
            List<string> Base()
            {
                var args = new List<string> { "test" };
                args.AddRange(flutter ? new[] { "--machine" } : new[] { "--reporter", "json" });
                args.AddRange(extra);
                return args;
            }
            TestCommand Dart(List<string> args, IReadOnlyList<TestCaseInfo>? expected)
            {
                var command = Command(exe, args, project.Directory, TestOutputFormat.DartJson, expected);
                command.Start.EnvironmentVariables["PUB_ENVIRONMENT"] = DartCommandFactory.ClientId;
                return command;
            }
            if (scope.IsProject) { plan.Commands.Add(Dart(Base(), null)); return; }
            if (scope.IsFiles)
            {
                var args = Base();
                args.AddRange(scope.Files.Select(project.Relative));
                plan.Commands.Add(Dart(args, scope.Tests));
                return;
            }
            foreach (var file in ByFile(scope.Tests))
            {
                var args = Base();
                foreach (var test in file) { args.Add("--plain-name"); args.Add(test.Selector); }
                args.Add(project.Relative(file.Key));
                plan.Commands.Add(Dart(args, file.ToList()));
            }
        }

        // Kotlin / Gradle --------------------------------------------------

        /// <summary>The Gradle test task of a test source file's source set: <c>test</c>, <c>jvmTest</c> (also for commonTest), <c>integrationTest</c>.</summary>
        public static string GradleTestTask(string file)
        {
            var parts = file.Replace('/', '\\').Split('\\');
            for (var i = 0; i + 1 < parts.Length; i++)
            {
                if (!string.Equals(parts[i], "src", StringComparison.OrdinalIgnoreCase)) continue;
                var set = parts[i + 1];
                if (set == "test") return "test";
                if (set == "commonTest") return "jvmTest";
                if (set == "androidUnitTest" || set == "testDebug") return "testDebugUnitTest";
                if (set.EndsWith("Test", StringComparison.Ordinal)) return set;
            }
            return "test";
        }

        /// <summary>Gradle 7.6 added the built-in <c>--rerun</c> task option; older wrappers rerun through the clean task.</summary>
        public static Version? GradleWrapperVersion(string root)
        {
            var text = SafeRead(Path.Combine(root, "gradle", "wrapper", "gradle-wrapper.properties"));
            var match = Regex.Match(text, @"gradle-(?<v>\d+\.\d+(?:\.\d+)?)");
            return match.Success && Version.TryParse(match.Groups["v"].Value, out var version) ? version : null;
        }

        private static void PlanGradle(TestProject project, TestScope scope, IReadOnlyList<TestCaseInfo> discovered, string exe, IReadOnlyList<string> extra, TestPlan plan)
        {
            var root = project.GradleRoot;
            var version = GradleWrapperVersion(root);
            var rerun = version == null || version >= new Version(7, 6);
            var args = new List<string> { "--console=plain", "--no-daemon", "--continue" };
            if (scope.IsProject)
            {
                var tasks = discovered.Select(t => (Path: t.Target ?? ":", Task: GradleTestTask(t.File))).Distinct().ToList();
                if (tasks.Count == 0) tasks.Add((":", "test"));
                foreach (var task in tasks.Select(t => t.Task).Distinct())
                {
                    if (!rerun) args.Add("clean" + char.ToUpperInvariant(task[0]) + task.Substring(1));
                    args.Add(task);
                }
                if (rerun) args.Add("--rerun");
            }
            else
            {
                var tests = scope.Tests;
                foreach (var group in tests.GroupBy(t => (Path: t.Target ?? ":", Task: GradleTestTask(t.File))))
                {
                    var path = group.Key.Path == ":" ? ":" : group.Key.Path + ":";
                    if (!rerun) args.Add(path + "clean" + char.ToUpperInvariant(group.Key.Task[0]) + group.Key.Task.Substring(1));
                    args.Add(path + group.Key.Task);
                    var filters = scope.IsFiles
                        ? group.Select(t => t.Selector.Substring(0, t.Selector.LastIndexOf('.'))).Distinct()
                        : group.Select(t => t.Selector).Distinct();
                    foreach (var filter in filters) { args.Add("--tests"); args.Add(filter); }
                    if (rerun) args.Add("--rerun");
                }
            }
            args.AddRange(extra);
            var command = Command(exe, args, root, TestOutputFormat.JUnitXml, scope.IsProject ? discovered : scope.Tests);
            command.ReportRoot = root;
            var javaHome = project.KotlinProject?.JdkHome;
            if (!string.IsNullOrWhiteSpace(javaHome) && File.Exists(Path.Combine(javaHome, "bin", "java.exe"))) command.Start.EnvironmentVariables["JAVA_HOME"] = javaHome;
            plan.Commands.Add(command);
        }

        // C and C++ --------------------------------------------------------

        /// <summary>A test CTest knows: its name and the command it runs (<c>ctest --show-only=json-v1</c>).</summary>
        public sealed class CTestEntry
        {
            public CTestEntry(string name, IReadOnlyList<string> command) { Name = name; Command = command; }
            public string Name { get; }
            public IReadOnlyList<string> Command { get; }
        }

        /// <summary>Reads <c>ctest --show-only=json-v1</c> output.</summary>
        public static IReadOnlyList<CTestEntry> ParseCTestJson(string json)
        {
            var result = new List<CTestEntry>();
            JObject root;
            try { root = JObject.Parse(json); }
            catch (Newtonsoft.Json.JsonException) { return result; }
            foreach (var test in root["tests"] as JArray ?? new JArray())
            {
                var name = (string?)test["name"];
                if (string.IsNullOrEmpty(name)) continue;
                var command = (test["command"] as JArray)?.Select(c => (string?)c ?? "").ToList() ?? new List<string>();
                result.Add(new CTestEntry(name!, command));
            }
            return result;
        }

        public static async Task<IReadOnlyList<CTestEntry>> ListCTestAsync(string ctest, string buildDirectory, string configuration, CancellationToken token)
        {
            if (!Directory.Exists(buildDirectory)) return Array.Empty<CTestEntry>();
            var start = ProcessCommands.CreateRedirected(ctest, ZigArguments.Join(new[] { "--test-dir", buildDirectory, "-C", configuration, "--show-only=json-v1" }), buildDirectory);
            var output = new StringBuilder();
            try { await OwnedProcess.RunAsync(start, line => output.AppendLine(line), _ => { }, token).ConfigureAwait(false); }
            catch (System.ComponentModel.Win32Exception) { return Array.Empty<CTestEntry>(); }
            return ParseCTestJson(output.ToString());
        }

        /// <summary>The C/C++ build step before tests: the project's Build command, else <c>cmake --build</c> of a configured build folder.</summary>
        internal static void AddNativeBuild(TestProject project, TestRunnerChoice choice, TestSettings settings, TestPlan plan, TestToolLocator? tools = null)
        {
            if (!settings.BuildNativeTestsFirst) return;
            var build = Path.Combine(project.Directory, choice.BuildDirectory);
            if (project.LanguageProject != null)
            {
                try
                {
                    foreach (var start in project.LanguageProject.Commands("build"))
                        plan.Builds.Add((start, Path.GetFileName(start.FileName) + " " + start.Arguments));
                    if (plan.Builds.Count != 0) return;
                }
                catch (Exception e) when (e is FileNotFoundException || e is ArgumentException) { plan.Notes.Add("Not building first: " + e.Message); return; }
            }
            if (File.Exists(Path.Combine(build, "CMakeCache.txt")))
            {
                var cmake = (tools ?? TestToolLocator.ForProject(project)).Find("cmake");
                if (cmake == null) { plan.Notes.Add("Not building first: cmake was not found."); return; }
                var args = new[] { "--build", build, "--config", choice.Configuration };
                plan.Builds.Add((ProcessCommands.CreateRedirected(cmake, ZigArguments.Join(args), project.Directory), Display(cmake, args)));
            }
        }

        private static async Task PlanNativeAsync(TestProject project, TestRunnerChoice choice, TestScope scope, IReadOnlyList<TestCaseInfo> discovered,
            TestSettings settings, IReadOnlyList<string> extra, TestPlan plan, CancellationToken token)
        {
            AddNativeBuild(project, choice, settings, plan);
            var build = Path.Combine(project.Directory, choice.BuildDirectory);
            var reports = Path.Combine(Path.GetTempPath(), "Vistudio", "test-reports");
            Directory.CreateDirectory(reports);
            string Report() => Path.Combine(reports, Guid.NewGuid().ToString("N") + ".xml");
            if (choice.Kind == TestRunnerKind.CTest)
            {
                var ctest = choice.Executable!;
                List<string> CTestArgs()
                {
                    var args = new List<string> { "--test-dir", build, "-C", choice.Configuration, "--output-on-failure", "--no-tests=error" };
                    args.AddRange(extra);
                    return args;
                }
                TestCommand CTest(List<string> args, IReadOnlyList<TestCaseInfo> expected)
                {
                    var report = Report();
                    args.Add("--output-junit");
                    args.Add(report);
                    var command = Command(ctest, args, project.Directory, TestOutputFormat.JUnitXml, expected);
                    command.ReportFile = report;
                    command.InnerFramework = choice.Framework;
                    NativeEnvironment(command.Start, choice.Framework);
                    return command;
                }
                if (scope.IsProject) { plan.Commands.Add(CTest(CTestArgs(), discovered)); return; }
                // Filtered: CTest names that are the tests themselves (gtest/catch discovery) take a -R filter;
                // otherwise each registered test program runs directly with the framework's own filter.
                var entries = Directory.Exists(build) ? await ListCTestAsync(ctest, build, choice.Configuration, token).ConfigureAwait(false) : Array.Empty<CTestEntry>();
                var names = new HashSet<string>(entries.Select(e => e.Name), StringComparer.Ordinal);
                var tests = scope.Tests;
                if (tests.Count != 0 && tests.All(t => names.Contains(t.DisplayName) || names.Contains(t.Name)))
                {
                    var args = CTestArgs();
                    args.Add("-R");
                    // CTest's regular expressions have no (?:...) groups.
                    args.Add("^(" + string.Join("|", tests.Select(t => Regex.Escape(names.Contains(t.DisplayName) ? t.DisplayName : t.Name))) + ")$");
                    plan.Commands.Add(CTest(args, tests));
                    return;
                }
                var programs = entries.Select(e => e.Command.FirstOrDefault() ?? "").Where(p => p.Length != 0 && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (programs.Count == 0 || choice.Framework == TestFramework.Unknown)
                {
                    plan.Notes.Add(choice.Framework == TestFramework.Unknown
                        ? "No test framework was detected, so CTest runs every registered test; only the requested tests are reported."
                        : "CTest lists no test programs yet (build first); running every registered test.");
                    plan.Commands.Add(CTest(CTestArgs(), tests));
                    return;
                }
                plan.Notes.Add("Running the registered " + TestLanguages.FrameworkName(choice.Framework) + " programs directly with a test filter.");
                foreach (var program in programs) plan.Commands.Add(DirectCommand(program, choice.Framework, tests, extra, project.Directory, Report()));
                return;
            }
            // The programs are looked up after the build step, which may create or replace them.
            var filter = scope.IsProject ? Array.Empty<TestCaseInfo>() : scope.Tests;
            plan.AfterBuild = () =>
            {
                // Configured or already found programs (rebuilt in place), else what the build produced.
                var programs = choice.TestPrograms.Where(File.Exists).ToList();
                if (programs.Count == 0) programs = TestRunnerDetector.FindTestPrograms(project.Directory, choice.BuildDirectory);
                return programs.Select(program => DirectCommand(program, choice.Framework, filter, extra, project.Directory, Report(), scope.IsProject ? discovered : scope.Tests)).ToList();
            };

            if (!scope.IsProject && (choice.Framework == TestFramework.Check || choice.Framework == TestFramework.CMocka))
                plan.Notes.Add(TestLanguages.FrameworkName(choice.Framework) + " programs cannot select single tests from the command line: the whole program runs and only the requested tests are reported.");
        }

        private static void NativeEnvironment(ProcessStartInfo start, TestFramework framework)
        {
            // Check prints passing tests too in verbose mode; GoogleTest without colors.
            start.EnvironmentVariables["CK_VERBOSITY"] = "verbose";
            start.EnvironmentVariables["GTEST_COLOR"] = "no";
        }

        /// <summary>A framework test program run directly: GoogleTest/Catch2 write JUnit XML and take a filter; Check/CMocka print text.</summary>
        public static TestCommand DirectCommand(string program, TestFramework framework, IReadOnlyList<TestCaseInfo> filter, IReadOnlyList<string> extra, string directory, string report,
            IReadOnlyList<TestCaseInfo>? expected = null)
        {
            var args = new List<string>();
            TestOutputFormat format;
            string? reportFile = null;
            switch (framework)
            {
                case TestFramework.GoogleTest:
                    args.Add("--gtest_output=xml:" + report);
                    args.Add("--gtest_color=no");
                    if (filter.Count != 0) args.Add("--gtest_filter=" + string.Join(":", filter.Select(t => t.Selector).Distinct()));
                    format = TestOutputFormat.JUnitXml;
                    reportFile = report;
                    break;
                case TestFramework.Catch2:
                    args.AddRange(new[] { "--reporter", "junit", "--out", report });
                    if (filter.Count != 0) args.Add(string.Join(",", filter.Select(t => t.Selector).Distinct()));
                    format = TestOutputFormat.JUnitXml;
                    reportFile = report;
                    break;
                case TestFramework.Check:
                    format = TestOutputFormat.CheckText;
                    break;
                case TestFramework.CMocka:
                    format = TestOutputFormat.CMockaText;
                    break;
                default:
                    format = TestOutputFormat.GoogleTestText;
                    break;
            }
            args.InsertRange(0, extra);
            var command = Command(program, args, directory, format, expected ?? filter);
            command.ReportFile = reportFile;
            NativeEnvironment(command.Start, framework);
            return command;
        }

        // ---------------------------------------------------------------- reading results

        private static TestOutputParse ParseCommand(TestCommand command, IReadOnlyList<string> lines, TestProject project, DateTime started)
        {
            var directory = command.Start.WorkingDirectory;
            if (command.Format != TestOutputFormat.JUnitXml) return TestOutputParsers.Parse(command.Format, lines, directory);
            var parse = new TestOutputParse();
            var files = new List<string>();
            if (command.ReportFile != null && File.Exists(command.ReportFile)) files.Add(command.ReportFile);
            if (command.ReportRoot != null) files.AddRange(GradleReports(command.ReportRoot, started));
            foreach (var file in files)
            {
                var xml = SafeRead(file);
                if (xml.Length == 0) continue;
                var one = TestOutputParsers.JUnitXml(xml, directory);
                parse.Add(one);
            }
            if (command.ReportFile != null) TryDelete(command.ReportFile);
            if (files.Count == 0)
            {
                // No report: GoogleTest/Catch2 console output, or a build/test failure before any test ran.
                var text = TestOutputParsers.GoogleTestText(lines, directory);
                if (text.Results.Count == 0) text = TestOutputParsers.Catch2Text(lines, directory);
                parse.Add(text);
            }
            if (command.InnerFramework != TestFramework.Unknown || command.Start.FileName.EndsWith("ctest.exe", StringComparison.OrdinalIgnoreCase)) ExpandCTestResults(parse, command.InnerFramework, directory);
            return parse;
        }

        /// <summary>
        /// A CTest test that runs a whole test program reports one result; the program's own output (in the JUnit
        /// system-out) holds the per-test results, which replace it.
        /// </summary>
        public static void ExpandCTestResults(TestOutputParse parse, TestFramework framework, string directory)
        {
            for (var i = 0; i < parse.Results.Count; i++)
            {
                var ctest = parse.Results[i];
                if (ctest.Output.Count == 0) continue;
                TestOutputParse inner;
                switch (framework)
                {
                    case TestFramework.GoogleTest: inner = TestOutputParsers.GoogleTestText(ctest.Output, directory); break;
                    case TestFramework.Catch2: inner = TestOutputParsers.Catch2Text(ctest.Output, directory); break;
                    case TestFramework.Check: inner = TestOutputParsers.CheckText(ctest.Output, directory); break;
                    case TestFramework.CMocka: inner = TestOutputParsers.CMockaText(ctest.Output, directory); break;
                    default:
                        inner = TestOutputParsers.GoogleTestText(ctest.Output, directory);
                        if (inner.Results.Count == 0) inner = TestOutputParsers.CMockaText(ctest.Output, directory);
                        if (inner.Results.Count == 0) inner = TestOutputParsers.CheckText(ctest.Output, directory);
                        break;
                }
                if (inner.Results.Count == 0) continue;
                // gtest_discover_tests names each CTest test after its GoogleTest test: keep the single result as is.
                if (inner.Results.Count == 1 && (inner.Results[0].Name == ctest.Name || TestOutputParsers.GoogleTestBaseName("", inner.Results[0].Name) == ctest.Name)) continue;
                foreach (var r in inner.Results) { r.Binary = ctest.Name; if (r.Duration == TimeSpan.Zero && inner.Results.Count == 1) r.Duration = ctest.Duration; }
                parse.Results.RemoveAt(i);
                parse.Results.InsertRange(i, inner.Results);
                parse.ReportsFailuresOnly |= inner.ReportsFailuresOnly;
                i += inner.Results.Count - 1;
            }
        }

        /// <summary>Gradle JUnit reports written by this run: <c>build\test-results\&lt;task&gt;\TEST-*.xml</c> under every project of the build.</summary>
        public static IReadOnlyList<string> GradleReports(string root, DateTime since)
        {
            var result = new List<string>();
            void Walk(string folder, int depth)
            {
                if (depth > 6) return;
                try
                {
                    var results = Path.Combine(folder, "build", "test-results");
                    if (Directory.Exists(results))
                        foreach (var file in Directory.EnumerateFiles(results, "TEST-*.xml", SearchOption.AllDirectories))
                            if (File.GetLastWriteTimeUtc(file) >= since) result.Add(file);
                    foreach (var child in Directory.EnumerateDirectories(folder))
                    {
                        var name = Path.GetFileName(child);
                        if (name.StartsWith(".", StringComparison.Ordinal) || name == "build" || name == "src" || name == "gradle" || name == "node_modules") continue;
                        Walk(child, depth + 1);
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            }
            Walk(root, 0);
            return result;
        }

        // ---------------------------------------------------------------- matching

        /// <summary>The key a runner's result name is compared with: language rules for each runner's naming.</summary>
        private static IEnumerable<TestCaseInfo> Candidates(TestProject project, TestResultInfo result, ILookup<string, TestCaseInfo> bySelector, IReadOnlyList<TestCaseInfo> all)
        {
            switch (project.Language)
            {
                case TestLanguages.Zig:
                {
                    var (module, name) = TestSourceScanner.SplitZigName(result.Name);
                    var named = all.Where(t => t.Name == name).ToList();
                    var inModule = named.Where(t => t.Suite == module).ToList();
                    return inModule.Count != 0 ? inModule : named;
                }
                case TestLanguages.Rust:
                {
                    var tests = bySelector[result.Name].ToList();
                    if (tests.Count <= 1 || result.Binary.Length == 0) return tests;
                    var target = result.Binary.StartsWith("nextest:", StringComparison.Ordinal) ? TestOutputParsers.NextestTarget(result.Binary.Substring(8)) : null;
                    if (target != null) return tests.Where(t => t.Target == target);
                    var source = result.Binary.Replace('/', '\\');
                    return tests.Where(t => t.Target != null && RustTargetMatchesSource(t.Target, source));
                }
                case TestLanguages.Dart:
                {
                    var tests = bySelector[result.Name].ToList();
                    if (tests.Count <= 1 || result.Binary.Length == 0) return tests;
                    return tests.Where(t => string.Equals(t.File, result.Binary, StringComparison.OrdinalIgnoreCase));
                }
                case TestLanguages.Kotlin:
                {
                    var method = TestOutputParsers.JvmMethodName(result.Name);
                    return bySelector[result.Suite + "." + method].Concat(bySelector[result.Suite.Replace('$', '.') + "." + method]).Distinct();
                }
                default:
                {
                    var gtest = TestOutputParsers.GoogleTestBaseName(result.Suite.Contains(".global") ? "" : result.Suite, result.Name);
                    var byName = all.Where(t => t.DisplayName == gtest || t.Name == result.Name || t.DisplayName == result.Name
                        || (result.Name.IndexOf('/') > 0 && t.Name == result.Name.Substring(0, result.Name.IndexOf('/')))).ToList();
                    return byName;
                }
            }
        }

        private static bool RustTargetMatchesSource(string target, string source)
        {
            var kind = target.Substring(target.IndexOf('@') + 1);
            if (kind == "lib") return source.EndsWith("lib.rs", StringComparison.OrdinalIgnoreCase);
            if (kind.StartsWith("bin:", StringComparison.Ordinal)) return source.EndsWith("main.rs", StringComparison.OrdinalIgnoreCase) || source.IndexOf("\\bin\\" + kind.Substring(4), StringComparison.OrdinalIgnoreCase) >= 0;
            if (kind.StartsWith("test:", StringComparison.Ordinal)) return source.IndexOf("tests\\" + kind.Substring(5), StringComparison.OrdinalIgnoreCase) >= 0;
            return true;
        }

        private static void Match(TestProject project, TestRunnerChoice choice, TestScope scope, IReadOnlyList<TestCaseInfo> discovered,
            List<(TestOutputParse Parse, IReadOnlyList<TestCaseInfo> Expected, int Exit)> runs, TestRunResult run)
        {
            var all = discovered.Concat(scope.Tests).Distinct().ToList();
            var bySelector = all.ToLookup(t => t.Selector, StringComparer.Ordinal);
            var requested = scope.IsProject ? null : new HashSet<TestCaseInfo>(scope.Tests);
            var matched = new HashSet<TestCaseInfo>();
            foreach (var (parse, expected, exit) in runs)
            {
                var commandMatched = new HashSet<TestCaseInfo>();
                foreach (var result in parse.Results)
                {
                    var candidates = Candidates(project, result, bySelector, all).ToList();
                    var test = candidates.FirstOrDefault(t => !matched.Contains(t)) ?? candidates.FirstOrDefault();
                    if (test != null && test.Parameterized && matched.Contains(test))
                    {
                        // One result per parameter: the test fails when any instance fails.
                        var earlier = run.Results.First(r => r.Test == test);
                        Merge(earlier, result);
                        continue;
                    }
                    if (requested != null && (test == null || !requested.Contains(test)) && !scope.IsFiles) continue; // ran by a broader filter
                    if (requested != null && scope.IsFiles && test != null && !requested.Contains(test) && !scope.Files.Contains(test.File, StringComparer.OrdinalIgnoreCase)) continue;
                    result.Test = test;
                    if (test != null) { matched.Add(test); commandMatched.Add(test); }
                    if (result.Outcome == TestOutcome.Failed && test != null)
                    {
                        // Kotlin/Java stack frames name the file only, and the first frames are the assertion library's:
                        // the frame inside the test class gives the line in the test's own file.
                        if (project.Language == TestLanguages.Kotlin)
                        {
                            var frame = TestOutputParsers.FindJvmFrame(result.StackTrace, result.Suite);
                            if (frame != null && string.Equals(Path.GetFileName(test.File), frame.Value.FileName, StringComparison.OrdinalIgnoreCase))
                            { result.FailureFile = test.File; result.FailureLine = frame.Value.Line; }
                            else if (!File.Exists(result.FailureFile)) result.FailureFile = "";
                        }
                        if (result.FailureFile.Length == 0) { result.FailureFile = test.File; result.FailureLine = test.Line; }
                    }
                    run.Results.Add(result);
                }
                // Runners that print only failures: the rest of what this command ran passed when its totals add up.
                if (parse.ReportsFailuresOnly)
                {
                    var failed = parse.Results.Count(r => r.Outcome == TestOutcome.Failed);
                    var consistent = exit == 0 ? (parse.Failed ?? 0) == 0 : parse.Failed.HasValue && parse.Failed.Value == failed && failed > 0;
                    if (consistent && parse.Errors.Count == 0)
                    {
                        foreach (var test in expected.Where(t => !matched.Contains(t) && !t.Ignored))
                        {
                            var implicitResult = new TestResultInfo(test.Selector, TestOutcome.Passed) { Test = test, Message = "" };
                            implicitResult.Output.Add("(Passed: the runner lists failures only, and this test is not among them.)");
                            matched.Add(test);
                            run.Results.Add(implicitResult);
                        }
                    }
                }
            }
            // Requested or discovered tests the runner never mentioned.
            var wanted = scope.IsProject ? discovered : scope.Tests;
            foreach (var test in wanted.Where(t => !matched.Contains(t)))
            {
                var missing = new TestResultInfo(test.Selector, test.Ignored ? TestOutcome.Skipped : TestOutcome.None) { Test = test };
                missing.Message = test.Ignored ? "Ignored in source."
                    : run.Errors.Count != 0 ? "Not run: the tests did not compile or load (" + run.Errors[0] + ")."
                    : "No result was reported by " + TestLanguages.RunnerName(choice.Kind) + " for this test" +
                      (project.Language == TestLanguages.C || project.Language == TestLanguages.Cpp ? " (is it registered with the test program and built?)." : ".");
                run.Results.Add(missing);
            }
        }

        private static void Merge(TestResultInfo into, TestResultInfo instance)
        {
            into.Duration += instance.Duration;
            into.Output.AddRange(instance.Output);
            if (instance.Outcome == TestOutcome.Failed)
            {
                into.Outcome = TestOutcome.Failed;
                into.Message = (into.Message.Length == 0 ? "" : into.Message + "\n") + instance.Name + ": " + instance.Message;
                into.StackTrace = (into.StackTrace.Length == 0 ? "" : into.StackTrace + "\n\n") + instance.StackTrace;
                if (into.FailureFile.Length == 0) { into.FailureFile = instance.FailureFile; into.FailureLine = instance.FailureLine; }
            }
        }

        internal static string SafeRead(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return ""; }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }
}
