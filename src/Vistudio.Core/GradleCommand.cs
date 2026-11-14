using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Vistudio.Core
{
    public static class GradleCommand
    {
        private static readonly Regex TaskPath = new Regex(
            @"\A:?[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z_][A-Za-z0-9_.-]*)*\z",
            RegexOptions.CultureInvariant);

        public static string[] ParseTasks(string value)
        {
            var tasks = (value ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tasks.Length == 0 || tasks.Any(t => !TaskPath.IsMatch(t)))
                throw new ArgumentException("Enter Gradle task paths separated by spaces, for example :app:build. Command-line options are not accepted.");
            return tasks;
        }

        public static ProcessStartInfo Create(string root, string javaHome, IEnumerable<string> tasks)
            => CreateCore(root, javaHome, string.Join(" ", ParseTasks(string.Join(" ", tasks))));

        public const string DiscoveryTask = "vistudioDiscoverTasks6cc1f5c0";

        public static ProcessStartInfo CreateDiscovery(string root, string javaHome, string script)
            => CreateInitScript(root, javaHome, script, DiscoveryTask);

        public static ProcessStartInfo CreateModelImport(string root, string javaHome, string script, string output)
        {
            var start = CreateInitScript(root, javaHome, script, ":vistudioImportModel6cc1f5c0");
            start.EnvironmentVariables["VISTUDIO_MODEL_OUTPUT"] = Path.GetFullPath(output);
            start.EnvironmentVariables["VISTUDIO_MODEL_ROOT"] = Path.GetFullPath(root);
            return start;
        }

        public const string PreviewTask = ":vistudioComposePreview6cc1f5c0";

        /// <summary>Renders the previews listed in <paramref name="request"/> for one Kotlin source file (ComposePreview.gradle).</summary>
        public static ProcessStartInfo CreatePreview(string root, string javaHome, string script, string renderer, string sourceFile, string request, string output)
        {
            if (!File.Exists(renderer)) throw new FileNotFoundException("The Compose preview renderer is missing.", renderer);
            var start = CreateInitScript(root, javaHome, script, PreviewTask);
            start.EnvironmentVariables["VISTUDIO_PREVIEW_ROOT"] = Path.GetFullPath(root);
            start.EnvironmentVariables["VISTUDIO_PREVIEW_FILE"] = Path.GetFullPath(sourceFile);
            start.EnvironmentVariables["VISTUDIO_PREVIEW_RENDERER"] = Path.GetFullPath(renderer);
            start.EnvironmentVariables["VISTUDIO_PREVIEW_REQUEST"] = Path.GetFullPath(request);
            start.EnvironmentVariables["VISTUDIO_PREVIEW_OUTPUT"] = Path.GetFullPath(output);
            return start;
        }

        /// <summary>
        /// Runs test tasks with <c>Build/TestRun.gradle</c>: filters (one Gradle test pattern per line), structured result
        /// lines and, with <paramref name="debugPort"/>, a suspended JDWP server in the JVM test fork. Filters travel in the
        /// environment, so test names with spaces or quotes never reach the command line.
        /// </summary>
        public static ProcessStartInfo CreateTest(string root, string javaHome, string script, IEnumerable<string> tasks, IEnumerable<string> filters, int? debugPort)
        {
            var taskList = ParseTasks(string.Join(" ", tasks));
            var filterList = filters.Select(f => (f ?? "").Trim()).Where(f => f.Length != 0).Distinct(StringComparer.Ordinal).ToList();
            if (filterList.Any(f => f.Any(c => char.IsControl(c)))) throw new ArgumentException("Test filters cannot contain control characters.");
            var joined = string.Join("\n", filterList);
            if (joined.Length > 30000) throw new ArgumentException("Too many test filters for one Gradle run.");
            if (debugPort.HasValue && (debugPort < 1 || debugPort > 65535)) throw new ArgumentOutOfRangeException(nameof(debugPort));
            var start = CreateInitScript(root, javaHome, script, "--continue " + string.Join(" ", taskList));
            start.EnvironmentVariables["VISTUDIO_TEST_FILTERS"] = joined;
            start.EnvironmentVariables["VISTUDIO_TEST_DEBUG_PORT"] = debugPort?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            return start;
        }

        private static ProcessStartInfo CreateInitScript(string root, string javaHome, string script, string task)
        {
            script = Path.GetFullPath(script);
            if (!File.Exists(script)) throw new FileNotFoundException("Gradle discovery script is missing.", script);
            if (Regex.IsMatch(script, "[\"%!\r\n]"))
                throw new ArgumentException("The discovery script path contains shell expansion characters.");
            return CreateCore(root, javaHome, "--no-configuration-cache --no-configure-on-demand --init-script \"" + script + "\" " + task);
        }

        private static ProcessStartInfo CreateCore(string root, string javaHome, string arguments)
        {
            root = Path.GetFullPath(root);
            if (!File.Exists(Path.Combine(root, "gradlew.bat")))
                throw new FileNotFoundException("No gradlew.bat in the Gradle root. Open the wrapper's folder or set Gradle root in Kotlin settings.");
            // ".\" keeps the wrapper resolvable when NoDefaultCurrentDirectoryInExePath is set (Windows hardening):
            // cmd.exe then skips the current directory for bare command names.
            var info = ProcessCommands.CreateRedirected(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /v:off /s /c \"\".\\gradlew.bat\" --console=plain --no-daemon " + arguments + "\"", root);
            if (!string.IsNullOrWhiteSpace(javaHome))
            {
                javaHome = Path.GetFullPath(javaHome);
                if (!File.Exists(Path.Combine(javaHome, "bin", "java.exe")))
                    throw new DirectoryNotFoundException("The configured Gradle JAVA_HOME does not contain bin\\java.exe.");
                info.EnvironmentVariables["JAVA_HOME"] = javaHome;
            }
            return info;
        }
    }
}
