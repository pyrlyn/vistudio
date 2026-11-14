using System;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vistudio.Core.Testing;

namespace Vistudio
{
    /// <summary>
    /// Named pipe through which the test adapter (in Visual Studio's test host) asks this Visual Studio instance to attach
    /// the Kotlin debugger to a suspended Gradle test JVM. Only the current user can connect. One request per connection.
    /// </summary>
    [Export, PartCreationPolicy(CreationPolicy.Shared)]
    internal sealed class KotlinTestDebugBridge : IDisposable
    {
        private readonly KotlinDebugCoordinator coordinator;
        private readonly KotlinEnvironment environment;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly string name = JvmTestAdapterContract.PipeName(Process.GetCurrentProcess().Id);
        private int started;

        [ImportingConstructor]
        public KotlinTestDebugBridge(KotlinDebugCoordinator coordinator, KotlinEnvironment environment) { this.coordinator = coordinator; this.environment = environment; }

        /// <summary>Starts listening (once) and returns the pipe name for the run settings.</summary>
        internal string EnsureStarted()
        {
            if (Interlocked.Exchange(ref started, 1) == 0) _ = Task.Run(ListenAsync);
            return name;
        }

        private NamedPipeServerStream CreateServer()
        {
            var security = new PipeSecurity();
            var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No user identity for the test debug pipe.");
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 4096, 4096, security);
        }

        private async Task ListenAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                NamedPipeServerStream server;
                try
                {
                    server = CreateServer();
                    await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e)
                {
                    environment.Log("Kotlin tests: debug pipe error: " + e.Message);
                    try { await Task.Delay(1000, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    continue;
                }
                _ = Task.Run(() => ServeAsync(server));
            }
        }

        private async Task ServeAsync(NamedPipeServerStream server)
        {
            using (server)
            {
                try
                {
                    var reader = new StreamReader(server, new UTF8Encoding(false));
                    var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    var request = JvmTestAdapterContract.ParseAttachRequest(await reader.ReadLineAsync().ConfigureAwait(false));
                    string? error;
                    if (request == null) error = "Malformed debug request.";
                    else
                    {
                        var source = File.Exists(request.Value.Source) ? request.Value.Source : request.Value.ProjectFile;
                        error = await coordinator.AttachAsync(source, request.Value.Port, "Kotlin tests (" + Path.GetFileName(request.Value.ProjectFile) + ")", stop.Token).ConfigureAwait(false);
                    }
                    await writer.WriteLineAsync(JvmTestAdapterContract.Reply(error)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is OperationCanceledException)
                {
                    environment.Log("Kotlin tests: debug request failed: " + e.Message);
                }
            }
        }

        public void Dispose() => stop.Cancel();
    }
}