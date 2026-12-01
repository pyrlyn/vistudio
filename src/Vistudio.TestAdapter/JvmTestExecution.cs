using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Vistudio.Core.Testing;
using TestOutcome = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestOutcome;

namespace Vistudio.TestAdapter
{
    /// <summary>
    /// Runs Kotlin and Java tests with Gradle (Build/TestRun.gradle) and reports results live: outcome, duration,
    /// message, stack trace with source links and per-test output. Debug (Test Explorer "Debug") runs each JVM test task
    /// with a suspended JDWP server and asks Visual Studio, through the run settings' pipe, to attach the Kotlin debugger.
    /// <see cref="LanguageTestExecutor"/> hands the Kotlin containers and test cases to it.
    /// </summary>
    internal sealed class JvmTestExecution
    {
        private CancellationTokenSource? cancellation;

        public void Cancel() => cancellation?.Cancel();

        public void RunTests(IEnumerable<string>? sources, IRunContext? runContext, IFrameworkHandle? frameworkHandle)
        {
            if (sources == null || frameworkHandle == null) return;
            var settings = JvmTestAdapterContract.ReadRunSettings(runContext?.RunSettings?.SettingsXml);
            Run(frameworkHandle, runContext?.IsBeingDebugged == true, settings, sources.Distinct(StringComparer.OrdinalIgnoreCase).Select(source => (source, (IReadOnlyList<TestCase>?)null)));
        }

        public void RunTests(IEnumerable<TestCase>? tests, IRunContext? runContext, IFrameworkHandle? frameworkHandle)
        {
            if (tests == null || frameworkHandle == null) return;
            var settings = JvmTestAdapterContract.ReadRunSettings(runContext?.RunSettings?.SettingsXml);
            Run(frameworkHandle, runContext?.IsBeingDebugged == true, settings,
                tests.GroupBy(t => t.Source, StringComparer.OrdinalIgnoreCase).Select(g => (g.Key, (IReadOnlyList<TestCase>?)g.ToList())));
        }

        private void Run(IFrameworkHandle handle, bool debug, (string Pipe, string Script, IReadOnlyList<JvmTestProjectSettings> Projects) settings,
            IEnumerable<(string Source, IReadOnlyList<TestCase>? Tests)> work)
        {
            using (var source = new CancellationTokenSource())
            {
                cancellation = source;
                try
                {
                    foreach (var (container, tests) in work)
                    {
                        if (source.IsCancellationRequested) break;
                        try
                        {
#pragma warning disable VSTHRD002 // The VSTest executor contract is synchronous; this runs on the test host's own thread.
                            RunContainerAsync(handle, debug, settings, container, tests, source.Token).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                        }
                        catch (OperationCanceledException) { handle.SendMessage(TestMessageLevel.Informational, "Kotlin tests: run canceled."); }
                        catch (Exception e) { handle.SendMessage(TestMessageLevel.Error, "Kotlin tests: " + container + ": " + e.Message); }
                    }
                }
                finally { cancellation = null; }
            }
        }

        private static string ScriptPath(string fromSettings)
        {
            if (fromSettings.Length != 0 && File.Exists(fromSettings)) return fromSettings;
            var local = Path.Combine(Path.GetDirectoryName(typeof(JvmTestExecution).Assembly.Location)!, "Build", "TestRun.gradle");
            if (File.Exists(local)) return local;
            throw new FileNotFoundException("The Vistudio Gradle test script is missing; reinstall the extension.", local);
        }

