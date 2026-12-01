using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Vistudio.Core;
using Vistudio.Core.Projects;
using Vistudio.Core.Testing;

namespace Vistudio
{
    /// <summary>
    /// "Run test" / "Debug test" lenses: runs the test (or test class) under the lens with Gradle through the package's
    /// shared Gradle gate, prints results to the Kotlin Output pane (failures as clickable <c>file(line):</c> lines) and,
    /// for Debug, attaches the Kotlin debugger to the suspended JVM test fork. Test Explorer shows its own runs.
    /// </summary>
    [Export, PartCreationPolicy(CreationPolicy.Shared)]
    internal sealed class KotlinTestLensRunner
    {
        private readonly KotlinEnvironment environment;
        private readonly KotlinDebugCoordinator coordinator;
        private readonly IServiceProvider services;

        [ImportingConstructor]
        public KotlinTestLensRunner(KotlinEnvironment environment, KotlinDebugCoordinator coordinator, [Import(typeof(SVsServiceProvider))] IServiceProvider services)
        { this.environment = environment; this.coordinator = coordinator; this.services = services; }

        /// <param name="line">1-based line of the test's name.</param>
        internal async Task RunAsync(string file, int line, bool debug)
        {
            try
            {
                var folder = await environment.GetFolderAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var full = Path.GetFullPath(file);
                var projectFile = environment.LoadedProjectFiles
                    .Where(p => full.StartsWith(Path.GetDirectoryName(p)!.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => p.Length).FirstOrDefault();
                SaveDocuments();
                var (project, javaHome) = await Task.Run(() =>
                {
                    projectFile ??= folder != null ? KotlinProjectFile.Find(folder) : null;
                    if (projectFile != null)
                    {
                        var settings = KotlinSettings.LoadForProjectFile(projectFile);
                        return (JvmTestProject.Load(KotlinProjectFile.Load(projectFile)), settings.GradleJavaHome ?? "");
                    }
                    if (folder == null) throw new InvalidOperationException("Open the Gradle project folder or its .kotlinproj before running tests.");
                    var folderSettings = KotlinSettings.LoadForFolder(folder);
                    return (JvmTestProject.ForGradleRoot(KotlinEnvironment.ResolveGradleRoot(folder, folderSettings.GradleRoot)), folderSettings.GradleJavaHome ?? "");
                });
                var tests = JvmTestScanner.Scan(full, File.ReadAllText(full)).Where(t => t.Line == line).ToList();
                // A class lens runs the class; a function lens its test (a Kotest test runs with its spec).
                var selection = tests.Where(t => t.IsClass).Take(1).ToList();
                if (selection.Count == 0) selection = tests.Take(1).ToList();
                if (selection.Count == 0) throw new InvalidOperationException("No test at line " + line + " of " + Path.GetFileName(full) + ".");
                var shell = services.GetService(typeof(SVsShell)) as IVsShell ?? throw new InvalidOperationException("Visual Studio shell unavailable.");
                var packageId = typeof(KotlinPackage).GUID;
                ErrorHandler.ThrowOnFailure(shell.LoadPackage(ref packageId, out var loaded));
                var package = (KotlinPackage)loaded;
                await environment.ShowOutputAsync();
                await package.RunExclusiveGradleAsync(token => RunPlanAsync(project, javaHome, full, selection, debug, token));
            }
            catch (Exception e)
            {
                environment.Log("Kotlin tests: " + e.Message);
                await environment.ShowOutputAsync();
            }
        }

        private void SaveDocuments()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(services.GetService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte) || dte.Documents == null) return;
            foreach (EnvDTE.Document document in dte.Documents)
                if (!document.Saved) document.Save();
        }

        private async Task<bool> RunPlanAsync(JvmTestProject project, string javaHome, string file, System.Collections.Generic.IReadOnlyList<JvmTest> selection, bool debug, CancellationToken token)
        {
            var plan = JvmTestPlan.Create(project, selection, debug);
            foreach (var entry in plan.NotRun) environment.Log("Kotlin tests: " + entry.Value);
            var passed = 0; var failed = 0; var skipped = 0;
            foreach (var group in plan.Groups)
            {
                using (var run = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    int? port = group.Debug ? JvmTestRunner.FreePort() : (int?)null;
                    var start = JvmTestRunner.Command(project, javaHome, KotlinTestRunSettings.Script, group, port);
                    environment.Log((debug ? "Debugging" : "Running") + " " + string.Join(", ", selection.Select(t => t.FullyQualifiedName)) + " with Gradle " + string.Join(" ", group.Tasks.Select(t => t.Path)) + " in " + project.GradleRoot);
                    Task? attach = null;
                    var exit = await JvmTestRunner.RunAsync(start, environment.Log, e =>
                    {
                        if (e.Kind != GradleTestEventKind.Finished) return;
                        var name = e.ClassName.Replace('$', '.') + "." + (e.DisplayName.Length != 0 ? e.DisplayName : e.Name);
                        switch (e.Outcome)
                        {
                            case GradleTestOutcome.Passed: Interlocked.Increment(ref passed); environment.Log("  Passed   " + name + " (" + (int)e.Duration.TotalMilliseconds + " ms)"); break;
                            case GradleTestOutcome.Skipped: Interlocked.Increment(ref skipped); environment.Log("  Skipped  " + name); break;
                            default:
                                Interlocked.Increment(ref failed);
                                var frame = project.FirstSourceFrame(e.StackTrace);
                                var location = frame != null ? frame.Value.Path + "(" + frame.Value.Line + "): " : "";
                                environment.Log("  " + location + "error: Failed " + name + ": " + e.Message);
                                if (e.StackTrace.Length != 0) environment.Log(project.ToVisualStudioStackTrace(e.StackTrace));
                                break;
                        }
                    }, listening =>
                    {
                        attach = Task.Run(async () =>
                        {
                            var error = await coordinator.AttachAsync(file, listening, "Kotlin test " + selection[0].FullyQualifiedName, run.Token).ConfigureAwait(false);
                            if (error != null)
                            {
                                environment.Log("Kotlin tests: cannot attach the Kotlin debugger: " + error);
                                run.Cancel(); // The test JVM waits for a debugger forever otherwise.
                            }
                        });
                    }, run.Token).ConfigureAwait(false);
                    if (attach != null) await attach.ConfigureAwait(false);
                    if (exit != 0) environment.Log("Gradle test run FAILED (exit " + exit + "). See output above.");
                }
            }
            environment.Log("Tests: " + passed + " passed, " + failed + " failed, " + skipped + " skipped.");
            return failed == 0;
        }
    }
}