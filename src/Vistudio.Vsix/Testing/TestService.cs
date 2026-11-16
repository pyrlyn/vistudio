using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Vistudio.Core.Testing;

namespace Vistudio.Testing
{
    /// <summary>
    /// Runs and debugs Zig, Rust, Dart, Kotlin, C and C++ tests from the editor (CodeLens) and the Solution Explorer
    /// context menus: output in the "Vistudio Tests" pane (runner, command, PASS/FAIL per test, summary), failures in
    /// the Error List at their failing line. Test Explorer runs go through the out-of-process adapter instead.
    /// </summary>
    [Export, PartCreationPolicy(CreationPolicy.Shared)]
    internal sealed class TestService
    {
        private static readonly Guid PaneId = new Guid("db134890-fc0c-4fc8-9218-831e0cc82778");
        private readonly IServiceProvider services;
        private readonly OutputPane output;
        private readonly object gate = new object();
        private ErrorListProvider? errors;
        private CancellationTokenSource? running;

        [ImportingConstructor]
        public TestService([Import(typeof(SVsServiceProvider))] IServiceProvider services)
        {
            this.services = services;
            output = new OutputPane(services, PaneId, "Vistudio Tests");
        }

        public bool IsBusy { get { lock (gate) return running != null; } }

        public void Cancel() { lock (gate) running?.Cancel(); }

        public void Log(string message) => output.Log(message);

        /// <summary>Tests are on for this file's language (and lenses, when <paramref name="lens"/>).</summary>
        public static bool IsEnabled(string? file, bool lens = false)
        {
            var language = file == null ? null : TestLanguages.ForFile(file);
            if (language == null) return false;
            var settings = TestSettings.LoadGlobal();
            return settings.For(language).Enabled && (!lens || settings.CodeLens);
        }

        /// <summary>
        /// The tests of a file: rust-analyzer's runnables when the Rust server is ready (its crate graph knows the exact
        /// target and module path), otherwise the source scanner.
        /// </summary>
        public async Task<(TestProject? Project, IReadOnlyList<TestCaseInfo> Tests, string Source)> TestsOfFileAsync(string file, string? text, CancellationToken token)
        {
            var project = await Task.Run(() => TestProject.ForFile(file), token);
            if (project == null) return (null, Array.Empty<TestCaseInfo>(), "no project");
            text ??= await Task.Run(() => File.ReadAllText(file), token);
            if (project.Language == TestLanguages.Rust)
            {
                try
                {
                    var model = await AsyncServiceProvider.GlobalProvider.GetServiceAsync<SComponentModel, IComponentModel>();
                    var client = model.GetService<Rust.RustLanguageClient>();
                    if (client.IsServerReady)
                    {
                        var answer = await client.RequestAsync("experimental/runnables", new { textDocument = new { uri = new Uri(file).AbsoluteUri } }, token);
                        var fromServer = RustRunnables.Parse(answer, Path.GetFullPath(file));
                        if (fromServer.Count != 0)
                        {
                            // The server's targets and selectors, with the scanner's #[ignore] marks.
                            var scanned = project.DiscoverFile(file, text, TestFramework.Libtest);
                            foreach (var test in fromServer)
                                test.Ignored = scanned.Any(s => s.Selector == test.Selector && s.Ignored);
                            return (project, fromServer, "rust-analyzer");
                        }
                    }
                }
                catch (Exception e) when (!(e is OperationCanceledException) && !(e is OutOfMemoryException))
                {
                    Log("rust-analyzer runnables are unavailable (" + e.Message + "); finding tests in the source instead.");
                }
            }
            // Unknown: C/C++ files are recognized by whichever framework's macros they use.
            return (project, project.DiscoverFile(file, text, TestFramework.Unknown), "source");
        }

        public Task RunFileAsync(string file) => RunAsync(file, null, all: true);

        public Task RunTestAsync(string file, string testId) => RunAsync(file, testId, all: false);

