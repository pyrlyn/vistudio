using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Vistudio.Core;
using Vistudio.Core.Projects;
using Vistudio.Core.Testing;

internal static partial class JvmTestingTests
{
    private static XElement Item(string kind, string include, params (string, string)[] values) =>
        new XElement(kind, new XAttribute("Include", include), values.Select(v => new XElement(v.Item1, v.Item2)));

    /// <summary>A JVM module :app and a Multiplatform module :kmp (jvm, js, mingwX64), imported.</summary>
    private static JvmTestProject Imported(string root)
    {
        var folder = Path.Combine(root, "testing project");
        string Src(string module, string set, string language = "kotlin") => Path.Combine(folder, module, "src", set, language);
        void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        Write(Path.Combine(folder, "gradlew.bat"), "@echo off\r\n");
        Write(Path.Combine(Src("app", "test"), "calc", "CalcTest.kt"), "package calc\nimport org.junit.jupiter.api.Test\nclass CalcTest { @Test fun adds() {} }\n");
        Write(Path.Combine(Src("app", "test", "java"), "calc", "JTest.java"), "package calc;\nimport org.junit.jupiter.api.Test;\nclass JTest { @Test void j() {} }\n");
        Write(Path.Combine(Src("app", "main"), "calc", "Calc.kt"), "package calc\nclass Calc { @Test fun notATestRoot() {} }\n");
        Write(Path.Combine(Src("kmp", "commonTest"), "s", "CommonTest.kt"), "package s\nimport kotlin.test.Test\nclass CommonTest { @Test fun everywhere() {} }\n");
        Write(Path.Combine(Src("kmp", "jvmTest"), "s", "JvmOnlyTest.kt"), "package s\nimport kotlin.test.Test\nclass JvmOnlyTest { @Test fun jvm() {} }\n");
        Write(Path.Combine(Src("kmp", "jsTest"), "s", "JsOnlyTest.kt"), "package s\nimport kotlin.test.Test\nclass JsOnlyTest { @Test fun js() {} }\n");
        XElement Target(string name, string platform) => Item("Target", name, ("Module", ":kmp"), ("Platform", platform), ("Compilations", "main test"),
            ("SourceSets", name + "Main " + name + "Test"), ("MainSourceSets", "commonMain " + name + "Main"), ("Configurations", name + "RuntimeClasspath"),
            ("BuildTasks", ":kmp:" + name + "MainClasses"), ("TestTasks", ":kmp:" + name + "Test"), ("RunTasks", ""));
        var roots = new[] { ("app", "main", "kotlin"), ("app", "test", "kotlin"), ("app", "test", "java"), ("kmp", "commonTest", "kotlin"), ("kmp", "jvmTest", "kotlin"), ("kmp", "jsTest", "kotlin"), ("kmp", "mingwX64Test", "kotlin") };
        var configurations = new[] { "jvmRuntimeClasspath", "jsRuntimeClasspath", "mingwX64RuntimeClasspath" };
        var model = new XElement("GradleModel", new XAttribute("SchemaVersion", "1"), new XAttribute("Complete", "true"),
            new XAttribute("RootDirectory", folder), new XAttribute("GradleVersion", "8.14.7"), new XAttribute("JavaVersion", "11"), new XAttribute("JavaHome", "jdk"),
            Item("Module", ":", ("Name", "root"), ("Path", folder), ("BuildFile", Path.Combine(folder, "build.gradle.kts"))),
            Item("Module", ":app", ("Name", "app"), ("Path", Path.Combine(folder, "app")), ("BuildFile", Path.Combine(folder, "app", "build.gradle.kts"))),
            Item("Module", ":kmp", ("Name", "kmp"), ("Path", Path.Combine(folder, "kmp")), ("BuildFile", Path.Combine(folder, "kmp", "build.gradle.kts"))),
            configurations.Select(c => Item("Configuration", c, ("Module", ":kmp"), ("Status", "Resolved"))),
            roots.Select(r => Item("SourceRoot", Src(r.Item1, r.Item2, r.Item3), ("Module", ":" + r.Item1), ("SourceSet", r.Item2), ("Kind", "Sources"), ("Exists", Directory.Exists(Src(r.Item1, r.Item2, r.Item3)) ? "true" : "false"))),
            Item("KotlinSourceSet", "commonTest", ("Module", ":kmp"), ("DependsOn", ""), ("Targets", "js jvm mingwX64")),
            Item("KotlinSourceSet", "jvmTest", ("Module", ":kmp"), ("DependsOn", "commonTest"), ("Targets", "jvm")),
            Item("KotlinSourceSet", "jsTest", ("Module", ":kmp"), ("DependsOn", "commonTest"), ("Targets", "js")),
            Target("jvm", "JVM"), Target("js", "JS"), Target("mingwX64", "Native"));
        Directory.CreateDirectory(root);
        var modelPath = Path.Combine(root, "testing-model.xml");
        model.Save(modelPath);
        var project = KotlinProjectFile.Create(folder, new KotlinSettings());
        project.ApplyImport(GradleProjectModel.Load(modelPath, folder));
        project.Save();
        return JvmTestProject.Load(KotlinProjectFile.Load(project.FilePath));
    }

