using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Vistudio.Core.Testing
{
    public enum GradleTestEventKind { Started, Finished, Output, Debug }
    public enum GradleTestOutcome { None, Passed, Failed, Skipped }

    /// <summary>One structured line printed by <c>Build/TestRun.gradle</c>.</summary>
    public sealed class GradleTestEvent
    {
        public GradleTestEventKind Kind { get; internal set; }
        /// <summary>Gradle path of the test task, for example <c>:app:test</c> or <c>:jsNodeTest</c>.</summary>
        public string Task { get; internal set; } = "";
        public string ClassName { get; internal set; } = "";
        /// <summary>Test name as Gradle reports it (<c>adds()</c>, <c>[1] 2, 3</c>, <c>adds[js, node]</c>).</summary>
        public string Name { get; internal set; } = "";
        /// <summary>Display name the framework chose (JUnit 5 <c>@DisplayName</c>, Kotest test name); may equal <see cref="Name"/>.</summary>
        public string DisplayName { get; internal set; } = "";
        /// <summary>Enclosing test (a parameterized method or Kotest container) when the parent is not the class itself.</summary>
        public string ParentClassName { get; internal set; } = "";
        public string ParentName { get; internal set; } = "";
        public GradleTestOutcome Outcome { get; internal set; }
        public DateTimeOffset? Start { get; internal set; }
        public DateTimeOffset? End { get; internal set; }
        public string Message { get; internal set; } = "";
        public string StackTrace { get; internal set; } = "";
        /// <summary>StdOut or StdErr for <see cref="GradleTestEventKind.Output"/>.</summary>
        public string Stream { get; internal set; } = "";
        public string Text { get; internal set; } = "";
        public int Port { get; internal set; }

        public TimeSpan Duration => Start.HasValue && End.HasValue && End >= Start ? End.Value - Start.Value : TimeSpan.Zero;
        public override string ToString() => Kind + " " + Task + " " + ClassName + " " + Name + " " + Outcome;
    }

    /// <summary>
    /// Reads the lines of <c>TestRun.gradle</c>. Fields are tab-separated; backslash, tab, CR and LF inside a field are
    /// escaped as <c>\\</c>, <c>\t</c>, <c>\r</c>, <c>\n</c>. No JSON library is needed (the test adapter runs in
    /// Visual Studio's test host, which does not supply one).
    /// <code>
    /// VISTUDIO_TEST  started|finished  task  class  name  displayName  parentClass  parentName  result  startMs  endMs  message  stack
    /// VISTUDIO_TEST_OUT  task  class  name  StdOut|StdErr  text
    /// VISTUDIO_TEST_DEBUG  task  port
    /// </code>
    /// </summary>
    public static class GradleTestProtocol
    {
        public const string TestPrefix = "VISTUDIO_TEST\t";
        public const string OutputPrefix = "VISTUDIO_TEST_OUT\t";
        public const string DebugPrefix = "VISTUDIO_TEST_DEBUG\t";

        private static readonly Regex Listening = new Regex(@"Listening for transport dt_socket at address:\s*(?:[\w.\-]+:)?(\d{1,5})", RegexOptions.CultureInvariant);

        /// <summary>True for lines of the protocol (they are not shown in the build output).</summary>
        public static bool IsProtocolLine(string line) =>
            line.StartsWith(TestPrefix, StringComparison.Ordinal) || line.StartsWith(OutputPrefix, StringComparison.Ordinal) || line.StartsWith(DebugPrefix, StringComparison.Ordinal);

        public static GradleTestEvent? Parse(string line)
        {
            if (line == null) return null;
            if (line.StartsWith(TestPrefix, StringComparison.Ordinal))
            {
                var f = Split(line.Substring(TestPrefix.Length));
                if (f.Count < 12 || (f[0] != "started" && f[0] != "finished")) return null;
                return new GradleTestEvent
                {
                    Kind = f[0] == "started" ? GradleTestEventKind.Started : GradleTestEventKind.Finished,
                    Task = f[1], ClassName = f[2], Name = f[3], DisplayName = f[4].Length != 0 ? f[4] : f[3], ParentClassName = f[5], ParentName = f[6],
                    Outcome = f[7] switch { "SUCCESS" => GradleTestOutcome.Passed, "FAILURE" => GradleTestOutcome.Failed, "SKIPPED" => GradleTestOutcome.Skipped, _ => GradleTestOutcome.None },
                    Start = Time(f[8]), End = Time(f[9]), Message = f[10], StackTrace = f[11],
                };
            }
            if (line.StartsWith(OutputPrefix, StringComparison.Ordinal))
            {
                var f = Split(line.Substring(OutputPrefix.Length));
                if (f.Count < 5) return null;
                return new GradleTestEvent { Kind = GradleTestEventKind.Output, Task = f[0], ClassName = f[1], Name = f[2], Stream = f[3], Text = f[4] };
            }
            if (line.StartsWith(DebugPrefix, StringComparison.Ordinal))
            {
                var f = Split(line.Substring(DebugPrefix.Length));
                if (f.Count < 2 || !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port)) return null;
                return new GradleTestEvent { Kind = GradleTestEventKind.Debug, Task = f[0], Port = port };
            }
            return null;
        }

        /// <summary>The JDWP port of a "Listening for transport dt_socket at address: N" line from a test JVM.</summary>
        public static int? ListeningPort(string line)
        {
            var match = Listening.Match(line ?? "");
            return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0 && port < 65536 ? port : (int?)null;
        }

        /// <summary>Escapes one field the way <c>TestRun.gradle</c> does (used by tests and fakes).</summary>
        public static string Escape(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value!.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        internal static List<string> Split(string text)
        {
            var fields = new List<string>();
            var current = new StringBuilder();
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\t') { fields.Add(current.ToString()); current.Clear(); continue; }
                if (c == '\\' && i + 1 < text.Length)
                {
                    var next = text[++i];
                    current.Append(next == 't' ? '\t' : next == 'n' ? '\n' : next == 'r' ? '\r' : next);
                    continue;
                }
                current.Append(c);
            }
            fields.Add(current.ToString());
            return fields;
        }

        private static DateTimeOffset? Time(string value) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
    }
}