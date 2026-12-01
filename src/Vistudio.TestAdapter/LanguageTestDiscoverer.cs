using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Vistudio.Core.Testing;

namespace Vistudio.TestAdapter
{
    /// <summary>
    /// The one discoverer of the test adapter. It lists the tests of Zig, Rust, Dart, Kotlin and Java, C and C++ projects
    /// (the project files Visual Studio's container discoverers pass) by scanning their test sources; no build or runner
    /// process is needed. Kotlin containers (<c>.kotlinproj</c>) go to <see cref="JvmTestDiscovery"/>. A language whose
    /// "Run Tests" setting is off lists nothing.
    /// </summary>
    [FileExtension(".zigproj")]
    [FileExtension(".rustproj")]
    [FileExtension(".dartproj")]
    [FileExtension(JvmTestAdapterContract.ContainerExtension)]
    [FileExtension(".cproj")]
    [FileExtension(".cppproj")]
    [DefaultExecutorUri(TestAdapterContract.ExecutorUri)]
    public sealed class LanguageTestDiscoverer : ITestDiscoverer
    {
        static LanguageTestDiscoverer() => HostAssemblies.Register();

        public void DiscoverTests(IEnumerable<string> sources, IDiscoveryContext discoveryContext, IMessageLogger logger, ITestCaseDiscoverySink discoverySink)
        {
            sources = sources.ToList();
            JvmTestDiscovery.Discover(sources, discoveryContext, logger, discoverySink);
            var settings = TestSettings.LoadGlobal();
            foreach (var source in sources)
            {
                if (!TestProject.ProjectExtensions.Contains(Path.GetExtension(source).ToLowerInvariant())) continue;
                try
                {
                    var (project, choice, tests) = Load(source, settings, logger);
                    if (project == null) continue;
                    foreach (var test in tests) discoverySink.SendTestCase(TestCases.Create(test, project, source, choice));
                    logger.SendMessage(TestMessageLevel.Informational, "Vistudio tests: " + tests.Count + " " + TestLanguages.DisplayName(project.Language) + " tests in " + project.Name + " (" + choice!.Description + ").");
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    logger.SendMessage(TestMessageLevel.Error, "Vistudio tests: cannot discover the tests of " + source + ": " + e.Message);
                }
            }
        }

        /// <summary>The project of a container, its runner and its tests; a null project when tests are off for its language.</summary>
        internal static (TestProject? Project, TestRunnerChoice? Choice, IReadOnlyList<TestCaseInfo> Tests) Load(string source, TestSettings settings, IMessageLogger? logger)
        {
            var project = TestProject.Load(source);
            var languageSettings = settings.For(project.Language);
            if (!languageSettings.Enabled)
            {
                logger?.SendMessage(TestMessageLevel.Informational, "Vistudio tests: Run Tests is off for " + TestLanguages.DisplayName(project.Language) + " (Tools > Options > Vistudio > Tests); skipping " + source + ".");
                return (null, null, Array.Empty<TestCaseInfo>());
            }
            var choice = TestRunnerDetector.Detect(project, languageSettings, TestToolLocator.ForProject(project));
            if (!choice.CanRun) logger?.SendMessage(TestMessageLevel.Warning, "Vistudio tests: " + project.Name + ": " + choice.Problem);
            var tests = project.Discover(choice.Framework, message => logger?.SendMessage(TestMessageLevel.Warning, "Vistudio tests: " + message));
            return (project, choice, tests);
        }
    }
}
