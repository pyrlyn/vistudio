using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Vistudio.Core.Testing
{
    /// <summary>One Gradle invocation of a test run: test tasks, filters, and whether the JVM fork waits for a debugger.</summary>
    public sealed class JvmTestRunGroup
    {
        public JvmTestRunGroup(IReadOnlyList<JvmTestTask> tasks, IReadOnlyList<string> filters, bool debug, IReadOnlyList<JvmTest> tests)
        { Tasks = tasks; Filters = filters; Debug = debug; Tests = tests; }
        public IReadOnlyList<JvmTestTask> Tasks { get; }
        /// <summary>Gradle test filters; empty runs every test of the tasks.</summary>
        public IReadOnlyList<string> Filters { get; }
        public bool Debug { get; }
        /// <summary>The selected tests this invocation runs (empty for "run all").</summary>
        public IReadOnlyList<JvmTest> Tests { get; }
    }

    /// <summary>
    /// Which Gradle invocations run a selection of tests. A run is one invocation with every needed test task. A debug
    /// run is one invocation per JVM test task (each JVM fork waits for the debugger on its own port); Kotlin/JS, Wasm
    /// and Native tests cannot be debugged and are reported instead of run.
    /// </summary>
    public sealed class JvmTestPlan
    {
        /// <summary>Above this many filters, tests are selected by class instead (a Gradle filter list has a practical size limit).</summary>
        public const int MaxFilters = 200;

        private JvmTestPlan(IReadOnlyList<JvmTestRunGroup> groups, IReadOnlyList<KeyValuePair<JvmTest, string>> notRun)
        { Groups = groups; NotRun = notRun; }

        public IReadOnlyList<JvmTestRunGroup> Groups { get; }
        /// <summary>Selected tests that this plan does not run, with the reason (no test task, or debugging a non-JVM test).</summary>
        public IReadOnlyList<KeyValuePair<JvmTest, string>> NotRun { get; }

        public static string DebugNotSupported(JvmTest test, IEnumerable<JvmTestTask> tasks) =>
            "Debugging is supported for JVM tests only; " + test.FullyQualifiedName + " runs in " + string.Join(", ", tasks.Select(t => t.Path)) +
            ". Run it without debugging.";

        /// <summary>A plan for <paramref name="tests"/>; <paramref name="all"/> runs every test of the tasks without filters.</summary>
        public static JvmTestPlan Create(JvmTestProject project, IReadOnlyList<JvmTest> tests, bool debug, bool all = false)
        {
            var notRun = new List<KeyValuePair<JvmTest, string>>();
            var tasksOf = new Dictionary<JvmTest, IReadOnlyList<JvmTestTask>>();
            var byFile = new Dictionary<string, IReadOnlyList<JvmTestTask>>(StringComparer.OrdinalIgnoreCase);
            foreach (var test in tests)
            {
                if (!byFile.TryGetValue(test.Path, out var tasks)) byFile[test.Path] = tasks = project.TasksFor(test.Path);
                if (tasks.Count == 0) notRun.Add(new KeyValuePair<JvmTest, string>(test, "No Gradle test task runs " + test.Path + ". Import the Gradle model of the project (Kotlin > Import Gradle Model)."));
                else tasksOf[test] = tasks;
            }
            var groups = new List<JvmTestRunGroup>();
            if (!debug)
            {
                var runnable = tasksOf.Keys.ToList();
                if (runnable.Count != 0)
                    groups.Add(new JvmTestRunGroup(tasksOf.Values.SelectMany(t => t).GroupBy(t => t.Path).Select(g => g.First()).OrderBy(t => t.Path, StringComparer.Ordinal).ToList(),
                        all ? Array.Empty<string>() : Filters(runnable), debug: false, all ? Array.Empty<JvmTest>() : runnable));
            }
            else
            {
                foreach (var entry in tasksOf.Where(e => !e.Value.Any(t => t.IsJvm)))
                    notRun.Add(new KeyValuePair<JvmTest, string>(entry.Key, DebugNotSupported(entry.Key, entry.Value)));
                foreach (var task in tasksOf.Values.SelectMany(t => t).Where(t => t.IsJvm).GroupBy(t => t.Path).Select(g => g.First()).OrderBy(t => t.Path, StringComparer.Ordinal))
                {
                    var selected = tasksOf.Where(e => e.Value.Any(t => t.Path == task.Path)).Select(e => e.Key).ToList();
                    groups.Add(new JvmTestRunGroup(new[] { task }, all ? Array.Empty<string>() : Filters(selected), debug: true, all ? Array.Empty<JvmTest>() : selected));
                }
            }
            return new JvmTestPlan(groups, notRun);
        }

        /// <summary>
        /// Gradle filters for a selection: the test itself, or its class for Kotest tests (Kotest runs a spec's tests
        /// together) and for selections larger than <see cref="MaxFilters"/>.
        /// </summary>
        public static IReadOnlyList<string> Filters(IEnumerable<JvmTest> tests)
        {
            var list = tests.ToList();
            var filters = list.Select(t => t.Framework == JvmTestFramework.Kotest ? t.ClassName : t.Filter).Distinct(StringComparer.Ordinal).ToList();
            if (filters.Count > MaxFilters) filters = list.Select(t => t.ClassName).Distinct(StringComparer.Ordinal).ToList();
            // A class filter already selects its methods.
            var classes = new HashSet<string>(list.Where(t => t.IsClass || t.Framework == JvmTestFramework.Kotest).Select(t => t.ClassName), StringComparer.Ordinal);
            return filters.Where(f => classes.Contains(f) || !classes.Any(c => f.StartsWith(c + ".", StringComparison.Ordinal))).OrderBy(f => f, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Maps Gradle test events to discovered tests.</summary>
    public sealed class JvmTestResultMatcher
    {
        private readonly Dictionary<string, JvmTest> byFilter = new Dictionary<string, JvmTest>(StringComparer.Ordinal);
        private readonly Dictionary<string, JvmTest> classLevel = new Dictionary<string, JvmTest>(StringComparer.Ordinal);

        public JvmTestResultMatcher(IEnumerable<JvmTest> tests)
        {
            foreach (var test in tests)
            {
                if (test.IsClass) { if (!classLevel.ContainsKey(test.ClassName)) classLevel[test.ClassName] = test; }
                else if (!byFilter.ContainsKey(test.Filter)) byFilter[test.Filter] = test;
            }
        }

        /// <summary>
        /// The discovered test an event belongs to. <c>Invocation</c> is true when the event is one run of it (a
        /// parameterized invocation, a repetition, a dynamic test, or a test of a Kotest spec listed as a whole).
        /// Null when the event is a test nobody listed (it is reported as a new test).
        /// </summary>
        public (JvmTest Test, bool Invocation)? Match(GradleTestEvent e)
        {
            var name = JvmTest.NormalizeMethodName(e.Name);
            // Gradle names parameterized invocations "parse(String)[1]": they normalize to the method and have it as parent.
            if (byFilter.TryGetValue(e.ClassName + "." + name, out var test)) return (test, e.ParentName.Length != 0);
            if (e.ParentName.Length != 0)
            {
                var parentClass = e.ParentClassName.Length != 0 ? e.ParentClassName : e.ClassName;
                if (byFilter.TryGetValue(parentClass + "." + JvmTest.NormalizeMethodName(e.ParentName), out test)) return (test, true);
            }
            if (classLevel.TryGetValue(e.ClassName, out test) && test.Framework == JvmTestFramework.Kotest) return (test, true);
            return null;
        }
    }

    /// <summary>Runs one <see cref="JvmTestRunGroup"/> through Gradle and reports its structured events.</summary>
    public static class JvmTestRunner
    {
        /// <summary>A free local TCP port for the JVM test fork's JDWP server.</summary>
        public static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }

        public static ProcessStartInfo Command(JvmTestProject project, string javaHome, string script, JvmTestRunGroup group, int? debugPort) =>
            GradleCommand.CreateTest(project.GradleRoot, javaHome, script, group.Tasks.Select(t => t.Path), group.Filters, group.Debug ? debugPort : null);

        /// <summary>
        /// Runs the command; protocol lines go to <paramref name="onEvent"/>, everything else to <paramref name="log"/>.
        /// <paramref name="onDebuggerListening"/> receives the port once the JVM test fork waits for a debugger.
        /// Returns Gradle's exit code (test failures do not fail the build: <c>ignoreFailures</c> is set).
        /// </summary>
        public static Task<int> RunAsync(ProcessStartInfo start, Action<string> log, Action<GradleTestEvent> onEvent, Action<int>? onDebuggerListening, CancellationToken token)
        {
            var listening = 0;
            return OwnedProcess.RunAsync(start, line =>
            {
                // A failing handler must not stop reading: Gradle would block on a full output pipe and never exit.
                try
                {
                    var parsed = GradleTestProtocol.Parse(line);
                    if (parsed != null) { onEvent(parsed); return; }
                    if (GradleTestProtocol.IsProtocolLine(line)) return;
                    log(line);
                    var port = GradleTestProtocol.ListeningPort(line);
                    if (port.HasValue && onDebuggerListening != null && Interlocked.Exchange(ref listening, 1) == 0) onDebuggerListening(port.Value);
                }
                catch (Exception e)
                {
                    try { log("Vistudio test run: cannot handle a Gradle output line (" + e.GetType().Name + ": " + e.Message + "): " + line); }
                    catch (Exception) { }
                }
            }, token);
        }
    }
}