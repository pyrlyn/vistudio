using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Vistudio.Core;
using Vistudio.Core.CodeLens;
using Vistudio.Core.Projects;
using Vistudio.Core.Testing;

/// <summary>T34: test discovery, Gradle test tasks, run plans, the result protocol and (with --kotlin-tests) a real Gradle run.</summary>
internal static partial class JvmTestingTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        Scanner(check);
        Protocol(check);
        Projects(root, check);
        Plans(root, check);
        Commands(root, check);
    }

    private static void Scanner(Action<bool, string> check)
    {
        var junit5 = "package calc\n\nimport org.junit.jupiter.api.*\nimport org.junit.jupiter.params.ParameterizedTest\n\n" +
            "class CalcTest {\n" +
            "    @Test fun adds() {}\n" +
            "    @Test\n    @DisplayName(\"divides \\\"evenly\\\"\")\n    fun divides() {}\n" +
            "    // @Test fun commented() {}\n" +
            "    @Disabled @Test fun skipped() {}\n" +
            "    @ParameterizedTest @ValueSource(ints = [1, 2]) fun parses(x: Int) {}\n" +
            "    fun helper() { val s = \"@Test fun notATest() {}\" }\n" +
            "    @Test fun `with spaces`() {}\n" +
            "    @Nested inner class Inner { @Test fun deep() {} }\n" +
            "    private fun local() { @Test fun localTest() {} }\n" +
            "}\n";
        var tests = JvmTestScanner.Scan(@"C:\p\src\test\kotlin\calc\CalcTest.kt", junit5);
        var names = tests.Select(t => t.Filter).ToList();
        check(names.SequenceEqual(new[] { "calc.CalcTest", "calc.CalcTest.adds", "calc.CalcTest.divides", "calc.CalcTest.skipped", "calc.CalcTest.parses",
            "calc.CalcTest.with spaces", "calc.CalcTest$Inner", "calc.CalcTest$Inner.deep" }), "JUnit 5 tests, nested class, backticks; comments, strings, helpers and locals ignored: " + string.Join(", ", names));
        check(tests.All(t => t.Framework == JvmTestFramework.JUnit5), "JUnit 5 framework from imports and annotations");
        check(tests.Single(t => t.Method == "divides").DisplayName == "divides \"evenly\"" && tests.Single(t => t.Method == "divides").Line == 10, "@DisplayName and 1-based line of the name");
        check(tests.Single(t => t.Method == "skipped").Ignored && !tests.Single(t => t.Method == "adds").Ignored, "@Disabled marks ignored");
        check(tests.Single(t => t.Method == "deep").FullyQualifiedName == "calc.CalcTest.Inner.deep" && tests.Single(t => t.Method == "deep").ClassName == "calc.CalcTest$Inner",
            "Nested classes: $ in the Gradle filter, dots in the readable name");
        check(JvmTestScanner.TestCases(tests).All(t => !t.IsClass) && JvmTestScanner.TestCases(tests).Count == 6, "Test classes are tree folders, not test cases");

        var junit4 = "package calc\nimport org.junit.Test\nimport org.junit.Ignore\nclass Old { @Test fun a() {}\n @Ignore @Test fun b() {} }\n";
        var old = JvmTestScanner.Scan("Old.kt", junit4);
        check(old.Where(t => !t.IsClass).All(t => t.Framework == JvmTestFramework.JUnit4) && old.Single(t => t.Method == "b").Ignored, "JUnit 4 from org.junit.Test, @Ignore");
        var kt = "package k\nimport kotlin.test.*\nclass K {\n  @Test fun a() {}\n  @kotlin.test.Ignore @Test fun b() {}\n}\n";
        check(JvmTestScanner.Scan("K.kt", kt).Where(t => !t.IsClass).All(t => t.Framework == JvmTestFramework.KotlinTest), "kotlin.test from imports");
        var qualified = "class Q { @org.junit.jupiter.api.Test fun a() {} @org.junit.Test fun b() {} }";
        var q = JvmTestScanner.Scan("Q.kt", qualified);
        check(q.Single(t => t.Method == "a").Framework == JvmTestFramework.JUnit5 && q.Single(t => t.Method == "b").Framework == JvmTestFramework.JUnit4 && q.Single(t => t.Method == "b").ClassName == "Q",
            "Qualified annotations and the default package");
        var java = "package j;\nimport org.junit.jupiter.api.Test;\nclass JTest {\n  @Test void a() {}\n  @Test public void b() { String s = \"@Test void c() {}\"; }\n  void helper() {}\n  static class In { @Test void d() {} }\n}\n";
        var j = JvmTestScanner.Scan("JTest.java", java);
        check(j.Select(t => t.Filter).SequenceEqual(new[] { "j.JTest", "j.JTest.a", "j.JTest.b", "j.JTest$In", "j.JTest$In.d" }), "Java tests and static nested classes: " + string.Join(", ", j.Select(t => t.Filter)));

        var spec = "package s\nimport io.kotest.core.spec.style.FunSpec\n\nclass CalcSpec : FunSpec({\n    test(\"adds numbers\") { }\n    xtest(\"later\") { }\n    // test(\"commented\") { }\n})\n\nclass Other\n";
        var kotest = JvmTestScanner.Scan("CalcSpec.kt", spec);
        check(kotest.Select(t => t.Filter).SequenceEqual(new[] { "s.CalcSpec", "s.CalcSpec.adds numbers", "s.CalcSpec.later" }) && kotest.All(t => t.Framework == JvmTestFramework.Kotest),
            "Kotest FunSpec tests, xtest ignored, comments skipped, next class ends the spec: " + string.Join(", ", kotest.Select(t => t.Filter)));
        check(kotest.Single(t => t.Method == "later").Ignored && kotest.Single(t => t.Method == "adds numbers").Line == 5, "Kotest disabled test and line");
        var strings = "class S : StringSpec() {\n  init {\n    \"length\" {\n    }\n    \"size\".config(enabled = false) {\n    }\n  }\n}\n";
        check(JvmTestScanner.Scan("S.kt", strings).Select(t => t.Filter).SequenceEqual(new[] { "S", "S.length", "S.size" }), "Kotest StringSpec tests");
        var describe = "class D : DescribeSpec({\n  describe(\"a\") { it(\"b\") { } }\n})\n";
        var described = JvmTestScanner.Scan("D.kt", describe);
        check(described.Count == 1 && described[0].IsClass && JvmTestScanner.TestCases(described).Count == 1, "A spec with containers is one test case (runs as a whole)");
        check(JvmTestScanner.Scan("N.kt", "class N { fun test() {} }").Count == 0, "No annotations, no tests");

        var declarations = CodeDeclarationScanner.Scan("CalcTest.kt", junit5);
        var marked = JvmTestScanner.MarkTests("CalcTest.kt", junit5, declarations);
        check(marked.Count == declarations.Count && marked.Where(d => d.IsTest).Select(d => d.Name).SequenceEqual(new[] { "CalcTest", "adds", "divides", "skipped", "parses", "with spaces", "Inner", "deep" }),
            "MarkTests adds the Test trait to test classes and functions only");
        check(CodeLensElement.TryParse(CodeLensElement.Identifiers(marked)[1])!.Has(CodeDeclarationTraits.Test), "The Test trait survives the CodeLens identity");

        check(JvmTest.NormalizeMethodName("adds()") == "adds" && JvmTest.NormalizeMethodName("parse(String)") == "parse" && JvmTest.NormalizeMethodName("adds[js, node]") == "adds" &&
            JvmTest.NormalizeMethodName("[1] 2, 3") == "[1] 2, 3" && JvmTest.NormalizeMethodName("with spaces") == "with spaces", "Reported names normalize to method names");
        check(JvmTest.TargetSuffix("adds[js, node]") == "js, node" && JvmTest.TargetSuffix("[1] x") == null && JvmTest.TargetSuffix("adds") == null, "Target suffix");
    }

    private static string Line(params object?[] fields) => GradleTestProtocol.TestPrefix + string.Join("\t", fields.Select(f => GradleTestProtocol.Escape(f?.ToString())));

    private static void Protocol(Action<bool, string> check)
    {
        var line = Line("finished", ":app:test", "calc.CalcTest", "adds()", "adds()", "", "", "FAILURE", 1700000000000, 1700000000250, "boom\twith tab", "at a\n\tat b\\c");
        var e = GradleTestProtocol.Parse(line)!;
        check(e.Kind == GradleTestEventKind.Finished && e.Task == ":app:test" && e.ClassName == "calc.CalcTest" && e.Name == "adds()" && e.Outcome == GradleTestOutcome.Failed,
            "Finished event fields");
        check(e.Message == "boom\twith tab" && e.StackTrace == "at a\n\tat b\\c" && e.Duration == TimeSpan.FromMilliseconds(250), "Escapes round trip, duration from times");
        var started = GradleTestProtocol.Parse(Line("started", ":test", "c.T", "[1] 2", "[1] 2", "c.T", "parse(int)", "", 0, 0, "", ""))!;
        check(started.Kind == GradleTestEventKind.Started && started.ParentName == "parse(int)" && started.Outcome == GradleTestOutcome.None && started.Start == null, "Started event with a parent");
        var output = GradleTestProtocol.Parse(GradleTestProtocol.OutputPrefix + ":test\tc.T\tadds()\tStdOut\tline\\none")!;
        check(output.Kind == GradleTestEventKind.Output && output.Stream == "StdOut" && output.Text == "line\none", "Output event");
        var debug = GradleTestProtocol.Parse(GradleTestProtocol.DebugPrefix + ":app:test\t5005")!;
        check(debug.Kind == GradleTestEventKind.Debug && debug.Port == 5005 && debug.Task == ":app:test", "Debug event");
        check(GradleTestProtocol.Parse("VISTUDIO_TEST\tbogus") == null && GradleTestProtocol.Parse("> Task :test") == null && GradleTestProtocol.IsProtocolLine("VISTUDIO_TEST\tbogus"),
            "Malformed protocol lines are recognized but not parsed");
        check(GradleTestProtocol.ListeningPort("Listening for transport dt_socket at address: 50123") == 50123 &&
            GradleTestProtocol.ListeningPort("Listening for transport dt_socket at address: localhost:5005") == 5005 &&
            GradleTestProtocol.ListeningPort("BUILD SUCCESSFUL") == null, "JDWP listening line");
    }
}