        private static async Task RunContainerAsync(IFrameworkHandle handle, bool debug, (string Pipe, string Script, IReadOnlyList<JvmTestProjectSettings> Projects) settings,
            string container, IReadOnlyList<TestCase>? selected, CancellationToken token)
        {
            var (project, javaHome) = JvmTestCases.LoadProject(container, settings.Projects, handle);
            var script = ScriptPath(settings.Script);
            var discovered = JvmTestScanner.TestCases(project.Discover(message => handle.SendMessage(TestMessageLevel.Warning, message)));
            // Selected test cases (keyed by their Gradle filter), or every discovered test for "Run All".
            var cases = new Dictionary<string, TestCase>(StringComparer.Ordinal);
            var tests = new List<JvmTest>();
            foreach (var testCase in selected ?? discovered.Select(t => JvmTestCases.Create(t, container)).ToList())
            {
                var test = JvmTestCases.ToTest(testCase);
                if (cases.ContainsKey(test.Filter)) continue;
                cases[test.Filter] = testCase;
                tests.Add(test);
            }
            var plan = JvmTestPlan.Create(project, tests, debug, all: selected == null);
            foreach (var entry in plan.NotRun)
                Record(handle, cases[entry.Key.Filter], debug ? TestOutcome.Skipped : TestOutcome.NotFound, entry.Value);
            var matcher = new JvmTestResultMatcher(tests.Concat(discovered));
            foreach (var group in plan.Groups)
            {
                token.ThrowIfCancellationRequested();
                await RunGroupAsync(handle, settings.Pipe, container, project, javaHome, script, group, cases, matcher, token).ConfigureAwait(false);
            }
        }

        private static void Record(IFrameworkHandle handle, TestCase testCase, TestOutcome outcome, string message)
        {
            handle.RecordResult(new TestResult(testCase) { Outcome = outcome, ErrorMessage = message, ComputerName = Environment.MachineName });
        }

        private static async Task RunGroupAsync(IFrameworkHandle handle, string pipe, string container, JvmTestProject project, string javaHome, string script,
            JvmTestRunGroup group, Dictionary<string, TestCase> cases, JvmTestResultMatcher matcher, CancellationToken token)
        {
            using (var run = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                int? port = group.Debug ? JvmTestRunner.FreePort() : (int?)null;
                var start = JvmTestRunner.Command(project, javaHome, script, group, port);
                handle.SendMessage(TestMessageLevel.Informational, "Kotlin tests: Gradle " + string.Join(" ", group.Tasks.Select(t => t.Path)) +
                    (group.Filters.Count == 0 ? "" : " (" + group.Filters.Count + " filters)") + (group.Debug ? " with the debugger on port " + port : "") + " in " + project.GradleRoot);
                var reported = new HashSet<string>(StringComparer.Ordinal);
                var output = new Dictionary<string, List<TestResultMessage>>(StringComparer.Ordinal);
                var tail = new Queue<string>();
                string? attachError = null;
                Task? attach = null;
                var gate = new object();
                var exit = await JvmTestRunner.RunAsync(start, line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return; // SendMessage rejects empty messages
                    handle.SendMessage(TestMessageLevel.Informational, line);
                    lock (gate) { tail.Enqueue(line); if (tail.Count > 40) tail.Dequeue(); }
                }, e =>
                {
                    try { lock (gate) OnEvent(handle, container, project, cases, matcher, reported, output, e); }
                    catch (Exception error) { handle.SendMessage(TestMessageLevel.Error, "Kotlin tests: cannot report " + e + ": " + error); }
                }, listening =>
                {
                    attach = Task.Run(async () =>
                    {
                        attachError = await AttachAsync(pipe, project.ProjectFile ?? container, group.Tests.FirstOrDefault()?.Path ?? container, listening, run.Token).ConfigureAwait(false);
                        if (attachError != null)
                        {
                            handle.SendMessage(TestMessageLevel.Error, "Kotlin tests: cannot attach the Kotlin debugger: " + attachError);
                            run.Cancel(); // The test JVM waits for a debugger forever otherwise.
                        }
                    });
                }, run.Token).ConfigureAwait(false);
                if (attach != null) await attach.ConfigureAwait(false);
                foreach (var test in group.Tests)
                {
                    if (reported.Contains(test.Filter) || !cases.TryGetValue(test.Filter, out var testCase)) continue;
                    string message;
                    if (attachError != null) message = "The Kotlin debugger did not attach: " + attachError;
                    else if (exit != 0) message = "Gradle failed (exit " + exit + ") before reporting this test. Last output:" + Environment.NewLine + string.Join(Environment.NewLine, tail);
                    else message = "Gradle did not report this test. It may not be a test for the framework on the classpath, or its task (" + string.Join(", ", group.Tasks.Select(t => t.Path)) + ") excludes it.";
                    Record(handle, testCase, attachError != null || exit != 0 ? TestOutcome.Failed : TestOutcome.NotFound, message);
                }
                handle.SendMessage(exit == 0 ? TestMessageLevel.Informational : TestMessageLevel.Error, "Kotlin tests: Gradle finished with exit code " + exit + ".");
            }
        }

