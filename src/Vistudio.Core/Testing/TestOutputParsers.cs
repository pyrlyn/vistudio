using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Vistudio.Core.Dart;

namespace Vistudio.Core.Testing
{
    /// <summary>What a runner reported: per-test results, errors outside tests (compile errors), and its own totals.</summary>
    public sealed class TestOutputParse
    {
        public List<TestResultInfo> Results { get; } = new List<TestResultInfo>();
        /// <summary>Errors that belong to no test: compile errors, suites that did not load.</summary>
        public List<string> Errors { get; } = new List<string>();
        /// <summary>The runner's own totals when it printed them (summary lines); null when not printed.</summary>
        public int? Passed { get; set; }
        public int? Failed { get; set; }
        public int? Skipped { get; set; }

        /// <summary>
        /// The runner prints only failures (and totals): tests without a line of their own passed when the totals add
        /// up. Zig's terminal runner and build summary, Catch2's console reporter.
        /// </summary>
        public bool ReportsFailuresOnly { get; set; }

        public void Add(TestOutputParse other)
        {
            Results.AddRange(other.Results);
            Errors.AddRange(other.Errors);
            if (other.Passed.HasValue) Passed = (Passed ?? 0) + other.Passed;
            if (other.Failed.HasValue) Failed = (Failed ?? 0) + other.Failed;
            if (other.Skipped.HasValue) Skipped = (Skipped ?? 0) + other.Skipped;
            ReportsFailuresOnly |= other.ReportsFailuresOnly;
        }
    }

    /// <summary>Reads the output of each supported runner into <see cref="TestResultInfo"/> values.</summary>
    public static class TestOutputParsers
    {
        private const RegexOptions Options = RegexOptions.CultureInvariant;

        public static TestOutputParse Parse(TestOutputFormat format, IReadOnlyList<string> lines, string workingDirectory) => format switch
        {
            TestOutputFormat.ZigText => ZigText(lines, workingDirectory),
            TestOutputFormat.Libtest => Libtest(lines, workingDirectory),
            TestOutputFormat.Nextest => Nextest(lines, workingDirectory),
            TestOutputFormat.DartJson => DartJson(lines, workingDirectory),
            TestOutputFormat.CheckText => CheckText(lines, workingDirectory),
            TestOutputFormat.CMockaText => CMockaText(lines, workingDirectory),
            TestOutputFormat.GoogleTestText => GoogleTestText(lines, workingDirectory),
            TestOutputFormat.Catch2Text => Catch2Text(lines, workingDirectory),
            _ => new TestOutputParse(),
        };

        // ---------------------------------------------------------------- Zig

        private static readonly Regex ZigProgress = new Regex(@"^\s*(?<i>\d+)/(?<n>\d+) (?<name>.+?)\.\.\.(?<rest>.*)$", Options);
        private static readonly Regex ZigStatus = new Regex(@"^(?<status>OK|SKIP|LEAK|FAIL(?: \((?<error>[^)]*)\))?)\s*$", Options);
        private static readonly Regex ZigBuildFailure = new Regex(@"^error: '(?<name>[^']+)' (?<what>failed|leaked memory|timed out)(?::\s?(?<message>.*))?$", Options);
        private static readonly Regex ZigAllPassed = new Regex(@"^All (?<n>\d+) tests passed\.", Options);
        private static readonly Regex ZigTotals = new Regex(@"^(?<p>\d+) passed; (?<s>\d+) skipped; (?<f>\d+) failed\.", Options);
        private static readonly Regex ZigBuildSummary = new Regex(@"Build Summary:.*?(?<p>\d+)/(?<n>\d+) tests passed(?:; (?<s>\d+) skipped)?(?:; (?<f>\d+) failed)?", Options);
        private static readonly Regex ZigCompileError = new Regex(@"^(?<file>.+?\.zig):(?<line>\d+):(?<col>\d+): error: (?<message>.*)$", Options);

