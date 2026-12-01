using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Xml.XPath;
using Microsoft.VisualStudio.TestWindow.Extensibility;
using Vistudio.Core;
using Vistudio.Core.Projects;
using Vistudio.Core.Testing;

namespace Vistudio
{
    /// <summary>
    /// Adds the Vistudio element to every Test Explorer run's settings: the debug pipe of this Visual Studio instance,
    /// the Gradle test script of the installed extension, and each project's effective Gradle root and JDK (Tools >
    /// Options, the .kotlinproj and .vs/settings.json applied), which the adapter in the test host cannot compute.
    /// </summary>
    [Export(typeof(IRunSettingsService))]
    [PartCreationPolicy(CreationPolicy.Shared)]
    internal sealed class KotlinTestRunSettings : IRunSettingsService
    {
        private readonly KotlinTestDebugBridge bridge;
        private readonly KotlinTestContainerDiscoverer containers;

        [ImportingConstructor]
        public KotlinTestRunSettings(KotlinTestDebugBridge bridge, KotlinTestContainerDiscoverer containers) { this.bridge = bridge; this.containers = containers; }

        public string Name => JvmTestAdapterContract.RunSettingsName;

        internal static string Script => Path.Combine(Path.GetDirectoryName(typeof(KotlinTestRunSettings).Assembly.Location)!, "Build", "TestRun.gradle");

        public IXPathNavigable AddRunSettings(IXPathNavigable inputRunSettingDocument, IRunSettingsConfigurationInfo configurationInfo, ILogger log)
        {
            var navigator = inputRunSettingDocument.CreateNavigator();
            var document = XDocument.Parse(navigator.OuterXml);
            var root = document.Root ?? new XElement("RunSettings");
            if (document.Root == null) document.Add(root);
            var projects = (configurationInfo?.TestContainers?.Select(c => c.Source) ?? Enumerable.Empty<string>()).Concat(containers.ProjectFiles)
                .Where(p => p.EndsWith(JvmTestAdapterContract.ContainerExtension, StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(p =>
                {
                    try
                    {
                        var settings = KotlinSettings.LoadForProjectFile(p);
                        return new JvmTestProjectSettings(p, KotlinEnvironment.ResolveGradleRoot(Path.GetDirectoryName(p)!, settings.GradleRoot), settings.GradleJavaHome ?? "");
                    }
                    catch (Exception) { return new JvmTestProjectSettings(p, KotlinProjectFile.Load(p).GradleRoot, ""); }
                }).ToList();
            root.Elements(JvmTestAdapterContract.RunSettingsName).Remove();
            root.Add(JvmTestAdapterContract.CreateRunSettings(bridge.EnsureStarted(), Script, projects));
            var result = new System.Xml.XmlDocument();
            using (var reader = document.CreateReader()) result.Load(reader);
            return result;
        }
    }
}