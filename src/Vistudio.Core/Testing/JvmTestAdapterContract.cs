using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace Vistudio.Core.Testing
{
    /// <summary>Per-project values Visual Studio passes to the test adapter through the run settings.</summary>
    public sealed class JvmTestProjectSettings
    {
        public JvmTestProjectSettings(string projectFile, string gradleRoot, string javaHome)
        { ProjectFile = projectFile; GradleRoot = gradleRoot; JavaHome = javaHome; }
        public string ProjectFile { get; }
        /// <summary>Effective Gradle root (Tools > Options, .kotlinproj and .vs/settings.json applied).</summary>
        public string GradleRoot { get; }
        /// <summary>Effective Gradle JDK; empty inherits JAVA_HOME.</summary>
        public string JavaHome { get; }
    }

    /// <summary>
    /// What the Visual Studio side (container discoverer, run settings, debug bridge) and the out-of-process VSTest
    /// adapter agree on. The adapter runs in Visual Studio's test host and cannot call the IDE, so Debug requests go
    /// back through a named pipe whose name the run settings carry.
    /// </summary>
    public static class JvmTestAdapterContract
    {
        /// <summary>The one executor of the test adapter: it runs the tests of every language (Kotlin and Java through Gradle, the others through their runners).</summary>
        public const string ExecutorUri = "executor://vistudio/languages/tests/v1";
        public const string ContainerExtension = ".kotlinproj";
        public const string RunSettingsName = "VistudioTests";

        /// <summary>Pipe of the Visual Studio process that debugs tests of its own Test Explorer runs.</summary>
        public static string PipeName(int visualStudioProcessId) => "vistudio-tests-" + visualStudioProcessId;

        /// <summary>The run settings element Visual Studio adds (inside <c>RunSettings</c>).</summary>
        public static XElement CreateRunSettings(string pipeName, string script, IEnumerable<JvmTestProjectSettings> projects) =>
            new XElement(RunSettingsName,
                new XElement("DebugPipe", pipeName),
                new XElement("Script", script),
                projects.Select(p => new XElement("Project", new XAttribute("Path", p.ProjectFile), new XAttribute("GradleRoot", p.GradleRoot), new XAttribute("JavaHome", p.JavaHome))));

        /// <summary>Reads the element from a run settings document; missing parts are empty.</summary>
        public static (string Pipe, string Script, IReadOnlyList<JvmTestProjectSettings> Projects) ReadRunSettings(string? settingsXml)
        {
            if (string.IsNullOrWhiteSpace(settingsXml)) return ("", "", Array.Empty<JvmTestProjectSettings>());
            XDocument document;
            try { document = XDocument.Parse(settingsXml); }
            catch (System.Xml.XmlException) { return ("", "", Array.Empty<JvmTestProjectSettings>()); }
            var element = document.Descendants(RunSettingsName).FirstOrDefault();
            if (element == null) return ("", "", Array.Empty<JvmTestProjectSettings>());
            var projects = element.Elements("Project").Select(p => new JvmTestProjectSettings((string?)p.Attribute("Path") ?? "", (string?)p.Attribute("GradleRoot") ?? "", (string?)p.Attribute("JavaHome") ?? ""))
                .Where(p => p.ProjectFile.Length != 0).ToList();
            return (((string?)element.Element("DebugPipe") ?? "").Trim(), ((string?)element.Element("Script") ?? "").Trim(), projects);
        }

        /// <summary>One request line: <c>attach</c>, JDWP port, project file, test source (fields escaped like the Gradle protocol).</summary>
        public static string AttachRequest(int port, string projectFile, string source) =>
            string.Join("\t", new[] { "attach", port.ToString(System.Globalization.CultureInfo.InvariantCulture), projectFile, source }.Select(GradleTestProtocol.Escape));

        public static (int Port, string ProjectFile, string Source)? ParseAttachRequest(string? line)
        {
            if (line == null) return null;
            var fields = GradleTestProtocol.Split(line);
            if (fields.Count != 4 || fields[0] != "attach" || !int.TryParse(fields[1], out var port) || port < 1 || port > 65535) return null;
            return (port, fields[2], fields[3]);
        }

        /// <summary>Reply line: <c>ok</c>, or <c>error</c> and a message.</summary>
        public static string Reply(string? error) => error == null ? "ok" : "error\t" + GradleTestProtocol.Escape(error);

        /// <summary>Null when the debugger attached, otherwise the error message.</summary>
        public static string? ParseReply(string? line)
        {
            if (line == "ok") return null;
            if (line == null) return "Visual Studio closed the debug request.";
            var fields = GradleTestProtocol.Split(line);
            return fields.Count >= 2 && fields[0] == "error" ? fields[1] : "Unexpected reply from Visual Studio: " + line;
        }
    }
}