    private static void Projects(string root, Action<bool, string> check)
    {
        var project = Imported(root);
        var folder = project.GradleRoot;
        check(project.Imported && project.TestRoots().Count == 5 && project.TestRoots().All(r => !r.Contains(Path.DirectorySeparatorChar + "main" + Path.DirectorySeparatorChar)),
            "Imported test roots exclude main source sets and missing folders: " + string.Join(", ", project.TestRoots()));
        var discovered = project.Discover();
        check(discovered.Where(t => !t.IsClass).Select(t => t.Filter).OrderBy(f => f).SequenceEqual(new[] { "calc.CalcTest.adds", "calc.JTest.j", "s.CommonTest.everywhere", "s.JsOnlyTest.js", "s.JvmOnlyTest.jvm" }),
            "Discovery scans Kotlin and Java test roots only");
        string Tasks(string relative) => string.Join(" ", project.TasksFor(Path.Combine(folder, relative)).Select(t => t.Path + (t.IsJvm ? "" : "*")));
        check(Tasks(@"app\src\test\kotlin\calc\CalcTest.kt") == ":app:test" && Tasks(@"app\src\test\java\calc\JTest.java") == ":app:test", "JVM module: <module>:test");
        check(Tasks(@"kmp\src\commonTest\kotlin\s\CommonTest.kt") == ":kmp:jvmTest :kmp:jsTest* :kmp:mingwX64Test*", "commonTest runs on every target (non-JVM marked): " + Tasks(@"kmp\src\commonTest\kotlin\s\CommonTest.kt"));
        check(Tasks(@"kmp\src\jvmTest\kotlin\s\JvmOnlyTest.kt") == ":kmp:jvmTest" && Tasks(@"kmp\src\jsTest\kotlin\s\JsOnlyTest.kt") == ":kmp:jsTest*", "Target source sets run on their target");
        check(Tasks(@"app\src\main\kotlin\calc\Calc.kt") == "" && Tasks(@"elsewhere\X.kt") == "", "Main sources and files outside the project have no test task");
        var source = project.ResolveSource("calc.CalcTest", "CalcTest.kt");
        check(source == Path.Combine(folder, @"app\src\test\kotlin\calc\CalcTest.kt"), "Stack frame source by package folder");
        var stack = project.ToVisualStudioStackTrace("org.opentest4j.AssertionFailedError: no\r\n\tat org.junit.Assert.fail(Assert.java:89)\r\n\tat app//calc.CalcTest.adds(CalcTest.kt:3)\r\n\tat java.base/java.lang.Thread.run(Thread.java:1583)\r\n");
        check(stack.Contains("at calc.CalcTest.adds() in " + source + ":line 3") && stack.Contains("at org.junit.Assert.fail(Assert.java:89)") &&
            stack.Contains("at java.base/java.lang.Thread.run(Thread.java:1583)"), "Project frames (with the app// loader prefix) become clickable, library frames stay");

        check(project.FirstSourceFrame("x\n\tat org.junit.Assert.fail(Assert.java:89)\n\tat app//calc.CalcTest.adds(CalcTest.kt:3)\n") is var frame && frame?.Path == source && frame?.Line == 3 &&
            project.FirstSourceFrame("no frames") == null, "First frame in the project's sources");

        var plain = Path.Combine(root, "plain gradle");
        Directory.CreateDirectory(Path.Combine(plain, "src", "test", "kotlin"));
        Directory.CreateDirectory(Path.Combine(plain, "src", "integrationTest", "java"));
        Directory.CreateDirectory(Path.Combine(plain, "src", "testFixtures", "kotlin"));
        Directory.CreateDirectory(Path.Combine(plain, "src", "main", "kotlin"));
        var convention = JvmTestProject.ForGradleRoot(plain);
        check(!convention.Imported && convention.TestRoots().Count == 2 && convention.TasksFor(Path.Combine(plain, @"src\integrationTest\java\A.java")).Single().Path == ":integrationTest" &&
            convention.TasksFor(Path.Combine(plain, @"src\test\kotlin\A.kt")).Single().Path == ":test", "Convention fallback: src/test and suites, not testFixtures");
        check(JvmTestProject.IsTestSourceSet("test") && JvmTestProject.IsTestSourceSet("jvmTest") && JvmTestProject.IsTestSourceSet("integrationTest") && JvmTestProject.IsTestSourceSet("testIntegration") &&
            !JvmTestProject.IsTestSourceSet("main") && !JvmTestProject.IsTestSourceSet("testFixtures") && !JvmTestProject.IsTestSourceSet("latest"), "Test source set names");
    }

