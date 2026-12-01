using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Vistudio.Core.Testing;

namespace Vistudio.TestAdapter
{
    /// <summary>
    /// The one executor of the test adapter. It runs the tests Test Explorer selects with each project's runner (zig test,
    /// cargo test/nextest, dart/flutter test, CTest or the framework's test program) and reports outcome, time, output and
    /// failure location. Debug (Zig, Rust, C, C++) builds the test program and starts it under Visual Studio's native
    /// debugger. Kotlin and Java containers (<c>.kotlinproj</c>) run through Gradle in <see cref="JvmTestExecution"/>,
    /// which also debugs them by attaching the Kotlin/JVM debugger.
    /// </summary>
    [ExtensionUri(TestAdapterContract.ExecutorUri)]
    public sealed class LanguageTestExecutor : ITestExecutor
    {
        static LanguageTestExecutor() => HostAssemblies.Register();

        private CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly JvmTestExecution jvm = new JvmTestExecution();

        public void Cancel()
        {
            cancellation.Cancel();
            jvm.Cancel();
        }

        public void RunTests(IEnumerable<string>? sources, IRunContext? runContext, IFrameworkHandle? frameworkHandle)
        {
            cancellation = new CancellationTokenSource();
            if (sources == null || runContext == null || frameworkHandle == null) return;
            sources = sources.ToList();
            jvm.RunTests(sources.Where(JvmTestDiscovery.IsContainer).ToList(), runContext, frameworkHandle);
            var settings = TestSettings.LoadGlobal();
            foreach (var source in sources.Where(s => !JvmTestDiscovery.IsContainer(s)))
            {
                if (cancellation.IsCancellationRequested) return;
                try
                {
                    var (project, choice, tests) = LanguageTestDiscoverer.Load(source, settings, frameworkHandle);
                    if (project == null) continue;
                    Run(project, choice!, source, TestScope.Project, tests, tests.Select(t => TestCases.Create(t, project, source, choice)).ToList(), settings, runContext, frameworkHandle);
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    frameworkHandle.SendMessage(TestMessageLevel.Error, "Vistudio tests: cannot run the tests of " + source + ": " + e.Message);
                }
            }
        }

        public void RunTests(IEnumerable<TestCase>? tests, IRunContext? runContext, IFrameworkHandle? frameworkHandle)
        {
            cancellation = new CancellationTokenSource();
            if (tests == null || runContext == null || frameworkHandle == null) return;
            tests = tests.ToList();
            jvm.RunTests(tests.Where(t => JvmTestDiscovery.IsContainer(t.Source)).ToList(), runContext, frameworkHandle);
            var settings = TestSettings.LoadGlobal();
            foreach (var group in tests.Where(t => !JvmTestDiscovery.IsContainer(t.Source)).GroupBy(t => t.Source, StringComparer.OrdinalIgnoreCase))
            {
                if (cancellation.IsCancellationRequested) return;
                var cases = group.ToList();
                try
                {
                    var (project, choice, discovered) = LanguageTestDiscoverer.Load(group.Key, settings, frameworkHandle);
                    if (project == null)
                    {
                        foreach (var testCase in cases) frameworkHandle.RecordResult(new TestResult(testCase) { Outcome = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Skipped, ErrorMessage = "Run Tests is turned off for this language in Tools > Options > Vistudio > Tests." });
                        continue;
                    }
                    var infos = cases.Select(TestCases.ToInfo).ToList();
                    Run(project, choice!, group.Key, TestScope.ForTests(infos), discovered, cases, settings, runContext, frameworkHandle);
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    foreach (var testCase in cases)
                        frameworkHandle.RecordResult(new TestResult(testCase) { Outcome = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Failed, ErrorMessage = "Vistudio could not run this test: " + e.Message });
                }
            }
        }