        /// <summary>
        /// <c>zig test</c> (terminal runner: <c>1/3 main.test.add...OK</c>, <c>FAIL (TestExpectedEqual)</c>, totals) and
        /// <c>zig build test</c> (build runner: <c>error: 'main.test.sub' failed: ...</c>, <c>Build Summary: ... 1/2 tests passed</c>).
        /// </summary>
        public static TestOutputParse ZigText(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse { ReportsFailuresOnly = true };
            TestResultInfo? current = null;   // test whose status is still open, or whose failure details follow
            var collectingFailure = false;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                Match m;
                if ((m = ZigProgress.Match(line)).Success)
                {
                    collectingFailure = false;
                    current = new TestResultInfo(m.Groups["name"].Value, TestOutcome.None);
                    parse.Results.Add(current);
                    var rest = m.Groups["rest"].Value;
                    var status = ZigStatus.Match(rest.Trim());
                    if (status.Success) collectingFailure = ApplyZigStatus(current, status);
                    else if (rest.Length != 0) current.Output.Add(rest);
                    continue;
                }
                if (current != null && current.Outcome == TestOutcome.None && (m = ZigStatus.Match(line.Trim())).Success)
                {
                    collectingFailure = ApplyZigStatus(current, m);
                    continue;
                }
                if ((m = ZigBuildFailure.Match(line)).Success)
                {
                    current = new TestResultInfo(m.Groups["name"].Value, TestOutcome.Failed) { Message = m.Groups["message"].Value.Trim() };
                    if (current.Message.Length == 0) current.Message = m.Groups["what"].Value;
                    parse.Results.Add(current);
                    collectingFailure = true;
                    continue;
                }
                if ((m = ZigAllPassed.Match(line)).Success) { parse.Passed = int.Parse(m.Groups["n"].Value); parse.Failed = 0; parse.Skipped ??= 0; current = null; continue; }
                if ((m = ZigTotals.Match(line)).Success)
                {
                    parse.Passed = int.Parse(m.Groups["p"].Value); parse.Skipped = int.Parse(m.Groups["s"].Value); parse.Failed = int.Parse(m.Groups["f"].Value);
                    current = null; continue;
                }
                if ((m = ZigBuildSummary.Match(line)).Success)
                {
                    var total = int.Parse(m.Groups["n"].Value);
                    parse.Passed = int.Parse(m.Groups["p"].Value);
                    parse.Skipped = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0;
                    parse.Failed = m.Groups["f"].Success ? int.Parse(m.Groups["f"].Value) : total - parse.Passed - parse.Skipped;
                    current = null; continue;
                }
                if (line.StartsWith("error: while executing test", StringComparison.Ordinal) || line.StartsWith("Build Summary:", StringComparison.Ordinal)) { collectingFailure = false; continue; }
                if ((m = ZigCompileError.Match(line)).Success && current == null)
                {
                    parse.Errors.Add(line);
                    continue;
                }
                if (current != null && (collectingFailure || current.Outcome == TestOutcome.None))
                {
                    if (current.Outcome == TestOutcome.None) current.Output.Add(line);
                    else
                    {
                        current.StackTrace += (current.StackTrace.Length == 0 ? "" : "\n") + line;
                        if (current.Message.Length == 0 && line.Trim().Length != 0 && !line.Contains(": 0x")) current.Message = line.Trim();
                    }
                }
            }
            foreach (var result in parse.Results)
            {
                // The test's own messages printed before its status ("expected 3, found 2") explain a failure best.
                if (result.Outcome == TestOutcome.Failed && result.Output.Count != 0 && (result.Message.Length == 0 || result.Message.StartsWith("Test", StringComparison.Ordinal)))
                    result.Message = string.Join("\n", result.Output.Where(o => o.Trim().Length != 0)) + (result.Message.Length == 0 ? "" : " (" + result.Message + ")");
                SetLocation(result, result.StackTrace, workingDirectory);
            }
            return parse;
        }

        private static bool ApplyZigStatus(TestResultInfo result, Match status)
        {
            var value = status.Groups["status"].Value;
            if (value == "OK") { result.Outcome = TestOutcome.Passed; return false; }
            if (value == "SKIP") { result.Outcome = TestOutcome.Skipped; return false; }
            result.Outcome = TestOutcome.Failed;
            result.Message = value == "LEAK" ? "Memory leaked" : status.Groups["error"].Success ? status.Groups["error"].Value : "";
            return true;
        }

        // ---------------------------------------------------------------- Rust: libtest

        private static readonly Regex CargoRunning = new Regex(@"^\s*Running (?:unittests )?(?<source>\S+) \((?<exe>.+)\)\s*$", Options);
        private static readonly Regex CargoDocTests = new Regex(@"^\s*Doc-tests (?<crate>\S+)\s*$", Options);
        private static readonly Regex LibtestLine = new Regex(@"^test (?<name>.+?) \.\.\. (?<status>ok|FAILED|ignored(?:, .*)?|bench:.*)$", Options);
        private static readonly Regex LibtestSection = new Regex(@"^---- (?<name>.+?) (?<stream>stdout|stderr) ----$", Options);
        private static readonly Regex LibtestResult = new Regex(@"^test result: (?:ok|FAILED)\. (?<p>\d+) passed; (?<f>\d+) failed; (?<i>\d+) ignored", Options);
        private static readonly Regex RustCompileError = new Regex(@"^error(?:\[E\d+\])?: (?<message>.+)$", Options);
        private static readonly Regex RustErrorLocation = new Regex(@"^\s*--> (?<file>.+?):(?<line>\d+):(?<col>\d+)$", Options);