    private static void Plans(string root, Action<bool, string> check)
    {
        var project = Imported(Path.Combine(root, "plans"));
        var tests = JvmTestScanner.TestCases(project.Discover());
        JvmTest T(string method) => tests.Single(t => t.Method == method);
        var run = JvmTestPlan.Create(project, tests, debug: false);
        check(run.Groups.Count == 1 && run.NotRun.Count == 0 && string.Join(" ", run.Groups[0].Tasks.Select(t => t.Path)) == ":app:test :kmp:jsTest :kmp:jvmTest :kmp:mingwX64Test",
            "A run is one Gradle invocation with every needed task");
        check(run.Groups[0].Filters.SequenceEqual(new[] { "calc.CalcTest.adds", "calc.JTest.j", "s.CommonTest.everywhere", "s.JsOnlyTest.js", "s.JvmOnlyTest.jvm" }), "Filters per selected test");
        var all = JvmTestPlan.Create(project, tests, debug: false, all: true);
        check(all.Groups.Single().Filters.Count == 0 && all.Groups.Single().Tests.Count == 0, "Run all has no filters");
        var debug = JvmTestPlan.Create(project, tests, debug: true);
        check(debug.Groups.Count == 2 && debug.Groups.All(g => g.Debug && g.Tasks.Count == 1 && g.Tasks[0].IsJvm) &&
            debug.Groups[0].Tasks[0].Path == ":app:test" && debug.Groups[1].Tasks[0].Path == ":kmp:jvmTest", "Debug: one invocation per JVM test task");
        check(debug.Groups[1].Filters.SequenceEqual(new[] { "s.CommonTest.everywhere", "s.JvmOnlyTest.jvm" }), "A common test is debugged on the JVM target");
        check(debug.NotRun.Count == 1 && debug.NotRun[0].Key.Method == "js" && debug.NotRun[0].Value.Contains("JVM tests only") && debug.NotRun[0].Value.Contains(":kmp:jsTest"),
            "A JS-only test cannot be debugged and says why");
        var orphan = new JvmTest(Path.Combine(root, "nowhere", "X.kt"), 1, "X", "x", "x", JvmTestFramework.JUnit5, false);
        var none = JvmTestPlan.Create(project, new[] { orphan }, debug: false);
        check(none.Groups.Count == 0 && none.NotRun.Single().Value.Contains("Import the Gradle model"), "A test without a task is reported, not run");

        var spec = new JvmTest("S.kt", 1, "s.Spec", "adds numbers", "adds numbers", JvmTestFramework.Kotest, false);
        var cls = new JvmTest("C.kt", 1, "c.C", null, "C", JvmTestFramework.JUnit5, false);
        var member = new JvmTest("C.kt", 2, "c.C", "m", "m", JvmTestFramework.JUnit5, false);
        check(JvmTestPlan.Filters(new[] { spec, cls, member }).SequenceEqual(new[] { "c.C", "s.Spec" }), "Kotest tests run by spec; a class filter covers its methods");
        var many = Enumerable.Range(0, JvmTestPlan.MaxFilters + 1).Select(i => new JvmTest("M.kt", i, "m.C" + (i % 3), "t" + i, "t" + i, JvmTestFramework.JUnit5, false)).ToList();
        check(JvmTestPlan.Filters(many).SequenceEqual(new[] { "m.C0", "m.C1", "m.C2" }), "Large selections collapse to class filters");

        var matcher = new JvmTestResultMatcher(new[] { T("adds"), spec, new JvmTest("D.kt", 1, "s.Described", null, "Described", JvmTestFramework.Kotest, false),
            new JvmTest("P.kt", 1, "calc.CalcTest", "parses", "parses", JvmTestFramework.JUnit5, false) });
        GradleTestEvent Event(string cls2, string name, string parentClass = "", string parentName = "") =>
            GradleTestProtocol.Parse(Line("finished", ":app:test", cls2, name, name, parentClass, parentName, "SUCCESS", 1, 2, "", ""))!;
        check(matcher.Match(Event("calc.CalcTest", "adds()")) is var m1 && m1?.Test.Method == "adds" && !m1.Value.Invocation, "Direct match with JUnit 5 parentheses");
        check(matcher.Match(Event("calc.CalcTest", "[2] 5", "calc.CalcTest", "parses(int)")) is var m2 && m2?.Test.Method == "parses" && m2.Value.Invocation, "Parameterized invocation maps to its method");
        check(matcher.Match(Event("calc.CalcTest", "parses(int)[3]", "calc.CalcTest", "parses(int)")) is var m4 && m4?.Test.Method == "parses" && m4.Value.Invocation, "Gradle-named invocation parses(int)[3] is an invocation");
        check(matcher.Match(Event("s.Spec", "adds numbers"))?.Test == spec, "Kotest test maps to the listed test");
        check(matcher.Match(Event("s.Described", "b")) is var m3 && m3?.Test.ClassName == "s.Described" && m3.Value.Invocation, "Tests of a spec listed as a whole map to the spec");
        check(matcher.Match(Event("calc.CalcTest", "unknown()")) == null && matcher.Match(Event("x.Y", "adds()")) == null, "Unlisted tests are new tests");
    }

