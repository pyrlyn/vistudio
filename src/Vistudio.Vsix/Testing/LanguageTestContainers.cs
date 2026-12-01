using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestWindow.Extensibility;
using Microsoft.VisualStudio.TestWindow.Extensibility.Model;
using Vistudio.Core.Testing;

namespace Vistudio.Testing
{
    /// <summary>
    /// Gives Test Explorer one container per open Zig, Rust, Dart, C and C++ project (its project file); Kotlin projects get theirs from
    /// <see cref="KotlinTestContainerDiscoverer"/>. The one out-of-process adapter (Vistudio.TestAdapter) discovers and runs each container's tests. Solution changes,
    /// test-setting changes and source edits under a project mark containers changed, so Test Explorer discovers again.
    /// </summary>
    [Export(typeof(ITestContainerDiscoverer))]
    [PartCreationPolicy(CreationPolicy.Shared)]
    internal sealed class LanguageTestContainerDiscoverer : ITestContainerDiscoverer, IVsSolutionEvents, IDisposable
    {
        internal const string ExecutorUriText = JvmTestAdapterContract.ExecutorUri;
        private static readonly string[] WatchedExtensions = { ".zig", ".rs", ".dart", ".c", ".cpp", ".cc", ".cxx", ".c++", ".h", ".hpp", ".toml", ".yaml", ".txt" };
        private static LanguageTestContainerDiscoverer? instance;
        private readonly object gate = new object();
        private readonly Dictionary<string, DateTime> stamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource? pending;
        private uint cookie;
        private int started;

        [ImportingConstructor]
        public LanguageTestContainerDiscoverer() => instance = this;

        public Uri ExecutorUri { get; } = new Uri(ExecutorUriText);

        public event EventHandler? TestContainersUpdated;

        public IEnumerable<ITestContainer> TestContainers
        {
            get
            {
                Start();
                lock (gate) return stamps.Select(s => (ITestContainer)new LanguageTestContainer(this, s.Key, s.Value)).ToList();
            }
        }

        /// <summary>The project files of open projects that hold tests (loaded from the solution); UI thread.</summary>
        internal static IReadOnlyList<string> OpenProjectFiles()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<string>();
            if (!(Package.GetGlobalService(typeof(SVsSolution)) is IVsSolution solution)) return result;
            var none = Guid.Empty;
            if (ErrorHandler.Failed(solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref none, out var projects)) || projects == null) return result;
            var one = new IVsHierarchy[1];
            while (projects.Next(1, one, out var fetched) == VSConstants.S_OK && fetched == 1)
            {
                if (!(one[0] is IVsProject project) || ErrorHandler.Failed(project.GetMkDocument((uint)VSConstants.VSITEMID.Root, out var file)) || string.IsNullOrEmpty(file)) continue;
                if (TestProject.ProjectExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()) && File.Exists(file)) result.Add(Path.GetFullPath(file));
            }
            return result;
        }

        /// <summary>Test settings were saved: languages may have been turned on or off.</summary>
        internal static void SettingsChanged() => instance?.Touch(null);

        private void Start()
        {
            if (Interlocked.Exchange(ref started, 1) != 0) return;
#pragma warning disable VSSDK007 // Detached: the first refresh raises TestContainersUpdated when it finds projects.
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (Package.GetGlobalService(typeof(SVsSolution)) is IVsSolution solution) solution.AdviseSolutionEvents(this, out cookie);
                Refresh();
            }).FileAndForget("Vistudio/TestContainers");
