using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestWindow.Extensibility;
using Microsoft.VisualStudio.TestWindow.Extensibility.Model;
using Vistudio.Core.Projects;
using Vistudio.Core.Testing;

namespace Vistudio
{
    /// <summary>
    /// Gives Test Explorer one test container per Kotlin project: every loaded .kotlinproj, plus the vistudio.kotlinproj of
    /// an open folder. The out-of-process adapter (Vistudio.Kotlin.TestAdapter) discovers and runs the tests of each
    /// container. Source, build-script and project-file changes under a project mark its container changed, so Test
    /// Explorer discovers it again.
    /// </summary>
    [Export(typeof(ITestContainerDiscoverer))]
    [Export(typeof(KotlinTestContainerDiscoverer))]
    [PartCreationPolicy(CreationPolicy.Shared)]
    internal sealed class KotlinTestContainerDiscoverer : ITestContainerDiscoverer, IDisposable
    {
        private static readonly string[] WatchedExtensions = { ".kt", ".java", ".kts", ".gradle", ".kotlinproj" };
        private readonly KotlinEnvironment environment;
        private readonly object gate = new object();
        private readonly Dictionary<string, DateTime> stamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? pending;
        private int started;

        [ImportingConstructor]
        public KotlinTestContainerDiscoverer(KotlinEnvironment environment) => this.environment = environment;

        public Uri ExecutorUri { get; } = new Uri(JvmTestAdapterContract.ExecutorUri);

        public event EventHandler? TestContainersUpdated;

        public IEnumerable<ITestContainer> TestContainers
        {
            get
            {
                Start();
                lock (gate) return stamps.Select(s => (ITestContainer)new KotlinTestContainer(this, s.Key, s.Value)).ToList();
            }
        }

        /// <summary>The current container project files (for run settings).</summary>
        internal IReadOnlyList<string> ProjectFiles { get { Start(); lock (gate) return stamps.Keys.ToList(); } }

        private void Start()
        {
            if (Interlocked.Exchange(ref started, 1) != 0) return;
#pragma warning disable VSSDK007 // Detached: the first refresh raises TestContainersUpdated when it finds projects.
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                environment.ProjectsChanged += () => ThreadHelper.JoinableTaskFactory.RunAsync(RefreshAsync).FileAndForget("Vistudio/TestContainers");
                environment.WorkspaceChanged += RefreshAsync;
                await RefreshAsync();
            }).FileAndForget("Vistudio/TestContainers");
#pragma warning restore VSSDK007
        }

        private async Task RefreshAsync()
        {
            var folder = await environment.GetFolderAsync();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var projects = environment.LoadedProjectFiles.ToList();
            if (folder != null && projects.Count == 0)
            {
                var found = await Task.Run(() => KotlinProjectFile.Find(folder));
                if (found != null) projects.Add(found);
            }
            var changed = false;
            lock (gate)
            {
                foreach (var removed in stamps.Keys.Where(k => !projects.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
                {
                    stamps.Remove(removed);
                    if (watchers.TryGetValue(removed, out var watcher)) { watcher.Dispose(); watchers.Remove(removed); }
                    changed = true;
                }
                foreach (var project in projects.Where(p => !stamps.ContainsKey(p)))
                {
                    stamps[project] = DateTime.UtcNow;
                    watchers[project] = Watch(project);
                    changed = true;
                }
            }
            if (changed) TestContainersUpdated?.Invoke(this, EventArgs.Empty);
        }

        private FileSystemWatcher Watch(string projectFile)
        {
            var directory = Path.GetDirectoryName(projectFile)!;
            var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName };
            FileSystemEventHandler onChange = (_, e) => Changed(projectFile, e.FullPath);
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += (_, e) => Changed(projectFile, e.FullPath);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        private void Changed(string projectFile, string path)
        {
            if (!WatchedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) return;
            var separator = Path.DirectorySeparatorChar;
            if (path.IndexOf(separator + "build" + separator, StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf(separator + ".gradle" + separator, StringComparison.OrdinalIgnoreCase) >= 0) return;
            CancellationTokenSource source;
            lock (gate)
            {
                if (!stamps.ContainsKey(projectFile)) return;
                pending?.Cancel();
                pending = source = new CancellationTokenSource();
            }
            // Saves come in bursts (Save All, Gradle import rewriting the project file): rediscover once after they settle.
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(1500, source.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                lock (gate) foreach (var key in stamps.Keys.ToList()) stamps[key] = DateTime.UtcNow;
                TestContainersUpdated?.Invoke(this, EventArgs.Empty);
            });
        }

        public void Dispose()
        {
            lock (gate)
            {
                foreach (var watcher in watchers.Values) watcher.Dispose();
                watchers.Clear();
            }
        }
    }

    /// <summary>A .kotlinproj as a Test Explorer container; the time stamp tells Test Explorer when to discover again.</summary>
    internal sealed class KotlinTestContainer : ITestContainer
    {
        private readonly DateTime stamp;

        public KotlinTestContainer(ITestContainerDiscoverer discoverer, string source, DateTime stamp)
        { Discoverer = discoverer; Source = source; this.stamp = stamp; }

        public ITestContainerDiscoverer Discoverer { get; }
        public string Source { get; }
        // The tests run in Gradle's JVM, not in the test host; Debug attaches the Kotlin debugger to that JVM itself.
        public IEnumerable<Guid> DebugEngines => Array.Empty<Guid>();
        public FrameworkVersion TargetFramework => FrameworkVersion.Framework45;
        public Architecture TargetPlatform => Architecture.AnyCPU;
        public bool IsAppContainerTestContainer => false;
        public IDeploymentData? DeployAppContainer() => null;

        public int CompareTo(ITestContainer other)
        {
            if (!(other is KotlinTestContainer container)) return -1;
            var source = string.Compare(Source, container.Source, StringComparison.OrdinalIgnoreCase);
            return source != 0 ? source : stamp.CompareTo(container.stamp);
        }

        public ITestContainer Snapshot() => new KotlinTestContainer(Discoverer, Source, stamp);
    }
}