    private static void Commands(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "test command");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "gradlew.bat"), "@echo off\r\n");
        var script = Path.Combine(folder, "TestRun.gradle");
        File.WriteAllText(script, "// test");
        var start = GradleCommand.CreateTest(folder, "", script, new[] { ":app:test", ":kmp:jvmTest" }, new[] { "calc.CalcTest.adds", "calc.CalcTest.with spaces", "calc.CalcTest.adds" }, null);
        check(start.Arguments.Contains("--init-script \"" + script + "\" --continue :app:test :kmp:jvmTest") && start.Arguments.Contains("--no-configuration-cache"),
            "Test command: init script, --continue and tasks: " + start.Arguments);
        check(start.EnvironmentVariables["VISTUDIO_TEST_FILTERS"] == "calc.CalcTest.adds\ncalc.CalcTest.with spaces" && start.EnvironmentVariables["VISTUDIO_TEST_DEBUG_PORT"] == "",
            "Filters travel in the environment, deduplicated; no debug port");
        check(!start.Arguments.Contains("with spaces"), "Test names never reach the command line");
        var debug = GradleCommand.CreateTest(folder, "", script, new[] { ":test" }, Array.Empty<string>(), 5005);
        check(debug.EnvironmentVariables["VISTUDIO_TEST_DEBUG_PORT"] == "5005" && debug.EnvironmentVariables["VISTUDIO_TEST_FILTERS"] == "", "Debug port in the environment");
        var rejected = 0;
        foreach (var action in new Action[]
        {
            () => GradleCommand.CreateTest(folder, "", script, new[] { "test & whoami" }, Array.Empty<string>(), null),
            () => GradleCommand.CreateTest(folder, "", script, new[] { ":test" }, new[] { "a\u0007b" }, null),
            () => GradleCommand.CreateTest(folder, "", script, new[] { ":test" }, Array.Empty<string>(), 70000),
            () => GradleCommand.CreateTest(folder, "", script, new[] { ":test" }, new[] { new string('a', 30001) }, null),
        })
        {
            try { action(); } catch (ArgumentException) { rejected++; }
        }
        check(rejected == 4, "Invalid tasks, control characters, ports and oversized filters are rejected");
        var port = JvmTestRunner.FreePort();
        check(port > 0 && port < 65536, "Free port");

        // Regression: an exception in a handler (VSTest rejects empty messages) stopped reading Gradle's output, and Gradle
        // then blocked on a full pipe forever. The fake wrapper prints an event, an empty line and 3000 more lines.
        var tab = "\t";
        File.WriteAllText(Path.Combine(folder, "gradlew.bat"), "@echo off\r\necho VISTUDIO_TEST" + tab + "started" + tab + ":test" + tab + "c.T" + tab + "a()" + tab + "a()" + tab + tab + tab + tab + "0" + tab + "0" + tab + tab + "\r\n" +
            "echo.\r\nfor /L %%i in (1,1,3000) do echo line %%i of filler output to fill the pipe buffer\r\necho done\r\nexit /b 3\r\n");
        var lines = new List<string>();
        var events = 0;
        var exit = JvmTestRunner.RunAsync(GradleCommand.CreateTest(folder, "", script, new[] { ":test" }, Array.Empty<string>(), null),
            line => { if (line.Length == 0) throw new ArgumentException("empty"); lock (lines) lines.Add(line); },
            e => { events++; throw new InvalidOperationException("handler failure"); }, null, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
        check(exit == 3 && events == 1 && lines.Contains("done") && lines.Count(l => l.StartsWith("Vistudio test run: cannot handle", StringComparison.Ordinal)) == 2,
            "Handler exceptions are logged and reading continues to the end (exit " + exit + ", " + lines.Count + " lines)");
    }
}