#pragma warning restore VSSDK007
        }

        private void Refresh()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var projects = OpenProjectFiles();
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
                    try { watchers[project] = Watch(project); }
                    catch (Exception e) when (e is IOException || e is ArgumentException || e is UnauthorizedAccessException) { }
                    changed = true;
                }
            }
            if (changed) TestContainersUpdated?.Invoke(this, EventArgs.Empty);
        }

        private FileSystemWatcher Watch(string projectFile)
        {
            var watcher = new FileSystemWatcher(Path.GetDirectoryName(projectFile)!) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName };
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
            if (!WatchedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) && !string.Equals(path, projectFile, StringComparison.OrdinalIgnoreCase)) return;
            var separator = Path.DirectorySeparatorChar;
            foreach (var output in new[] { "build", "target", "zig-out", ".zig-cache", "zig-cache", ".dart_tool", "out", "bin", "obj" })
                if (path.IndexOf(separator + output + separator, StringComparison.OrdinalIgnoreCase) >= 0) return;
            Touch(projectFile);
        }

        /// <summary>Marks one container (or all) changed after edits settle (Save All arrives in bursts).</summary>
        private void Touch(string? projectFile)
        {
            CancellationTokenSource source;
            lock (gate) { pending?.Cancel(); pending = source = new CancellationTokenSource(); }
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(1500, source.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                lock (gate)
                    foreach (var key in stamps.Keys.ToList())
                        if (projectFile == null || string.Equals(key, projectFile, StringComparison.OrdinalIgnoreCase)) stamps[key] = DateTime.UtcNow;
                TestContainersUpdated?.Invoke(this, EventArgs.Empty);
            });
        }

        // Solution events: projects opened, closed, loaded or unloaded change the container list.
        public int OnAfterOpenProject(IVsHierarchy pHierarchy, int fAdded) { ThreadHelper.ThrowIfNotOnUIThread(); Refresh(); return VSConstants.S_OK; }
        public int OnQueryCloseProject(IVsHierarchy pHierarchy, int fRemoving, ref int pfCancel) => VSConstants.S_OK;
        public int OnBeforeCloseProject(IVsHierarchy pHierarchy, int fRemoved) => VSConstants.S_OK;
        public int OnAfterLoadProject(IVsHierarchy pStubHierarchy, IVsHierarchy pRealHierarchy) { ThreadHelper.ThrowIfNotOnUIThread(); Refresh(); return VSConstants.S_OK; }
        public int OnQueryUnloadProject(IVsHierarchy pRealHierarchy, ref int pfCancel) => VSConstants.S_OK;
        public int OnBeforeUnloadProject(IVsHierarchy pRealHierarchy, IVsHierarchy pStubHierarchy) => VSConstants.S_OK;
        public int OnAfterOpenSolution(object pUnkReserved, int fNewSolution) { ThreadHelper.ThrowIfNotOnUIThread(); Refresh(); return VSConstants.S_OK; }
        public int OnQueryCloseSolution(object pUnkReserved, ref int pfCancel) => VSConstants.S_OK;
        public int OnBeforeCloseSolution(object pUnkReserved) => VSConstants.S_OK;
        public int OnAfterCloseSolution(object pUnkReserved) { ThreadHelper.ThrowIfNotOnUIThread(); Refresh(); return VSConstants.S_OK; }

        public void Dispose()
        {
            lock (gate)
            {
                foreach (var watcher in watchers.Values) watcher.Dispose();
                watchers.Clear();
            }
            if (cookie != 0)
            {
#pragma warning disable VSTHRD010 // Disposal happens at shutdown on the UI thread.
                (Package.GetGlobalService(typeof(SVsSolution)) as IVsSolution)?.UnadviseSolutionEvents(cookie);
#pragma warning restore VSTHRD010
                cookie = 0;
            }
        }
    }

    /// <summary>A project file as a Test Explorer container; the time stamp tells Test Explorer when to discover again.</summary>
    internal sealed class LanguageTestContainer : ITestContainer
    {
        private readonly DateTime stamp;

        public LanguageTestContainer(ITestContainerDiscoverer discoverer, string source, DateTime stamp)
        { Discoverer = discoverer; Source = source; this.stamp = stamp; }

        public ITestContainerDiscoverer Discoverer { get; }
        public string Source { get; }
        // The tests run in their own tool's processes, not in the test host; native Debug attaches to the test program.
        public IEnumerable<Guid> DebugEngines => new[] { VSConstants.DebugEnginesGuids.NativeOnly_guid };
        public FrameworkVersion TargetFramework => FrameworkVersion.Framework45;
        public Architecture TargetPlatform => Architecture.AnyCPU;
        public bool IsAppContainerTestContainer => false;
        public IDeploymentData? DeployAppContainer() => null;

        public int CompareTo(ITestContainer other)
        {
            if (!(other is LanguageTestContainer container)) return -1;
            var source = string.Compare(Source, container.Source, StringComparison.OrdinalIgnoreCase);
            return source != 0 ? source : stamp.CompareTo(container.stamp);
        }

        public ITestContainer Snapshot() => new LanguageTestContainer(Discoverer, Source, stamp);
    }
}
