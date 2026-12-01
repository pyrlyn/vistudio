using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Vistudio.Core.Testing;

namespace Vistudio.TestAdapter
{
    /// <summary>
    /// Lists the tests of a Kotlin project (.kotlinproj container from Visual Studio's container discoverer) by scanning
    /// its test source folders: JUnit 5, JUnit 4, kotlin.test, TestNG and Kotest, in Kotlin and Java. No Gradle run.
    /// <see cref="LanguageTestDiscoverer"/> hands the Kotlin containers to it.
    /// </summary>
    internal static class JvmTestDiscovery
    {
        internal static bool IsContainer(string source) => source.EndsWith(JvmTestAdapterContract.ContainerExtension, StringComparison.OrdinalIgnoreCase);

        internal static void Discover(IEnumerable<string> sources, IDiscoveryContext discoveryContext, IMessageLogger logger, ITestCaseDiscoverySink discoverySink)
        {
            var settings = JvmTestAdapterContract.ReadRunSettings(discoveryContext?.RunSettings?.SettingsXml).Projects;
            foreach (var source in sources)
            {
                if (!IsContainer(source)) continue;
                try
                {
                    var (project, _) = JvmTestCases.LoadProject(source, settings, logger);
                    var count = 0;
                    foreach (var test in JvmTestScanner.TestCases(project.Discover(message => logger.SendMessage(TestMessageLevel.Warning, message))))
                    {
                        discoverySink.SendTestCase(JvmTestCases.Create(test, source));
                        count++;
                    }
                    logger.SendMessage(TestMessageLevel.Informational, "Kotlin tests: " + count + " tests in " + source);
                }
                catch (Exception e)
                {
                    logger.SendMessage(TestMessageLevel.Error, "Kotlin tests: cannot discover tests of " + source + ": " + e.Message);
                }
            }
        }
    }
}