        public async Task RunProjectAsync(string projectFile)
        {
            await SaveAllAsync();
            TestProject project;
            try { project = await Task.Run(() => TestProject.Load(projectFile)); }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is System.Xml.XmlException || e is UnauthorizedAccessException)
            {
                Log("Cannot read " + projectFile + ": " + e.Message);
                await output.ShowAsync();
                return;
            }
            await ExecuteAsync(project, null, "Tests in " + project.Name);
        }

        private async Task RunAsync(string file, string? testId, bool all)
        {
            await SaveAllAsync();
            var (project, tests, source) = await TestsOfFileAsync(file, null, CancellationToken.None);
            if (project == null)
            {
                Log("No Zig, Rust, Dart, Kotlin, C or C++ project contains " + file + ".");
                await output.ShowAsync();
                return;
            }
            var selected = all ? tests : Pick(tests, testId!).ToList();
            if (selected.Count == 0)
            {
                Log(all ? "No tests were found in " + Path.GetFileName(file) + "." : "The test is no longer in " + Path.GetFileName(file) + "; save and try again.");
                await output.ShowAsync();
                return;
            }
            if (source == "rust-analyzer") Log("Tests from rust-analyzer runnables.");
            var scope = all ? TestScope.ForFiles(new[] { Path.GetFullPath(file) }, selected) : TestScope.ForTests(selected);
            await ExecuteAsync(project, scope, all ? "Tests in " + Path.GetFileName(file) : "Test " + selected[0].DisplayName);
        }

        private async Task ExecuteAsync(TestProject project, TestScope? scope, string title)
        {
            CancellationTokenSource cancellation;
            lock (gate)
            {
                if (running != null) { Log("Tests are already running; cancel them first."); return; }
                running = cancellation = new CancellationTokenSource();
            }
            try
            {
                await output.ShowAsync();
                Log("== " + title + " (" + TestLanguages.DisplayName(project.Language) + ", " + project.Directory + ")");
                var settings = TestSettings.LoadGlobal();
                var result = await Task.Run(async () =>
                {
                    var choice = TestRunnerDetector.Detect(project, settings.For(project.Language), TestToolLocator.ForProject(project));
                    var discovered = project.Discover(choice.Framework, Log);
                    return await TestRunner.RunAsync(project, choice, scope ?? TestScope.Project, discovered, settings, Log, cancellation.Token);
                });
                foreach (var r in result.Results.OrderBy(r => r.Outcome == TestOutcome.Failed ? 1 : 0))
                {
                    var name = r.Test?.DisplayName ?? r.Name;
                    var mark = r.Outcome switch { TestOutcome.Passed => "PASS ", TestOutcome.Failed => "FAIL ", TestOutcome.Skipped => "SKIP ", _ => "---- " };
                    Log(mark + name + (r.Duration > TimeSpan.Zero ? " (" + r.Duration.TotalMilliseconds.ToString("0") + " ms)" : "")
                        + (r.Outcome == TestOutcome.Passed || r.Message.Length == 0 ? "" : ": " + r.Message.Split('\n')[0].Trim()));
                    if (r.Outcome == TestOutcome.Failed && r.FailureFile.Length != 0) Log("     at " + r.FailureFile + "(" + r.FailureLine + ")");
                }
                foreach (var error in result.Errors) Log("ERROR " + error);
                Log(result.Summary() + (result.ExitCode != 0 && result.Problem == null ? " (exit code " + result.ExitCode + ")" : "") + ".");
                await PublishAsync(result);
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                Log("Tests could not run: " + e.Message);
            }
            finally
            {
                lock (gate) running = null;
                cancellation.Dispose();
            }
        }

