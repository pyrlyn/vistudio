using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vistudio.Core.Testing;

internal static partial class JvmTestingTests
{
    /// <summary>
    /// Real Gradle run of samples/kotlin-tests through Build/TestRun.gradle: run all, a filtered run, and a debug run
    /// whose suspended test JVM is resumed by a minimal JDWP client (handshake + VirtualMachine.Resume).
    /// </summary>
    public static async Task<int> RunIntegrationAsync(string sample, string script, string javaHome)
    {
        var assertions = 0;
        var failures = new List<string>();
        void Check(bool condition, string message) { assertions++; if (!condition) failures.Add(message); Console.WriteLine((condition ? "ok   " : "FAIL ") + message); }
        var log = new StringBuilder();
        var project = JvmTestProject.ForGradleRoot(sample);
        var cases = JvmTestScanner.TestCases(project.Discover());
        Console.WriteLine("Discovered: " + string.Join(", ", cases.Select(c => c.Filter)));
        Check(cases.Count == 12, "12 test cases discovered in samples/kotlin-tests (found " + cases.Count + ")");
        Check(cases.Any(c => c.Framework == JvmTestFramework.JUnit4) && cases.Any(c => c.Framework == JvmTestFramework.KotlinTest) && cases.Any(c => c.Framework == JvmTestFramework.Kotest) &&
            cases.Any(c => c.Path.EndsWith(".java", StringComparison.Ordinal)), "All four frameworks and Java are discovered");

        async Task<(int Exit, List<GradleTestEvent> Events)> Run(JvmTestRunGroup group, Func<int, Task>? debugger = null)
        {
            var events = new ConcurrentQueue<GradleTestEvent>();
            int? port = group.Debug ? JvmTestRunner.FreePort() : (int?)null;
            var start = JvmTestRunner.Command(project, javaHome, script, group, port);
            Task? attached = null;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20)))
            {
                var exit = await JvmTestRunner.RunAsync(start, line => { lock (log) log.AppendLine(line); }, events.Enqueue,
                    p => attached = debugger?.Invoke(p), timeout.Token);
                if (attached != null) await attached;
                return (exit, events.ToList());
            }
        }

        var all = await Run(JvmTestPlan.Create(project, cases, debug: false, all: true).Groups.Single());
        var finished = all.Events.Where(e => e.Kind == GradleTestEventKind.Finished).ToList();
        Console.WriteLine("Finished: " + string.Join("; ", finished.Select(e => e.ClassName + " | " + e.Name + " | " + e.ParentName + " | " + e.Outcome)));
        GradleTestEvent? Result(string cls, string name) => finished.FirstOrDefault(e => e.ClassName == cls && JvmTest.NormalizeMethodName(e.Name) == name);
        Check(all.Exit == 0, "Gradle exit 0 although a test fails (ignoreFailures): " + all.Exit);
        Check(Result("calc.JUnit5CalculatorTest", "addsNumbers")?.Outcome == GradleTestOutcome.Passed, "JUnit 5 test passed");
        var failed = Result("calc.JUnit5CalculatorTest", "failsOnPurpose");
        Check(failed?.Outcome == GradleTestOutcome.Failed && failed.Message.Contains("should be 4") && failed.StackTrace.Contains("JUnit5CalculatorTest.kt:"), "Failure message and stack trace");
        var clickable = project.ToVisualStudioStackTrace(failed?.StackTrace ?? "");
        Check(clickable.Contains(" in " + Path.Combine(Path.GetFullPath(sample), @"src\test\kotlin\calc\JUnit5CalculatorTest.kt") + ":line "), "Stack trace frame points at the test source");
        Check(Result("calc.JUnit5CalculatorTest", "skippedOnPurpose")?.Outcome == GradleTestOutcome.Skipped, "@Disabled test skipped");
        Check(finished.Count(e => e.ClassName == "calc.JUnit5CalculatorTest" && e.ParentName.StartsWith("parsesNumbers", StringComparison.Ordinal) && e.Outcome == GradleTestOutcome.Passed) == 3,
            "Three parameterized invocations with their parent method");
        Check(Result("calc.JUnit5CalculatorTest$Division", "dividesEvenly")?.Outcome == GradleTestOutcome.Passed, "@Nested test passed under the binary class name");
        Check(Result("calc.JUnit5CalculatorTest", "divisionByZero")?.DisplayName == "division by zero throws", "Display name reported");
        Check(Result("calc.JUnit4CalculatorTest", "addsNegativeNumbers")?.Outcome == GradleTestOutcome.Passed && Result("calc.JUnit4CalculatorTest", "ignoredOnPurpose")?.Outcome == GradleTestOutcome.Skipped,
            "JUnit 4 passed and ignored");
        Check(Result("calc.KotlinTestCalculatorTest", "adds with kotlin test")?.Outcome == GradleTestOutcome.Passed, "kotlin.test test with spaces passed");
        Check(Result("calc.CalculatorSpec", "adds in a Kotest spec")?.Outcome == GradleTestOutcome.Passed && Result("calc.CalculatorSpec", "parses in a Kotest spec")?.Outcome == GradleTestOutcome.Passed,
            "Kotest tests passed");
        Check(Result("calc.JavaCalculatorTest", "addsFromJava")?.Outcome == GradleTestOutcome.Passed, "Java test passed");
        Check(all.Events.Any(e => e.Kind == GradleTestEventKind.Output && e.Text == "2 + 3 = 5" && JvmTest.NormalizeMethodName(e.Name) == "addsNumbers"), "Test output captured per test");
        var matcher = new JvmTestResultMatcher(cases);
        var unmatched = finished.Where(e => matcher.Match(e) == null).Select(e => e.ClassName + " " + e.Name).ToList();
        Check(unmatched.Count == 0, "Every reported result maps to a discovered test: " + string.Join("; ", unmatched));
        Check(finished.Where(e => e.ParentName.StartsWith("parsesNumbers", StringComparison.Ordinal)).All(e => matcher.Match(e) is var m && m?.Test.Method == "parsesNumbers" && m.Value.Invocation),
            "Parameterized invocations map to their method as invocations");

        var selected = cases.Where(c => c.Method == "addsNumbers" || c.Method == "adds with kotlin test").ToList();
        var filtered = await Run(JvmTestPlan.Create(project, selected, debug: false).Groups.Single());
        var filteredNames = filtered.Events.Where(e => e.Kind == GradleTestEventKind.Finished).Select(e => JvmTest.NormalizeMethodName(e.Name)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Check(filtered.Exit == 0 && filteredNames.SequenceEqual(new[] { "adds with kotlin test", "addsNumbers" }), "Filtered run reports only the selected tests: " + string.Join(", ", filteredNames));

        var resumed = false;
        var debugGroup = JvmTestPlan.Create(project, cases.Where(c => c.Method == "addsNumbers").ToList(), debug: true).Groups.Single();
        var debugged = await Run(debugGroup, async port =>
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync("127.0.0.1", port);
                var stream = client.GetStream();
                var handshake = Encoding.ASCII.GetBytes("JDWP-Handshake");
                await stream.WriteAsync(handshake, 0, handshake.Length);
                var reply = new byte[handshake.Length];
                var read = 0;
                while (read < reply.Length) { var n = await stream.ReadAsync(reply, read, reply.Length - read); if (n == 0) break; read += n; }
                // VirtualMachine (1) / Resume (9): length 11, id 1, flags 0.
                var resume = new byte[] { 0, 0, 0, 11, 0, 0, 0, 1, 0, 1, 9 };
                await stream.WriteAsync(resume, 0, resume.Length);
                resumed = Encoding.ASCII.GetString(reply, 0, read) == "JDWP-Handshake";
                await Task.Delay(3000);
            }
        });
        Check(resumed, "Debug run: the test JVM waited for a debugger on the chosen port and accepted a JDWP handshake");
        Check(debugged.Events.Any(e => e.Kind == GradleTestEventKind.Debug) &&
            debugged.Events.Any(e => e.Kind == GradleTestEventKind.Finished && JvmTest.NormalizeMethodName(e.Name) == "addsNumbers" && e.Outcome == GradleTestOutcome.Passed),
            "Debug run: debug marker printed and the test passed after resume");
        var output = Path.Combine(Path.GetTempPath(), "vistudio-kotlin-tests.log");
        File.WriteAllText(output, log.ToString());
        Console.WriteLine((failures.Count == 0 ? "PASS: " : "FAIL: " + failures.Count + " of ") + assertions + " checks (real Gradle test runs). Gradle output: " + output);
        return failures.Count == 0 ? 0 : 1;
    }
}