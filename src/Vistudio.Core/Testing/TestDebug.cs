using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vistudio.Core.Zig;

namespace Vistudio.Core.Testing
{
    /// <summary>A built test program to start under the native debugger, filtered to one test.</summary>
    public sealed class TestDebugTarget
    {
        public TestDebugTarget(string program, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Program = program;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
        }

        public string Program { get; }
        public IReadOnlyList<string> Arguments { get; }
        public string WorkingDirectory { get; }
        public Dictionary<string, string> Environment { get; } = new Dictionary<string, string>();
        public string CommandLine => ZigArguments.Join(Arguments);
    }

    /// <summary>
    /// Builds the test program of a Zig, Rust, C or C++ test and returns how to start it for one test, so the Visual
    /// Studio native debugger (PDBs from the MSVC-compatible toolchains) can debug it. Dart tests are debugged by their own
    /// debug adapter, Kotlin and Java tests by attaching the Kotlin/JVM debugger (<see cref="JvmTestRun"/>).
    /// </summary>
    public static class TestDebugPlanner
    {
        public static bool SupportsNativeDebugging(string language) =>
            language == TestLanguages.Zig || language == TestLanguages.Rust || language == TestLanguages.C || language == TestLanguages.Cpp;

        public static async Task<TestDebugTarget> PrepareAsync(TestProject project, TestRunnerChoice choice, TestCaseInfo test, TestSettings settings, Action<string> log, CancellationToken token)
        {
            if (!choice.CanRun) throw new InvalidOperationException(choice.Problem);
            switch (project.Language)
            {
                case TestLanguages.Zig: return await ZigAsync(project, choice, test, log, token).ConfigureAwait(false);
                case TestLanguages.Rust: return await RustAsync(project, choice, test, log, token).ConfigureAwait(false);
                case TestLanguages.C:
                case TestLanguages.Cpp: return await NativeAsync(project, choice, test, settings, log, token).ConfigureAwait(false);
                default: throw new InvalidOperationException(TestLanguages.DisplayName(project.Language) + " tests are debugged by their own debugger.");
            }
        }

        private static async Task RunAsync(ProcessStartInfo start, string display, Action<string> log, CancellationToken token, Action<string>? stdout = null)
        {
            log("> " + display);
            var code = await OwnedProcess.RunAsync(start, stdout ?? log, log, token).ConfigureAwait(false);
            if (code != 0) throw new InvalidOperationException("Building the test program failed (exit code " + code + "); see the output above.");
        }

        private static async Task<TestDebugTarget> ZigAsync(TestProject project, TestRunnerChoice choice, TestCaseInfo test, Action<string> log, CancellationToken token)
        {
            var folder = Path.Combine(Path.GetTempPath(), "Vistudio", "zig-test-debug");
            Directory.CreateDirectory(folder);
            var output = Path.Combine(folder, Path.GetFileNameWithoutExtension(test.File) + "-tests.exe");
            var args = new List<string> { "test", project.Relative(test.File), "--test-filter", test.Selector, "--test-no-exec", "-femit-bin=" + output };
            args.AddRange(choice.Arguments);
            await RunAsync(ProcessCommands.CreateRedirected(choice.Executable!, ZigArguments.Join(args), project.Directory), "zig " + ZigArguments.Join(args), log, token).ConfigureAwait(false);
            if (!File.Exists(output)) throw new FileNotFoundException("zig test did not write " + output + ".");
            // Without --listen the test runner runs every compiled (filtered) test and prints the results.
            return new TestDebugTarget(output, Array.Empty<string>(), project.Directory);
        }

        /// <summary>The test executable of a target from <c>cargo test --no-run --message-format=json</c> output.</summary>
        public static string? CargoTestExecutable(IEnumerable<string> jsonLines, string? target)
        {
            var kind = target == null ? null : target.Substring(target.IndexOf('@') + 1);
            string? fallback = null;
            foreach (var line in jsonLines)
            {
                if (!line.StartsWith("{", StringComparison.Ordinal)) continue;
                JObject message;
                try { message = JObject.Parse(line); }
                catch (JsonException) { continue; }
                if ((string?)message["reason"] != "compiler-artifact" || (bool?)message["profile"]?["test"] != true) continue;
                var executable = (string?)message["executable"];
                if (string.IsNullOrEmpty(executable)) continue;
                var kinds = (message["target"]?["kind"] as JArray)?.Select(k => (string?)k).ToList() ?? new List<string?>();
                var name = (string?)message["target"]?["name"] ?? "";
                fallback ??= executable;
                if (kind == null) return executable;
                if (kind == "lib" && (kinds.Contains("lib") || kinds.Contains("rlib") || kinds.Contains("cdylib") || kinds.Contains("staticlib") || kinds.Contains("proc-macro"))) return executable;
                if (kind.StartsWith("bin:", StringComparison.Ordinal) && kinds.Contains("bin") && name == kind.Substring(4)) return executable;
                if (kind.StartsWith("test:", StringComparison.Ordinal) && kinds.Contains("test") && name == kind.Substring(5)) return executable;
            }
            return target == null ? fallback : null;
        }

