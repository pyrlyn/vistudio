using System;
using System.ComponentModel.Design;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Vistudio.Core.Testing;
using Task = System.Threading.Tasks.Task;

namespace Vistudio.Testing
{
    /// <summary>
    /// Test runners for Zig, Rust, Dart, Kotlin, C and C++: Tools &gt; Options &gt; Vistudio &gt; Tests, and Run Tests /
    /// Cancel Tests on a source file in Solution Explorer and the editor. The project context menu's Run Tests lives
    /// with each project type (LanguagesPackage, KotlinPackage); lenses and Test Explorer need no package.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [ProvideMenuResource("TestMenus.ctmenu", 1)]
    [ProvideOptionPage(typeof(TestsOptionsPage), "Vistudio", "Tests", 0, 0, true)]
    [ProvideAutoLoad(UIContextGuids80.SolutionExists, PackageAutoLoadFlags.BackgroundLoad)]
    [Guid(PackageGuid)]
    public sealed class TestsPackage : AsyncPackage
    {
        internal const string PackageGuid = "1a3d05ad-f92a-477a-b6a2-d3e8584de674";
        private static readonly Guid CommandSet = new Guid("c424e04b-4596-4b72-808e-bc9bf7ebb5e9");
        private const int RunFileTests = 0x0100, CancelTests = 0x0101;
        private TestService service = null!;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            var components = await GetServiceAsync(typeof(SComponentModel)) as IComponentModel
                ?? throw new InvalidOperationException("Visual Studio component model is unavailable.");
            service = components.GetService<TestService>();
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            if (!(await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)) return;

            var run = new OleMenuCommand((_, __) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var file = SelectedFile();
                if (file != null) JoinableTaskFactory.RunAsync(() => service.RunFileAsync(file)).FileAndForget("Vistudio/Tests/RunFile");
            }, new CommandID(CommandSet, RunFileTests));
            run.BeforeQueryStatus += (_, __) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    var file = SelectedFile();
                    var visible = file != null && TestService.IsEnabled(file) && HasTests(file);
                    run.Visible = visible;
                    run.Enabled = visible && !service.IsBusy;
                    if (visible) run.Text = "Run Tests in " + Path.GetFileName(file);
                }
                catch (Exception e) when (!(e is OutOfMemoryException)) { run.Visible = run.Enabled = false; service.Log("Run Tests status failed: " + e.Message); }
            };
            commands.AddCommand(run);

            var cancel = new OleMenuCommand((_, __) => service.Cancel(), new CommandID(CommandSet, CancelTests));
            cancel.BeforeQueryStatus += (_, __) => cancel.Visible = cancel.Enabled = service.IsBusy;
            commands.AddCommand(cancel);
        }

        /// <summary>A quick source scan: the command shows only on files that declare tests.</summary>
        private static bool HasTests(string file)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > 2_000_000) return false;
                return TestCodeElement.Scan(file, File.ReadAllText(file)).Count != 0;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        /// <summary>The source file of the editor (when it has focus) or of the Solution Explorer selection.</summary>
        private string? SelectedFile()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dte = GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE; // null outside a full shell: the selection below still works
            try
            {
                if (dte?.ActiveWindow?.Type == EnvDTE.vsWindowType.vsWindowTypeDocument && dte.ActiveDocument?.FullName is string active && TestLanguages.ForFile(active) != null)
                    return active;
            }
            catch (COMException) { }
            if (!(GetService(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection selection)) return null;
            if (ErrorHandler.Failed(selection.GetCurrentSelection(out var hierarchyPointer, out var itemid, out _, out var container))) return null;
            try
            {
                if (hierarchyPointer == IntPtr.Zero || itemid == VSConstants.VSITEMID_SELECTION) return null;
                var hierarchy = Marshal.GetObjectForIUnknown(hierarchyPointer);
                string? path = null;
                if (hierarchy is IVsProject project && ErrorHandler.Succeeded(project.GetMkDocument(itemid, out var document))) path = document;
                else if (hierarchy is IVsHierarchy h && ErrorHandler.Succeeded(h.GetCanonicalName(itemid, out var canonical))) path = canonical;
                return path != null && File.Exists(path) && TestLanguages.ForFile(path) != null ? path : null;
            }
            finally
            {
                if (hierarchyPointer != IntPtr.Zero) Marshal.Release(hierarchyPointer);
                if (container != IntPtr.Zero) Marshal.Release(container);
            }
        }
    }
}