        /// <summary>Failed tests as Error List errors at their failing line (or their declaration).</summary>
        private async Task PublishAsync(TestRunResult result)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            errors ??= new ErrorListProvider(services) { ProviderGuid = new Guid("3e005f47-c886-43ce-8099-f85d7a589bad"), ProviderName = "Vistudio Tests" };
            errors.SuspendRefresh();
            try
            {
                errors.Tasks.Clear();
                foreach (var r in result.Results.Where(r => r.Outcome == TestOutcome.Failed))
                {
                    var file = r.FailureFile.Length != 0 ? r.FailureFile : r.Test?.File ?? "";
                    var line = r.FailureFile.Length != 0 ? r.FailureLine : r.Test?.Line ?? 0;
                    var task = new ErrorTask
                    {
                        Category = TaskCategory.BuildCompile,
                        ErrorCategory = TaskErrorCategory.Error,
                        Text = "Test failed: " + (r.Test?.DisplayName ?? r.Name) + (r.Message.Length == 0 ? "" : ": " + r.Message.Split('\n')[0].Trim()),
                        Document = file,
                        Line = Math.Max(0, line - 1),
                        CanDelete = true,
                    };
                    task.Navigate += (sender, _) =>
                    {
                        ThreadHelper.ThrowIfNotOnUIThread();
                        if (sender is ErrorTask nav) errors?.Navigate(nav, VSConstants.LOGVIEWID_Primary);
                    };
                    errors.Tasks.Add(task);
                }
                foreach (var error in result.Errors)
                    errors.Tasks.Add(new ErrorTask { Category = TaskCategory.BuildCompile, ErrorCategory = TaskErrorCategory.Error, Text = "Tests did not build or load: " + error, CanDelete = true });
            }
            finally { errors.ResumeRefresh(); }
            if (errors.Tasks.Count != 0) errors.Show();
        }

        // ---------------------------------------------------------------- debugging

        /// <summary>
        /// Debug Test: native languages build the test program and start it under the Visual Studio native debugger;
        /// Dart uses the Dart debug adapter; Kotlin starts Gradle with --debug-jvm (the test JVM waits for a debugger).
        /// </summary>
        public async Task DebugTestAsync(string file, string testId)
        {
            await SaveAllAsync();
            var (project, tests, _) = await TestsOfFileAsync(file, null, CancellationToken.None);
            var test = Pick(tests, testId).FirstOrDefault();
            if (project == null || test == null)
            {
                Log("The test is no longer in " + Path.GetFileName(file) + "; save and try again.");
                await output.ShowAsync();
                return;
            }
            await output.ShowAsync();
            Log("== Debug " + test.DisplayName + " (" + TestLanguages.DisplayName(project.Language) + ")");
            try
            {
                if (project.Language == TestLanguages.Dart)
                {
                    var model = await AsyncServiceProvider.GlobalProvider.GetServiceAsync<SComponentModel, IComponentModel>();
                    await model.GetService<Dart.DartDebugCoordinator>().DebugTestAsync(file, test.Selector);
                    return;
                }
                var settings = TestSettings.LoadGlobal();
                var choice = await Task.Run(() => TestRunnerDetector.Detect(project, settings.For(project.Language), TestToolLocator.ForProject(project)));
                if (!choice.CanRun) { Log(TestLanguages.DisplayName(project.Language) + " tests cannot run: " + choice.Problem); return; }
                Log("Runner: " + choice.Description);
                if (project.Language == TestLanguages.Kotlin)
                {
                    await DebugKotlinAsync(project, choice, test, settings);
                    return;
                }
                var target = await Task.Run(() => TestDebugPlanner.PrepareAsync(project, choice, test, settings, Log, CancellationToken.None));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                LaunchNative(target);
            }
            catch (Exception e) when (e is InvalidOperationException || e is IOException || e is ArgumentException || e is System.Runtime.InteropServices.COMException)
            {
                Log("Cannot debug the test: " + e.Message);
            }
        }

        private void LaunchNative(TestDebugTarget target)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var debugger = services.GetService(typeof(SVsShellDebugger)) as IVsDebugger4 ?? throw new InvalidOperationException("The Visual Studio debugger is unavailable.");
            var environment = "";
            if (target.Environment.Count != 0)
            {
                // The debugged process gets the whole environment block: the current one plus the test's variables.
                var variables = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
                foreach (var pair in target.Environment) variables[pair.Key] = pair.Value;
                environment = string.Concat(variables.Select(p => p.Key + "=" + p.Value + "\0")) + "\0";
            }
            var info = new VsDebugTargetInfo4
            {
                dlo = (uint)DEBUG_LAUNCH_OPERATION.DLO_CreateProcess,
                bstrExe = target.Program,
                bstrArg = target.CommandLine,
                bstrCurDir = target.WorkingDirectory,
                bstrEnv = environment.Length == 0 ? null : environment,
                guidLaunchDebugEngine = VSConstants.DebugEnginesGuids.NativeOnly_guid,
            };
            Log("Debug (native): " + target.Program + (target.CommandLine.Length == 0 ? "" : " " + target.CommandLine));
            debugger.LaunchDebugTargets4(1, new[] { info }, new VsDebugTargetProcessInfo[1]);
        }

        /// <summary>
        /// Gradle's <c>--debug-jvm</c> suspends the test JVM until a JDWP debugger attaches on port 5005. The Kotlin
        /// language server's debug adapter launches programs itself and has no attach mode Vistudio can use yet, so the
        /// output says how to attach.
        /// </summary>
        private async Task DebugKotlinAsync(TestProject project, TestRunnerChoice choice, TestCaseInfo test, TestSettings settings)
        {
            Log("The test JVM waits for a JDWP debugger on localhost:5005 (Gradle --debug-jvm). Attach a JVM debugger to that port; Vistudio's Kotlin debugger cannot attach to a running JVM yet.");
            var task = TestRunner.GradleTestTask(test.File);
            var path = test.Target == null || test.Target == ":" ? ":" : test.Target + ":";
            var args = new List<string> { "--console=plain", "--no-daemon", path + task, "--tests", test.Selector, "--debug-jvm" };
            if (TestRunner.GradleWrapperVersion(project.GradleRoot) is Version v && v >= new Version(7, 6)) args.Add("--rerun");
            args.AddRange(choice.Arguments);
            var start = Path.GetExtension(choice.Executable!).Equals(".bat", StringComparison.OrdinalIgnoreCase)
                ? Core.ProcessCommands.CreateRedirected(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Core.Dart.DartArguments.BatchCommandLine(choice.Executable!, args), project.GradleRoot)
                : Core.ProcessCommands.CreateRedirected(choice.Executable!, Core.Zig.ZigArguments.Join(args), project.GradleRoot);
            CancellationTokenSource cancellation;
            lock (gate)
            {
                if (running != null) { Log("Tests are already running; cancel them first."); return; }
                running = cancellation = new CancellationTokenSource();
            }
            try
            {
                Log("> " + Path.GetFileName(choice.Executable) + " " + Core.Zig.ZigArguments.Join(args));
                var code = await Task.Run(() => Core.OwnedProcess.RunAsync(start, Log, cancellation.Token));
                Log("Gradle exited with code " + code + ".");
            }
            catch (OperationCanceledException) { Log("Canceled."); }
            finally
            {
                lock (gate) running = null;
                cancellation.Dispose();
            }
        }

        /// <summary>The test with this id; by selector when the target part differs (rust-analyzer and the scanner can name a package differently).</summary>
        private static IEnumerable<TestCaseInfo> Pick(IReadOnlyList<TestCaseInfo> tests, string testId)
        {
            var exact = tests.Where(t => t.Id == testId).ToList();
            if (exact.Count != 0) return exact.Take(1);
            var selector = testId.Substring(testId.IndexOf('|') + 1);
            return tests.Where(t => t.Selector == selector).Take(1);
        }

        private static async Task SaveAllAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            try { (await AsyncServiceProvider.GlobalProvider.GetServiceAsync<EnvDTE.DTE, EnvDTE.DTE>())?.Documents.SaveAll(); }
            catch (System.Runtime.InteropServices.COMException) { }
        }
    }
}