        /// <summary><c>cargo test</c>: per-binary headers, <c>test x ... ok</c>, failure sections with the panic message and location.</summary>
        public static TestOutputParse Libtest(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse();
            var binary = "";
            var byKey = new Dictionary<string, TestResultInfo>();
            TestResultInfo? section = null;
            var inFailureList = false;
            string? pendingError = null;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                Match m;
                if ((m = CargoRunning.Match(line)).Success) { binary = m.Groups["source"].Value.Replace('/', '\\'); section = null; inFailureList = false; continue; }
                if ((m = CargoDocTests.Match(line)).Success) { binary = "doc:" + m.Groups["crate"].Value; section = null; inFailureList = false; continue; }
                if ((m = LibtestLine.Match(line)).Success)
                {
                    var status = m.Groups["status"].Value;
                    var result = new TestResultInfo(m.Groups["name"].Value, status == "ok" || status.StartsWith("bench", StringComparison.Ordinal) ? TestOutcome.Passed
                        : status == "FAILED" ? TestOutcome.Failed : TestOutcome.Skipped) { Binary = binary };
                    if (status.StartsWith("ignored, ", StringComparison.Ordinal)) result.Message = status.Substring(9);
                    parse.Results.Add(result);
                    byKey[binary + "|" + result.Name] = result;
                    continue;
                }
                if ((m = LibtestSection.Match(line)).Success)
                {
                    byKey.TryGetValue(binary + "|" + m.Groups["name"].Value, out section);
                    inFailureList = false;
                    continue;
                }
                if (line == "failures:") { section = null; inFailureList = true; continue; }
                if ((m = LibtestResult.Match(line)).Success)
                {
                    parse.Passed = (parse.Passed ?? 0) + int.Parse(m.Groups["p"].Value);
                    parse.Failed = (parse.Failed ?? 0) + int.Parse(m.Groups["f"].Value);
                    parse.Skipped = (parse.Skipped ?? 0) + int.Parse(m.Groups["i"].Value);
                    section = null; inFailureList = false;
                    continue;
                }
                if (section != null && !inFailureList)
                {
                    section.Output.Add(line);
                    continue;
                }
                if ((m = RustCompileError.Match(line)).Success && !line.StartsWith("error: test failed", StringComparison.Ordinal) && !line.StartsWith("error: 1 target failed", StringComparison.Ordinal)
                    && !Regex.IsMatch(line, @"^error: \d+ targets? failed"))
                {
                    pendingError = line;
                    parse.Errors.Add(line);
                    continue;
                }
                if (pendingError != null && (m = RustErrorLocation.Match(line)).Success)
                {
                    parse.Errors[parse.Errors.Count - 1] = m.Groups["file"].Value + "(" + m.Groups["line"].Value + "," + m.Groups["col"].Value + "): " + pendingError;
                    pendingError = null;
                }
            }
            foreach (var result in parse.Results.Where(r => r.Outcome == TestOutcome.Failed)) ApplyPanic(result, workingDirectory);
            return parse;
        }

        private static readonly Regex Panic = new Regex(@"panicked at (?:'(?<old>.*)', )?(?<file>(?:[A-Za-z]:)?[^:\r\n']+):(?<line>\d+):(?<col>\d+):?", Options);

        /// <summary>The panic message and location of a failed Rust test, from its captured output.</summary>
        private static void ApplyPanic(TestResultInfo result, string workingDirectory)
        {
            var text = string.Join("\n", result.Output);
            result.StackTrace = text.Trim();
            var panic = Panic.Match(text);
            if (panic.Success)
            {
                if (panic.Groups["old"].Success) result.Message = panic.Groups["old"].Value;
                else
                {
                    var after = text.Substring(panic.Index + panic.Length).Split('\n').Select(l => l.TrimEnd())
                        .TakeWhile(l => !l.StartsWith("note: run with", StringComparison.Ordinal) && !l.StartsWith("stack backtrace:", StringComparison.Ordinal)).ToList();
                    result.Message = string.Join("\n", after).Trim();
                }
                result.FailureFile = Resolve(panic.Groups["file"].Value, workingDirectory);
                result.FailureLine = int.Parse(panic.Groups["line"].Value);
            }
            if (result.Message.Length == 0) result.Message = result.Output.FirstOrDefault(l => l.Trim().Length != 0)?.Trim() ?? "Test failed";
        }

        // ---------------------------------------------------------------- Rust: cargo-nextest

        private static readonly Regex NextestLine = new Regex(@"^\s*(?<status>PASS|FAIL|SKIP|SIGSEGV|SIGABRT|SIGILL|SIGBUS|ABORT|TIMEOUT|LEAK|LEAK-FAIL|FLAKY \d+/\d+|TRY \d+ FAIL)\s+\[\s*(?<time>[\d.]+)?s?\s*\]\s+(?:\(\s*\d+/\d+\)\s+)?(?<binary>\S+)\s+(?<name>\S+)\s*$", Options);
        private static readonly Regex NextestOutput = new Regex(@"^\s*-{2,}\s*(?:TRY \d+ )?(?<stream>STDOUT|STDERR|OUTPUT):\s+(?<binary>\S+)\s+(?<name>\S+)\s*-{2,}\s*$", Options);
        private static readonly Regex NextestSummary = new Regex(@"Summary \[.*?\]\s+(?<n>\d+) tests? run: (?<p>\d+) passed(?:.*?(?<f>\d+) failed)?(?:.*?(?<s>\d+) skipped)?", Options);

        /// <summary>
        /// <c>cargo nextest run --status-level all</c>: <c>PASS [ 0.004s] crate tests::add</c> per test, output blocks
        /// (<c>--- STDOUT: crate tests::sub ---</c>) and the final summary.
        /// </summary>
        public static TestOutputParse Nextest(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse();
            var byKey = new Dictionary<string, TestResultInfo>();
            var pendingOutput = new Dictionary<string, List<string>>();
            List<string>? block = null;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                Match m;
                if ((m = NextestLine.Match(line)).Success)
                {
                    block = null;
                    var status = m.Groups["status"].Value;
                    var key = m.Groups["binary"].Value + "|" + m.Groups["name"].Value;
                    var outcome = status == "PASS" || status.StartsWith("FLAKY", StringComparison.Ordinal) || status == "LEAK" ? TestOutcome.Passed
                        : status == "SKIP" ? TestOutcome.Skipped : status.StartsWith("TRY", StringComparison.Ordinal) ? TestOutcome.None : TestOutcome.Failed;
                    if (outcome == TestOutcome.None) continue; // a retry; the final status follows
                    if (!byKey.TryGetValue(key, out var result))
                    {
                        result = new TestResultInfo(m.Groups["name"].Value, outcome) { Binary = "nextest:" + m.Groups["binary"].Value };
                        byKey[key] = result;
                        parse.Results.Add(result);
                    }
                    result.Outcome = outcome;
                    if (outcome == TestOutcome.Failed && status != "FAIL") result.Message = status;
                    if (m.Groups["time"].Success && double.TryParse(m.Groups["time"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                        result.Duration = TimeSpan.FromSeconds(seconds);
                    if (pendingOutput.TryGetValue(key, out var earlier)) { result.Output.AddRange(earlier); pendingOutput.Remove(key); }
                    continue;
                }
                if ((m = NextestOutput.Match(line)).Success)
                {
                    var key = m.Groups["binary"].Value + "|" + m.Groups["name"].Value;
                    if (byKey.TryGetValue(key, out var result)) block = result.Output;
                    else
                    {
                        if (!pendingOutput.TryGetValue(key, out block)) pendingOutput[key] = block = new List<string>();
                    }
                    continue;
                }
                if (line.TrimStart().StartsWith("------------", StringComparison.Ordinal)) { block = null; continue; }
                if ((m = NextestSummary.Match(line)).Success)
                {
                    parse.Passed = int.Parse(m.Groups["p"].Value);
                    parse.Failed = m.Groups["f"].Success ? int.Parse(m.Groups["f"].Value) : 0;
                    parse.Skipped = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0;
                    block = null;
                    continue;
                }
                if (block != null) { block.Add(line); continue; }
                if ((m = RustCompileError.Match(line)).Success && !Regex.IsMatch(line, @"^error: (?:test run failed|\d+ targets? failed|Recorded)")) parse.Errors.Add(line);
            }
            foreach (var result in parse.Results.Where(r => r.Outcome == TestOutcome.Failed))
            {
                var message = result.Message;
                ApplyPanic(result, workingDirectory);
                if (message.Length != 0 && !result.Message.Contains(message)) result.Message = message + ": " + result.Message;
            }
            return parse;
        }

        /// <summary>The Cargo target of a nextest binary id (<c>crate</c>, <c>crate::bin/x</c>, <c>crate::it</c>) as <c>package@target</c>.</summary>
        public static string NextestTarget(string binaryId)
        {
            var separator = binaryId.IndexOf("::", StringComparison.Ordinal);
            if (separator < 0) return binaryId + "@lib";
            var package = binaryId.Substring(0, separator);
            var rest = binaryId.Substring(separator + 2);
            if (rest.StartsWith("bin/", StringComparison.Ordinal)) return package + "@bin:" + rest.Substring(4);
            return package + "@test:" + rest;
        }

        // ---------------------------------------------------------------- Dart (JSON reporter)

        public static TestOutputParse DartJson(IReadOnlyList<string> lines, string workingDirectory)
        {
            var run = new DartTestRun(workingDirectory);
            foreach (var line in lines) run.Accept(line);
            var parse = new TestOutputParse();
            foreach (var test in run.Tests)
            {
                var result = new TestResultInfo(test.Name, test.Outcome switch
                {
                    DartTestOutcome.Passed => TestOutcome.Passed,
                    DartTestOutcome.Failed => TestOutcome.Failed,
                    DartTestOutcome.Skipped => TestOutcome.Skipped,
                    _ => TestOutcome.None,
                })
                { Binary = test.File, Duration = test.Duration };
                result.Output.AddRange(test.Output);
                if (test.Errors.Count != 0)
                {
                    // Each error is the message, then the stack trace; the location is the first frame in the test file.
                    bool Frame(string l) => DartLocation.IsMatch(l) || l.TrimStart().StartsWith("package:", StringComparison.Ordinal) || l.TrimStart().StartsWith("dart:", StringComparison.Ordinal);
                    result.Message = string.Join("\n", test.Errors.Select(e => string.Join("\n", e.Split('\n').TakeWhile(l => !Frame(l))).Trim()));
                    result.StackTrace = string.Join("\n\n", test.Errors.Select(e => string.Join("\n", e.Split('\n').SkipWhile(l => !Frame(l))).Trim())).Trim();
                    SetLocation(result, string.Join("\n", test.Errors), workingDirectory);
                }
                parse.Results.Add(result);
            }
            parse.Errors.AddRange(run.LoadErrors);
            parse.Passed = run.Passed;
            parse.Failed = run.Failed;
            parse.Skipped = run.Skipped;
            return parse;
        }

        // ---------------------------------------------------------------- Check (CK_VERBOSITY=verbose)

        private static readonly Regex CheckLine = new Regex(@"^(?<file>.+?):(?<line>\d+):(?<kind>[PFE]):(?<tcase>[^:]*):(?<name>[^:]+):(?<iter>\d+):\s?(?<message>.*)$", Options);
        private static readonly Regex CheckSummary = new Regex(@"^(?<pct>\d+)%: Checks: (?<n>\d+), Failures: (?<f>\d+), Errors: (?<e>\d+)", Options);

        /// <summary>Check's text log: <c>file:line:P|F|E:tcase:test:iteration: message</c> plus the totals line.</summary>
        public static TestOutputParse CheckText(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse();
            var byName = new Dictionary<string, TestResultInfo>();
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                Match m;
                if ((m = CheckSummary.Match(line)).Success)
                {
                    var total = int.Parse(m.Groups["n"].Value);
                    var failed = int.Parse(m.Groups["f"].Value) + int.Parse(m.Groups["e"].Value);
                    parse.Failed = (parse.Failed ?? 0) + failed;
                    parse.Passed = (parse.Passed ?? 0) + total - failed;
                    parse.Skipped ??= 0;
                    continue;
                }
                if (!(m = CheckLine.Match(line)).Success) continue;
                var name = m.Groups["name"].Value;
                var kind = m.Groups["kind"].Value;
                var key = m.Groups["tcase"].Value + "|" + name;
                if (!byName.TryGetValue(key, out var result))
                {
                    result = new TestResultInfo(name, TestOutcome.Passed) { Suite = m.Groups["tcase"].Value };
                    byName[key] = result;
                    parse.Results.Add(result);
                }
                if (kind == "P") continue;
                // A loop test (iteration > 0) fails when any iteration fails.
                result.Outcome = TestOutcome.Failed;
                var message = (kind == "E" ? "Error: " : "") + m.Groups["message"].Value;
                result.Message = result.Message.Length == 0 ? message : result.Message + "\n" + message;
                result.StackTrace += (result.StackTrace.Length == 0 ? "" : "\n") + line;
                if (result.FailureFile.Length == 0)
                {
                    result.FailureFile = Resolve(m.Groups["file"].Value, workingDirectory);
                    result.FailureLine = int.Parse(m.Groups["line"].Value);
                }
            }
            if (parse.Passed.HasValue && parse.Results.Count(r => r.Outcome == TestOutcome.Passed) < parse.Passed) parse.ReportsFailuresOnly = true;
            return parse;
        }

        // ---------------------------------------------------------------- CMocka (standard output)

        private static readonly Regex CMockaLine = new Regex(@"^\[\s*(?<tag>RUN|OK|FAILED|SKIPPED|ERROR|LINE|PASSED|=+)\s*\]\s?(?<rest>.*)$", Options);

        /// <summary>CMocka's default output: <c>[ RUN      ] test</c>, <c>[       OK ] test</c>, <c>[  ERROR   ] --- msg</c>, <c>[   LINE   ] --- file:line: error</c>.</summary>
        public static TestOutputParse CMockaText(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse();
            TestResultInfo? current = null;
            var group = "";
            var summary = false;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                var m = CMockaLine.Match(line);
                if (!m.Success)
                {
                    current?.Output.Add(line);
                    continue;
                }
                var tag = m.Groups["tag"].Value;
                var rest = m.Groups["rest"].Value.Trim();
                if (tag.StartsWith("=", StringComparison.Ordinal))
                {
                    var running = Regex.Match(rest, @"^(?:(?<group>.+?): )?Running \d+ test\(s\)\.");
                    if (running.Success) { group = running.Groups["group"].Value; summary = false; }
                    else if (Regex.IsMatch(rest, @"(?:^|: )\d+ test\(s\) run\.")) summary = true;
                    current = null;
                    continue;
                }
                if (summary)
                {
                    var count = Regex.Match(rest, @"^(?<n>\d+) test\(s\)");
                    if (count.Success && tag == "PASSED") parse.Passed = (parse.Passed ?? 0) + int.Parse(count.Groups["n"].Value);
                    else if (count.Success && tag == "FAILED") parse.Failed = (parse.Failed ?? 0) + int.Parse(count.Groups["n"].Value);
                    else if (count.Success && tag == "SKIPPED") parse.Skipped = (parse.Skipped ?? 0) + int.Parse(count.Groups["n"].Value);
                    continue;
                }
                switch (tag)
                {
                    case "RUN":
                        current = new TestResultInfo(rest, TestOutcome.None) { Suite = group };
                        parse.Results.Add(current);
                        break;
                    case "OK":
                        Finish(rest, TestOutcome.Passed);
                        break;
                    case "SKIPPED":
                        if (current == null || current.Name != rest) { current = new TestResultInfo(rest, TestOutcome.Skipped) { Suite = group }; parse.Results.Add(current); }
                        Finish(rest, TestOutcome.Skipped);
                        break;
                    case "FAILED":
                        Finish(rest, TestOutcome.Failed);
                        break;
                    case "ERROR":
                    case "LINE":
                        if (current == null) break;
                        var detail = rest.StartsWith("---", StringComparison.Ordinal) ? rest.Substring(3).Trim() : rest;
                        current.StackTrace += (current.StackTrace.Length == 0 ? "" : "\n") + detail;
                        if (tag == "ERROR") current.Message = current.Message.Length == 0 ? detail : current.Message + "\n" + detail;
                        else if (current.FailureFile.Length == 0) SetLocation(current, detail, workingDirectory);
                        break;
                }
            }
            return parse;

            void Finish(string name, TestOutcome outcome)
            {
                var result = current != null && current.Name == name ? current : parse.Results.LastOrDefault(r => r.Name == name);
                if (result == null) { result = new TestResultInfo(name, outcome) { Suite = group }; parse.Results.Add(result); }
                result.Outcome = outcome;
                if (outcome == TestOutcome.Failed && result.Message.Length == 0) result.Message = "Test failed";
                current = null;
            }
        }

        // ---------------------------------------------------------------- GoogleTest (console output)

        private static readonly Regex GoogleTestLine = new Regex(@"^\[\s*(?<tag>RUN|OK|FAILED|SKIPPED|PASSED|DISABLED|=+|-+)\s*\]\s?(?<rest>.*)$", Options);

        /// <summary>GoogleTest console output: <c>[ RUN      ] Suite.Name</c> ... <c>[       OK ] Suite.Name (0 ms)</c>.</summary>
        public static TestOutputParse GoogleTestText(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse();
            TestResultInfo? current = null;
            var summary = false;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                var m = GoogleTestLine.Match(line);
                if (!m.Success) { current?.Output.Add(line); continue; }
                var tag = m.Groups["tag"].Value;
                var rest = m.Groups["rest"].Value.Trim();
                if (tag.StartsWith("=", StringComparison.Ordinal))
                {
                    if (Regex.IsMatch(rest, @"\d+ tests? from \d+ test (?:suites?|cases?) ran")) summary = true;
                    else if (rest.StartsWith("Running", StringComparison.Ordinal)) summary = false;
                    current = null;
                    continue;
                }
                if (summary)
                {
                    var count = Regex.Match(rest, @"^(?<n>\d+) tests?");
                    if (count.Success && tag == "PASSED") parse.Passed = (parse.Passed ?? 0) + int.Parse(count.Groups["n"].Value);
                    else if (count.Success && tag == "FAILED") parse.Failed = (parse.Failed ?? 0) + int.Parse(count.Groups["n"].Value);
                    else if (count.Success && tag == "SKIPPED") parse.Skipped = (parse.Skipped ?? 0) + int.Parse(count.Groups["n"].Value);
                    continue;
                }
                if (tag.StartsWith("-", StringComparison.Ordinal)) continue;
                var timed = Regex.Match(rest, @"^(?<name>\S+?)(?:, where .*)?(?: \((?<ms>\d+) ms\))?$");
                var name = timed.Success ? timed.Groups["name"].Value : rest;
                switch (tag)
                {
                    case "RUN":
                        current = new TestResultInfo(name, TestOutcome.None);
                        parse.Results.Add(current);
                        break;
                    case "OK":
                    case "FAILED":
                    case "SKIPPED":
                        var result = current != null && current.Name == name ? current : parse.Results.LastOrDefault(r => r.Name == name);
                        if (result == null) { result = new TestResultInfo(name, TestOutcome.None); parse.Results.Add(result); }
                        result.Outcome = tag == "OK" ? TestOutcome.Passed : tag == "FAILED" ? TestOutcome.Failed : TestOutcome.Skipped;
                        if (timed.Groups["ms"].Success) result.Duration = TimeSpan.FromMilliseconds(int.Parse(timed.Groups["ms"].Value));
                        if (result.Outcome == TestOutcome.Failed)
                        {
                            result.StackTrace = string.Join("\n", result.Output).Trim();
                            var failure = result.Output.FirstOrDefault(o => Regex.IsMatch(o, @"(?:\(\d+\)|:\d+):\s*(?:error|Failure)"));
                            var index = failure == null ? -1 : result.Output.IndexOf(failure);
                            result.Message = index < 0 ? "Test failed" : string.Join("\n", result.Output.Skip(index).TakeWhile((o, i) => i == 0 || !Regex.IsMatch(o, @"(?:\(\d+\)|:\d+):\s*(?:error|Failure)")).Take(8)).Trim();
                            SetLocation(result, result.StackTrace, workingDirectory);
                        }
                        current = null;
                        break;
                }
            }
            return parse;
        }

        // ---------------------------------------------------------------- Catch2 (console reporter)

        private static readonly Regex Catch2Totals = new Regex(@"^test cases:\s*(?<n>\d+)(?:\s*\|\s*(?<p>\d+) passed)?(?:\s*\|\s*(?<f>\d+) failed)?(?:\s*\|\s*(?<s>\d+) skipped)?", Options);
        private static readonly Regex Catch2AllPassed = new Regex(@"^All tests passed \((?<a>\d+) assertions? in (?<n>\d+) test cases?\)", Options);

        /// <summary>Catch2's console reporter: failing test cases between dashed rules, then the totals; passing tests are not listed.</summary>
        public static TestOutputParse Catch2Text(IReadOnlyList<string> lines, string workingDirectory)
        {
            var parse = new TestOutputParse { ReportsFailuresOnly = true };
            var rule = new string('-', 20);
            var byName = new Dictionary<string, TestResultInfo>();
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i].TrimEnd();
                Match m;
                if ((m = Catch2AllPassed.Match(line)).Success) { parse.Passed = int.Parse(m.Groups["n"].Value); parse.Failed = 0; parse.Skipped = 0; continue; }
                if ((m = Catch2Totals.Match(line)).Success)
                {
                    parse.Passed = m.Groups["p"].Success ? int.Parse(m.Groups["p"].Value) : 0;
                    parse.Failed = m.Groups["f"].Success ? int.Parse(m.Groups["f"].Value) : 0;
                    parse.Skipped = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0;
                    continue;
                }
                if (!line.StartsWith(rule, StringComparison.Ordinal) || i + 1 >= lines.Count) continue;
                // Header: rule, test case name (and section names indented), rule, declaration location, dotted rule.
                var name = lines[i + 1].TrimEnd();
                var close = i + 2;
                while (close < lines.Count && !lines[close].StartsWith(rule, StringComparison.Ordinal)) close++;
                if (close >= lines.Count || name.Length == 0 || name.StartsWith(rule, StringComparison.Ordinal)) continue;
                var body = new List<string>();
                var j = close + 1;
                for (; j < lines.Count; j++)
                {
                    var b = lines[j].TrimEnd();
                    if (b.StartsWith(rule, StringComparison.Ordinal) || b.StartsWith("=====", StringComparison.Ordinal)) break;
                    body.Add(b);
                }
                var failed = body.Any(b => Regex.IsMatch(b, @"(?:FAILED|failed):?\s*$|: FAILED:"));
                if (!byName.TryGetValue(name, out var result))
                {
                    result = new TestResultInfo(name, failed ? TestOutcome.Failed : TestOutcome.None);
                    byName[name] = result;
                    parse.Results.Add(result);
                }
                if (failed)
                {
                    result.Outcome = TestOutcome.Failed;
                    var failure = body.FindIndex(b => Regex.IsMatch(b, @"FAILED:?\s*$"));
                    var detail = failure < 0 ? body : body.Skip(failure).ToList();
                    result.Message = (result.Message.Length == 0 ? "" : result.Message + "\n") + string.Join("\n", detail.Where(d => d.Trim().Length != 0 && !d.StartsWith("....", StringComparison.Ordinal)).Take(8)).Trim();
                    result.StackTrace = (result.StackTrace.Length == 0 ? "" : result.StackTrace + "\n") + string.Join("\n", body).Trim();
                    if (result.FailureFile.Length == 0 && failure >= 0) SetLocation(result, body[failure], workingDirectory);
                }
                else result.Output.AddRange(body);
                i = j - 1;
            }
            return parse;
        }

        // ---------------------------------------------------------------- JUnit XML (Gradle, CTest, GoogleTest, Catch2, CMocka)

        /// <summary>
        /// JUnit-style XML: Gradle's <c>TEST-*.xml</c>, <c>ctest --output-junit</c>, <c>--gtest_output=xml</c>, Catch2's
        /// <c>-r junit</c> and CMocka's XML output. Unreadable XML gives an error instead of results.
        /// </summary>
        public static TestOutputParse JUnitXml(string xml, string workingDirectory)
        {
            var parse = new TestOutputParse();
            XDocument document;
            try
            {
                using (var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                    document = XDocument.Load(reader);
            }
            catch (XmlException e)
            {
                parse.Errors.Add("The test report is not valid XML: " + e.Message);
                return parse;
            }
            foreach (var testcase in document.Descendants("testcase"))
            {
                var suiteElement = testcase.Parent;
                var result = new TestResultInfo((string?)testcase.Attribute("name") ?? "", TestOutcome.Passed)
                {
                    Suite = (string?)testcase.Attribute("classname") ?? (string?)suiteElement?.Attribute("name") ?? "",
                };
                if (double.TryParse((string?)testcase.Attribute("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                    result.Duration = TimeSpan.FromSeconds(seconds);
                var status = ((string?)testcase.Attribute("status") ?? "").ToLowerInvariant();
                var outcome = ((string?)testcase.Attribute("result") ?? "").ToLowerInvariant();
                var failure = testcase.Element("failure") ?? testcase.Element("error");
                if (failure != null)
                {
                    result.Outcome = TestOutcome.Failed;
                    result.Message = ((string?)failure.Attribute("message") ?? "").Trim();
                    result.StackTrace = failure.Value.Trim();
                    if (result.Message.Length == 0) result.Message = FirstLine(result.StackTrace) ?? "Test failed";
                    foreach (var more in testcase.Elements("failure").Skip(1)) result.StackTrace += "\n\n" + more.Value.Trim();
                }
                else if (testcase.Element("skipped") != null || status == "notrun" || status == "disabled" || outcome == "skipped" || outcome == "suppressed")
                {
                    result.Outcome = TestOutcome.Skipped;
                    result.Message = ((string?)testcase.Element("skipped")?.Attribute("message") ?? "").Trim();
                }
                else if (status == "fail" || status == "failed")
                {
                    result.Outcome = TestOutcome.Failed;
                    result.Message = "Test failed";
                }
                var stdout = testcase.Element("system-out")?.Value;
                var stderr = testcase.Element("system-err")?.Value;
                foreach (var text in new[] { stdout, stderr })
                    if (!string.IsNullOrEmpty(text)) result.Output.AddRange(text!.Replace("\r\n", "\n").TrimEnd().Split('\n'));
                if (result.Outcome == TestOutcome.Failed)
                    SetLocation(result, result.Message + "\n" + result.StackTrace + "\n" + string.Join("\n", result.Output), workingDirectory);
                parse.Results.Add(result);
            }
            var suites = document.Descendants("testsuite").ToList();
            if (suites.Count != 0)
            {
                int Sum(string attribute) => suites.Where(s => !s.Descendants("testsuite").Any()).Sum(s => int.TryParse((string?)s.Attribute(attribute), out var n) ? n : 0);
                parse.Failed = Sum("failures") + Sum("errors");
                parse.Skipped = Sum("skipped") + Sum("disabled");
                parse.Passed = Math.Max(0, Sum("tests") - parse.Failed.Value - parse.Skipped.Value);
            }
            return parse;
        }

        /// <summary>A JUnit method name without the parameter list Gradle and JUnit Platform append (<c>add()</c>, <c>sum(int, int)[1]</c>).</summary>
        public static string JvmMethodName(string name)
        {
            var paren = name.IndexOf('(');
            return (paren > 0 ? name.Substring(0, paren) : name).Trim();
        }

        /// <summary>A GoogleTest result name without its value-parameterized/typed decorations (<c>Inst/Suite.Name/0</c> -> <c>Suite.Name</c>).</summary>
        public static string GoogleTestBaseName(string suite, string name)
        {
            var full = suite.Length == 0 ? name : suite + "." + name;
            var dot = full.IndexOf('.');
            if (dot < 0) return full;
            var s = full.Substring(0, dot);
            var n = full.Substring(dot + 1);
            // Instantiation/Suite (TEST_P), Suite/0 (TYPED_TEST), Instantiation/Suite/0 (TYPED_TEST_P).
            var parts = s.Split('/').ToList();
            while (parts.Count > 1 && parts[parts.Count - 1].All(char.IsDigit)) parts.RemoveAt(parts.Count - 1);
            s = parts[parts.Count - 1];
            var slash = n.IndexOf('/');
            if (slash >= 0) n = n.Substring(0, slash);    // Name/0
            return s + "." + n;
        }

        // ---------------------------------------------------------------- locations

        private static readonly string[] SourceExtensions = { ".c", ".cc", ".cpp", ".cxx", ".c++", ".h", ".hpp", ".hh", ".hxx", ".rs", ".zig", ".dart", ".kt", ".kts", ".java" };
        // At a line start a path may contain spaces (C:\Users\me\My Projects\t.cpp(12): error: ...).
        private static readonly Regex LineStartMsvcLocation = new Regex(@"^\s*(?<file>(?:[A-Za-z]:)?[^:()""<>|*?\r\n]+?\.[A-Za-z+]{1,4})\((?<line>\d+)(?:,\d+)?\)", Options | RegexOptions.Multiline);
        private static readonly Regex LineStartColonLocation = new Regex(@"^\s*(?<file>[A-Za-z]:\\[^:""<>|*?\r\n]+?\.[A-Za-z+]{1,4}):(?<line>\d+)", Options | RegexOptions.Multiline);
        private static readonly Regex MsvcLocation = new Regex(@"(?<file>(?:[A-Za-z]:)?[^\s:()""'<>|*?]+\.[A-Za-z+]{1,4})\((?<line>\d+)(?:,\d+)?\)", Options);
        private static readonly Regex ColonLocation = new Regex(@"(?<file>(?:[A-Za-z]:)?[^\s:()""'<>|*?]+\.[A-Za-z+]{1,4}):(?<line>\d+)(?::\d+)?", Options);
        private static readonly Regex DartLocation = new Regex(@"(?<file>[^\s]+\.dart) (?<line>\d+):(?<col>\d+)", Options);
        private static readonly Regex JvmFrame = new Regex(@"at (?:[\w.\-]*/{1,2})?(?<method>[\w.$<>]+)\((?<file>[\w$]+\.(?:kt|java)):(?<line>\d+)\)", Options);

        /// <summary>
        /// The first source location in failure text that is the user's code: MSVC <c>file(12)</c>, <c>file:12:5</c>,
        /// Dart <c>file 12:5</c>; frames inside the Zig standard library and test runner are skipped.
        /// </summary>
        public static (string File, int Line)? FindLocation(string text, string workingDirectory)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var candidates = new List<(int Index, string File, int Line)>();
            foreach (var regex in new[] { LineStartMsvcLocation, LineStartColonLocation, MsvcLocation, ColonLocation, DartLocation })
                foreach (Match m in regex.Matches(text))
                    candidates.Add((m.Index, m.Groups["file"].Value, int.Parse(m.Groups["line"].Value)));
            (string File, int Line)? fallback = null;
            foreach (var (_, file, line) in candidates.OrderBy(c => c.Index).ThenByDescending(c => c.File.Length))
            {
                var extension = Path.GetExtension(file).ToLowerInvariant();
                if (!SourceExtensions.Contains(extension)) continue;
                var normalized = file.Replace('/', '\\');
                if (normalized.IndexOf("\\lib\\std\\", StringComparison.OrdinalIgnoreCase) >= 0 || normalized.EndsWith("test_runner.zig", StringComparison.OrdinalIgnoreCase)
                    || normalized.IndexOf("\\lib\\compiler\\", StringComparison.OrdinalIgnoreCase) >= 0 || normalized.IndexOf("\\rustc\\", StringComparison.OrdinalIgnoreCase) >= 0
                    || normalized.StartsWith("dart:", StringComparison.Ordinal) || normalized.StartsWith("package:", StringComparison.Ordinal)
                    || normalized.IndexOf("\\_deps\\", StringComparison.OrdinalIgnoreCase) >= 0 || normalized.IndexOf("\\include\\gtest\\", StringComparison.OrdinalIgnoreCase) >= 0
                    || normalized.IndexOf("\\src\\catch2\\", StringComparison.OrdinalIgnoreCase) >= 0 || normalized.IndexOf("\\include\\catch2\\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var resolved = Resolve(normalized, workingDirectory);
                if (File.Exists(resolved)) return (resolved, line);
                fallback ??= (resolved, line);
            }
            return fallback;
        }

        /// <summary>The Kotlin/Java source line of the first stack frame inside <paramref name="testClass"/> (binary name, <c>$</c> for nested classes).</summary>
        public static (string FileName, int Line)? FindJvmFrame(string text, string testClass)
        {
            foreach (Match m in JvmFrame.Matches(text ?? ""))
            {
                var method = m.Groups["method"].Value;
                var owner = method.Substring(0, Math.Max(0, method.LastIndexOf('.')));
                if (owner == testClass || owner.StartsWith(testClass + "$", StringComparison.Ordinal)) return (m.Groups["file"].Value, int.Parse(m.Groups["line"].Value));
            }
            return null;
        }

        private static void SetLocation(TestResultInfo result, string text, string workingDirectory)
        {
            if (result.FailureFile.Length != 0) return;
            var location = FindLocation(text, workingDirectory);
            if (location == null) return;
            result.FailureFile = location.Value.File;
            result.FailureLine = location.Value.Line;
        }

        private static string Resolve(string file, string workingDirectory)
        {
            try
            {
                if (file.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) return new Uri(file).LocalPath;
                return Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(workingDirectory, file));
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is UriFormatException) { return file; }
        }

        private static string? FirstLine(string text) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length != 0);
    }
}