        private void Run(TestProject project, TestRunnerChoice choice, string source, TestScope scope, IReadOnlyList<TestCaseInfo> discovered, IReadOnlyList<TestCase> cases,
            TestSettings settings, IRunContext runContext, IFrameworkHandle handle)
        {
            var byId = new Dictionary<string, TestCase>(StringComparer.Ordinal);
            foreach (var testCase in cases) byId[testCase.FullyQualifiedName] = testCase;
            TestCase? Find(TestCaseInfo? info) => info == null ? null : byId.TryGetValue(TestCases.Create(info, project, source, null).FullyQualifiedName, out var found) ? found : null;
            if (!choice.CanRun)
            {
                // Not a crash: every requested test says why it did not run.
                foreach (var testCase in cases)
                    handle.RecordResult(new TestResult(testCase) { Outcome = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.NotFound, ErrorMessage = TestLanguages.DisplayName(project.Language) + " tests cannot run: " + choice.Problem });
                handle.SendMessage(TestMessageLevel.Warning, "Vistudio tests: " + project.Name + ": " + choice.Problem);
                return;
            }
            if (runContext.IsBeingDebugged && TestDebugPlanner.SupportsNativeDebugging(project.Language) && scope.Tests.Count != 0)
            {
                Debug(project, choice, source, scope, cases, settings, handle, Find);
                return;
            }
            if (runContext.IsBeingDebugged)
                handle.SendMessage(TestMessageLevel.Warning, "Vistudio tests: debugging " + TestLanguages.DisplayName(project.Language) + " tests from Test Explorer is not supported; running them. Use the Debug Test lens above the test instead.");
            foreach (var testCase in cases) handle.RecordStart(testCase);
            var result = TestRunner.RunAsync(project, choice, scope, discovered, settings,
                line => handle.SendMessage(TestMessageLevel.Informational, line), cancellation.Token).GetAwaiter().GetResult();
            var recorded = new HashSet<TestCase>();
            foreach (var r in result.Results)
            {
                var testCase = Find(r.Test);
                var vs = TestCases.ToResult(r, testCase, project, source, choice);
                if (testCase == null) handle.RecordStart(vs.TestCase);
                handle.RecordEnd(vs.TestCase, vs.Outcome);
                handle.RecordResult(vs);
                recorded.Add(vs.TestCase);
            }
            if (result.Problem != null)
            {
                handle.SendMessage(result.Canceled ? TestMessageLevel.Informational : TestMessageLevel.Error, "Vistudio tests: " + project.Name + ": " + result.Problem);
                foreach (var testCase in cases.Where(c => !recorded.Contains(c)))
                {
                    handle.RecordEnd(testCase, Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.None);
                    handle.RecordResult(new TestResult(testCase) { Outcome = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.None, ErrorMessage = result.Problem });
                }
            }
            foreach (var error in result.Errors) handle.SendMessage(TestMessageLevel.Error, "Vistudio tests: " + error);
            handle.SendMessage(TestMessageLevel.Informational, "Vistudio tests: " + project.Name + ": " + result.Summary() + ".");
        }

        /// <summary>Builds each requested test's program and starts it with Visual Studio's debugger attached; the result is what the program's exit code says.</summary>
        private void Debug(TestProject project, TestRunnerChoice choice, string source, TestScope scope, IReadOnlyList<TestCase> cases, TestSettings settings, IFrameworkHandle handle, Func<TestCaseInfo?, TestCase?> find)
        {
            foreach (var test in scope.Tests)
            {
                var testCase = find(test) ?? cases.First();
                handle.RecordStart(testCase);
                var watch = Stopwatch.StartNew();
                try
                {
                    var target = TestDebugPlanner.PrepareAsync(project, choice, test, settings, line => handle.SendMessage(TestMessageLevel.Informational, line), cancellation.Token).GetAwaiter().GetResult();
                    var pid = handle.LaunchProcessWithDebuggerAttached(target.Program, target.WorkingDirectory, target.CommandLine, target.Environment.ToDictionary(p => p.Key, p => (string?)p.Value));
                    var exit = 0;
                    try
                    {
                        using (var process = Process.GetProcessById(pid))
                        {
                            while (!process.WaitForExit(500)) if (cancellation.IsCancellationRequested) { try { process.Kill(); } catch (InvalidOperationException) { } }
                            exit = process.ExitCode;
                        }
                    }
                    catch (ArgumentException) { } // already exited
                    var outcome = exit == 0 ? Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Passed : Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.Failed;
                    handle.RecordEnd(testCase, outcome);
                    handle.RecordResult(new TestResult(testCase) { Outcome = outcome, Duration = watch.Elapsed, ErrorMessage = exit == 0 ? null : "The test program exited with code " + exit + " under the debugger." });
                }
                catch (Exception e) when (e is InvalidOperationException || e is IOException || e is ArgumentException || e is OperationCanceledException)
                {
                    handle.RecordEnd(testCase, Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.None);
                    handle.RecordResult(new TestResult(testCase) { Outcome = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome.None, ErrorMessage = "Cannot debug this test: " + e.Message });
                }
            }
        }
    }
}
