using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Vistudio.Core
{
    // Owns one process tree, never a machine-wide Java or Gradle process name.
    public sealed class OwnedProcess : IDisposable
    {
        private readonly Process process;
        private readonly ProcessJob job;
        // A shared job outlives this process: processes it leaves behind (a Gradle daemon) end with the job's owner.
        private readonly bool ownsJob;
        private readonly TaskCompletionSource<int> exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool disposed;
        public Stream Input => process.StandardInput.BaseStream;
        public Stream Output => process.StandardOutput.BaseStream;
        public StreamReader Error => process.StandardError;
        public Task<int> Exit => exited.Task;
        public int Id => process.Id;
        /// <summary>The ids of this process and every descendant still running (members of its job object).</summary>
        public int[] TreeProcessIds() => disposed ? Array.Empty<int>() : job.ProcessIds();

        public OwnedProcess(ProcessStartInfo start) : this(start, null) { }

        internal OwnedProcess(ProcessStartInfo start, ProcessJob? sharedJob)
        {
            ownsJob = sharedJob == null;
            job = sharedJob ?? new ProcessJob();
            process = new Process { StartInfo = start, EnableRaisingEvents = true };
            // Exited runs on the thread pool and can arrive after Dispose (StopAsync returns once the job ended the tree, or the
            // process ended during construction after the exit code was taken); reading ExitCode then throws and would crash the
            // host (Visual Studio's test host too).
            process.Exited += (_, __) =>
            {
                try { exited.TrySetResult(process.ExitCode); }
                catch (InvalidOperationException) { exited.TrySetResult(-1); }
            };
            try
            {
                if (!process.Start()) throw new InvalidOperationException("Could not start " + start.FileName);
                if (!process.HasExited) job.Assign(process.Handle);
                if (process.HasExited) exited.TrySetResult(process.ExitCode);
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                if (ownsJob) job.Dispose();
                process.Dispose(); throw;
            }
        }

        public async Task StopAsync()
        {
            if (disposed) return;
            if (ownsJob) job.Terminate();
            if (process.HasExited) return;
            // --no-daemon keeps each Gradle invocation's worker in its own tree.
            using (var killer = new Process
            {
                StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    "/PID " + process.Id + " /T /F")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }
            })
            {
                killer.Start();
                var output = killer.StandardOutput.ReadToEndAsync();
                var error = killer.StandardError.ReadToEndAsync();
                await Task.WhenAll(output, error).ConfigureAwait(false);
                await Task.Run(() => killer.WaitForExit()).ConfigureAwait(false);
            }
            if (await Task.WhenAny(Exit, Task.Delay(5000)).ConfigureAwait(false) != Exit)
                throw new IOException("The owned process could not be stopped. PID: " + process.Id);
        }

        public static Task<int> RunAsync(ProcessStartInfo start, Action<string> onLine, CancellationToken token) =>
            RunAsync(start, onLine, onLine, token);

        /// <summary>Runs to completion with standard output and error kept apart (machine-readable output on one, progress on the other).</summary>
        /// <param name="started">Gets the process id once it runs (diagnostics watch the program a Run command starts).</param>
        public static Task<int> RunAsync(ProcessStartInfo start, Action<string> onOutput, Action<string> onError, CancellationToken token, Action<int>? started = null) =>
            RunAsync(start, onOutput, onError, token, started, null);

        /// <param name="sharedJob">
        /// When set, the process joins this job instead of one of its own: what it leaves running when it exits stays
        /// alive until the job's owner ends it. Cancellation still ends the process and its descendants.
        /// </param>
        internal static async Task<int> RunAsync(ProcessStartInfo start, Action<string> onOutput, Action<string> onError, CancellationToken token, Action<int>? started, ProcessJob? sharedJob)
        {
            token.ThrowIfCancellationRequested();
            using (var owned = new OwnedProcess(start, sharedJob))
            {
                owned.process.StandardInput.Close();
                started?.Invoke(owned.process.Id);
                var stdout = PumpAsync(owned.process.StandardOutput, onOutput);
                var stderr = PumpAsync(owned.process.StandardError, onError);
                var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => canceled.TrySetResult(true)))
                {
                    try
                    {
                        await Task.WhenAny(owned.Exit, canceled.Task).ConfigureAwait(false);
                        if (token.IsCancellationRequested) await owned.StopAsync().ConfigureAwait(false);
                        var code = await owned.Exit.ConfigureAwait(false);
                        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        return code;
                    }
                    finally { await owned.StopAsync().ConfigureAwait(false); }
                }
            }
        }

        public static async Task PumpAsync(StreamReader reader, Action<string> onLine)
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null) onLine(line);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (ownsJob) job.Dispose();
            process.Dispose();
        }
    }
}