        private static async Task<TestDebugTarget> RustAsync(TestProject project, TestRunnerChoice choice, TestCaseInfo test, Action<string> log, CancellationToken token)
        {
            var args = new List<string> { "test", "--no-run", "--message-format=json-render-diagnostics", "--color", "never" };
            args.AddRange(TestRunner.CargoTargetFlags(test.Target, withPackage: true));
            var lines = new List<string>();
            await RunAsync(ProcessCommands.CreateRedirected(choice.Executable!, ZigArguments.Join(args), project.Directory), "cargo " + ZigArguments.Join(args), log, token,
                line => { lock (lines) lines.Add(line); if (!line.StartsWith("{", StringComparison.Ordinal)) log(line); }).ConfigureAwait(false);
            var executable = CargoTestExecutable(lines, test.Target) ?? throw new FileNotFoundException("cargo did not report a test executable for " + (test.Target ?? "the package") + ".");
            var arguments = new List<string> { test.Selector, "--nocapture", "--test-threads=1" };
            if (!test.Parameterized) arguments.Insert(1, "--exact");
            var target = new TestDebugTarget(executable, arguments, project.Directory);
            target.Environment["RUST_BACKTRACE"] = "1";
            return target;
        }

        private static async Task<TestDebugTarget> NativeAsync(TestProject project, TestRunnerChoice choice, TestCaseInfo test, TestSettings settings, Action<string> log, CancellationToken token)
        {
            var plan = new TestPlan();
            TestRunner.AddNativeBuild(project, choice, settings, plan);
            foreach (var (start, display) in plan.Builds) await RunAsync(start, display, log, token).ConfigureAwait(false);
            var build = Path.Combine(project.Directory, choice.BuildDirectory);
            var programs = new List<string>(choice.TestPrograms);
            if (choice.Kind == TestRunnerKind.CTest && choice.Executable != null)
            {
                var entries = await TestRunner.ListCTestAsync(choice.Executable, build, choice.Configuration, token).ConfigureAwait(false);
                // gtest/catch discovery: the CTest entry of this very test carries the exact command line.
                var own = entries.FirstOrDefault(e => e.Name == test.DisplayName || e.Name == test.Name);
                if (own != null && own.Command.Count != 0 && File.Exists(own.Command[0]))
                {
                    var exact = new TestDebugTarget(own.Command[0], own.Command.Skip(1).ToList(), project.Directory);
                    exact.Environment["CK_FORK"] = "no";
                    return exact;
                }
                programs.AddRange(entries.Select(e => e.Command.FirstOrDefault() ?? "").Where(p => p.Length != 0 && File.Exists(p)));
            }
            if (programs.Count == 0) programs.AddRange(TestRunnerDetector.FindTestPrograms(project.Directory, choice.BuildDirectory));
            programs = programs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (programs.Count == 0) throw new FileNotFoundException("No test program was found under " + build + ". Build the project first, or set the test program in Tools > Options > Vistudio > Tests.");
            // Several programs: the one named after the test's source file, else the newest.
            var stem = Path.GetFileNameWithoutExtension(test.File);
            var program = programs.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).IndexOf(stem, StringComparison.OrdinalIgnoreCase) >= 0
                || stem.IndexOf(Path.GetFileNameWithoutExtension(p), StringComparison.OrdinalIgnoreCase) >= 0) ?? programs[0];
            var arguments = new List<string>();
            switch (choice.Framework)
            {
                case TestFramework.GoogleTest: arguments.Add("--gtest_filter=" + test.Selector); break;
                case TestFramework.Catch2: arguments.Add(test.Selector); arguments.Add("--break"); break;
            }
            var target = new TestDebugTarget(program, arguments, project.Directory);
            // Check forks each test by default on systems with fork(); keep it in the debugged process.
            target.Environment["CK_FORK"] = "no";
            target.Environment["CK_VERBOSITY"] = "verbose";
            if (programs.Count > 1) log("Debugging " + program + " (one of " + programs.Count + " test programs).");
            return target;
        }
    }

    /// <summary>
    /// rust-analyzer's <c>experimental/runnables</c> answer: the tests (and test modules) of a document with the
    /// exact cargo arguments the server derived from the crate graph. Used instead of source scanning when the
    /// language server runs.
    /// </summary>
    public static class RustRunnables
    {
        public static IReadOnlyList<TestCaseInfo> Parse(JToken? answer, string file)
        {
            var result = new List<TestCaseInfo>();
            if (!(answer is JArray runnables)) return result;
            foreach (var runnable in runnables.OfType<JObject>())
            {
                if ((string?)runnable["kind"] != "cargo") continue;
                var args = runnable["args"] as JObject;
                var cargo = (args?["cargoArgs"] as JArray)?.Select(a => (string?)a ?? "").ToList() ?? new List<string>();
                var executable = (args?["executableArgs"] as JArray)?.Select(a => (string?)a ?? "").ToList() ?? new List<string>();
                if (cargo.Count == 0 || cargo[0] != "test") continue;
                // Single tests: executableArgs = [path, "--exact", ...]; test modules have no --exact.
                if (!executable.Contains("--exact") || executable.Count == 0) continue;
                var selector = executable[0];
                var package = Value(cargo, "--package") ?? Value(cargo, "-p") ?? "";
                var kind = cargo.Contains("--lib") ? "lib" : Value(cargo, "--bin") is string bin ? "bin:" + bin : Value(cargo, "--test") is string test ? "test:" + test : "lib";
                var range = runnable["location"]?["targetRange"] ?? runnable["location"]?["targetSelectionRange"];
                var line = ((int?)range?["start"]?["line"] ?? -1) + 1;
                var separator = selector.LastIndexOf("::", StringComparison.Ordinal);
                var name = separator < 0 ? selector : selector.Substring(separator + 2);
                var suite = separator < 0 ? "" : selector.Substring(0, separator);
                result.Add(new TestCaseInfo(TestLanguages.Rust, file, line, suite, name, selector, package.Length == 0 ? kind : package + "@" + kind));
            }
            return result;
        }

        private static string? Value(IReadOnlyList<string> args, string flag)
        {
            for (var i = 0; i + 1 < args.Count; i++) if (args[i] == flag) return args[i + 1];
            return null;
        }
    }
}