        private static void OnEvent(IFrameworkHandle handle, string container, JvmTestProject project, Dictionary<string, TestCase> cases, JvmTestResultMatcher matcher,
            HashSet<string> reported, Dictionary<string, List<TestResultMessage>> output, GradleTestEvent e)
        {
            var key = e.Task + "\t" + e.ClassName + "\t" + e.Name;
            if (e.Kind == GradleTestEventKind.Output)
            {
                if (!output.TryGetValue(key, out var messages)) output[key] = messages = new List<TestResultMessage>();
                messages.Add(new TestResultMessage(e.Stream == "StdErr" ? TestResultMessage.StandardErrorCategory : TestResultMessage.StandardOutCategory, e.Text + Environment.NewLine));
                return;
            }
            if (e.Kind != GradleTestEventKind.Started && e.Kind != GradleTestEventKind.Finished) return;
            var match = matcher.Match(e);
            TestCase testCase;
            if (match != null && cases.TryGetValue(match.Value.Test.Filter, out var known)) testCase = known;
            else if (match != null) testCase = JvmTestCases.Create(match.Value.Test, container);
            else testCase = JvmTestCases.CreateDynamic(e, container, project);
            var invocation = match?.Invocation == true;
            if (e.Kind == GradleTestEventKind.Started)
            {
                if (!invocation) handle.RecordStart(testCase);
                return;
            }
            if (match != null) reported.Add(match.Value.Test.Filter);
            var result = new TestResult(testCase)
            {
                Outcome = e.Outcome switch { GradleTestOutcome.Passed => TestOutcome.Passed, GradleTestOutcome.Failed => TestOutcome.Failed, GradleTestOutcome.Skipped => TestOutcome.Skipped, _ => TestOutcome.None },
                Duration = e.Duration,
                ComputerName = Environment.MachineName,
                ErrorMessage = e.Message.Length == 0 ? null : e.Message,
                ErrorStackTrace = e.StackTrace.Length == 0 ? null : project.ToVisualStudioStackTrace(e.StackTrace),
            };
            if (e.Start.HasValue) result.StartTime = e.Start.Value;
            if (e.End.HasValue) result.EndTime = e.End.Value;
            var target = JvmTest.TargetSuffix(e.Name);
            if (invocation) result.DisplayName = e.DisplayName.Length != 0 ? e.DisplayName : e.Name;
            else if (target != null) result.DisplayName = testCase.DisplayName + " [" + target + "]";
            if (output.TryGetValue(key, out var lines)) { foreach (var line in lines) result.Messages.Add(line); output.Remove(key); }
            handle.RecordResult(result);
            if (!invocation) handle.RecordEnd(testCase, result.Outcome);
        }

        /// <summary>Asks the Visual Studio instance that started the run to attach the Kotlin debugger; null on success.</summary>
        private static async Task<string?> AttachAsync(string pipe, string projectFile, string sourceFile, int port, CancellationToken token)
        {
            if (pipe.Length == 0) return "The run settings name no Visual Studio debug pipe (the run was not started from Visual Studio's Test Explorer).";
            try
            {
                using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    await client.ConnectAsync(15000, token).ConfigureAwait(false);
                    var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    var reader = new StreamReader(client, new UTF8Encoding(false));
                    await writer.WriteLineAsync(JvmTestAdapterContract.AttachRequest(port, projectFile, sourceFile)).ConfigureAwait(false);
                    var reply = await reader.ReadLineAsync().ConfigureAwait(false);
                    return JvmTestAdapterContract.ParseReply(reply);
                }
            }
            catch (TimeoutException) { return "Visual Studio did not answer on " + pipe + "."; }
            catch (IOException e) { return e.Message; }
        }
    }
}