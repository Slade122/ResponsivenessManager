using System.Collections.Concurrent;
using System.Diagnostics;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>Controls Microsoft's standalone TTD recorder for an existing process.</summary>
public sealed class TtdRecording
{
    private static readonly ConcurrentDictionary<(int, long), TtdRecording> Recordings = new();
    private static readonly SemaphoreSlim StartGate = new(1, 1);
    private readonly Process target;
    private readonly Process recorder;
    private readonly Task<string> stdout;
    private readonly Task<string> stderr;
    private readonly SemaphoreSlim stopGate = new(1, 1);
    private readonly TaskCompletionSource startupFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string executable;
    private readonly string workingDirectory;
    private readonly string workingTrace;

    private TtdRecording(ProcessIdentity identity, string path, string executable, string workingDirectory, Process target, Process recorder)
    {
        Identity = identity;
        Path = path;
        this.executable = executable;
        this.workingDirectory = workingDirectory;
        workingTrace = System.IO.Path.Combine(workingDirectory, System.IO.Path.GetFileName(path));
        this.target = target;
        this.recorder = recorder;
        stdout = recorder.StandardOutput.ReadToEndAsync();
        stderr = recorder.StandardError.ReadToEndAsync();
    }

    public ProcessIdentity Identity { get; }
    public string Path { get; }
    public string? ResultDetails { get; private set; }
    public Task Completion => completion.Task;
    public static event Action<TtdRecording, Exception?>? Finished;

    public static TtdRecording? Find(ProcessIdentity identity) =>
        Recordings.TryGetValue((identity.ProcessId, identity.CreateTime), out var recording) ? recording : null;

    public static IReadOnlyCollection<TtdRecording> Active => Recordings.Values.ToArray();

    public static async Task<TtdRecording> StartAsync(ProcessIdentity identity, string path, int maximumMegabytes,
        CancellationToken cancellationToken = default)
    {
        if (identity.ProcessId <= 4 || identity.ProcessId == Environment.ProcessId || identity.CreateTime <= 0)
            throw new InvalidOperationException("This process cannot be recorded.");
        if (!System.IO.Path.IsPathFullyQualified(path) || !string.Equals(System.IO.Path.GetExtension(path), ".run", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an absolute .run file path.", nameof(path));
        if (maximumMegabytes is < 1 or > 32768)
            throw new ArgumentOutOfRangeException(nameof(maximumMegabytes), "Trace size must be between 1 and 32768 MB.");
        if (File.Exists(path) || File.Exists(System.IO.Path.ChangeExtension(path, ".out")))
            throw new IOException("The trace or its .out file already exists. Choose a new name.");

        var executable = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "ttd.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Install Microsoft's standalone TTD recorder before recording.", executable);

        await StartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Find(identity) is not null)
                throw new InvalidOperationException("A recording is already active for this process.");
            if (File.Exists(path) || File.Exists(System.IO.Path.ChangeExtension(path, ".out")))
                throw new IOException("The trace or its .out file already exists. Choose a new name.");
            return await StartCoreAsync(identity, path, maximumMegabytes, executable).ConfigureAwait(false);
        }
        finally { StartGate.Release(); }
    }

    private static async Task<TtdRecording> StartCoreAsync(ProcessIdentity identity, string path, int maximumMegabytes, string executable)
    {
        var target = Process.GetProcessById(identity.ProcessId);
        Process? recorder = null;
        TtdRecording? session = null;
        string? workingDirectory = null;
        try
        {
            _ = target.Handle;
            if (target.HasExited || target.StartTime.ToFileTime() != identity.CreateTime)
                throw new InvalidOperationException("The process exited or its PID was reused.");
            workingDirectory = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!,
                ".responsiveness-ttd-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workingDirectory);
            var workingTrace = System.IO.Path.Combine(workingDirectory, System.IO.Path.GetFileName(path));
            var eventName = @"Local\ResponsivenessManager-TTD-" + Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
            var info = CreateStartInfo(executable, "-noUI", "-maxFile", maximumMegabytes.ToString(System.Globalization.CultureInfo.InvariantCulture), "-out", workingTrace,
                "-onInitCompleteEvent", eventName, "-attach", identity.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            recorder = Process.Start(info) ?? throw new InvalidOperationException("Could not start the TTD recorder.");
            session = new TtdRecording(identity, path, executable, workingDirectory, target, recorder);
            if (!Recordings.TryAdd((identity.ProcessId, identity.CreateTime), session))
                throw new InvalidOperationException("A recording is already active for this process.");
            _ = session.CompleteAsync();
            try
            {
                var timeout = Stopwatch.StartNew();
                while (!ready.WaitOne(0) && !session.Completion.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(30))
                    await Task.Delay(100).ConfigureAwait(false);
                if (session.Completion.IsCompleted)
                {
                    await session.Completion.ConfigureAwait(false);
                    if (ready.WaitOne(0)) return session;
                    throw new InvalidOperationException($"TTD exited before recording started: {session.ResultDetails}");
                }
                if (!ready.WaitOne(0))
                    throw new TimeoutException("TTD did not report that recording started. Check the target and recorder before retrying.");
                return session;
            }
            finally { session.startupFinished.TrySetResult(); }
        }
        catch
        {
            if (session is null)
            {
                recorder?.Dispose();
                target.Dispose();
                if (workingDirectory is not null && Directory.Exists(workingDirectory) &&
                    !Directory.EnumerateFileSystemEntries(workingDirectory).Any())
                    Directory.Delete(workingDirectory);
            }
            throw;
        }
    }

    public async Task StopAsync()
    {
        await stopGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await startupFinished.Task.ConfigureAwait(false);
            if (Completion.IsCompleted)
            {
                await Completion.ConfigureAwait(false);
                return;
            }
            Process current;
            try { current = Process.GetProcessById(Identity.ProcessId); }
            catch (ArgumentException) { await Completion.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); return; }
            using (current)
            {
                _ = current.Handle;
                if (current.HasExited || current.StartTime.ToFileTime() != Identity.CreateTime)
                {
                    await Completion.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    return;
                }
                using var stop = Process.Start(CreateStartInfo(executable, "-stop",
                    Identity.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    ?? throw new InvalidOperationException("Could not start the TTD stop command.");
                stop.StandardInput.Close();
                var output = stop.StandardOutput.ReadToEndAsync();
                var errors = stop.StandardError.ReadToEndAsync();
                await stop.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                var message = (await errors.ConfigureAwait(false) + "\n" + await output.ConfigureAwait(false)).Trim();
                if (stop.ExitCode != 0) throw new InvalidOperationException($"TTD stop failed: {message}");
                await Completion.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
        }
        finally { stopGate.Release(); }
    }

    private async Task ObserveAsync()
    {
        try
        {
            await recorder.WaitForExitAsync().ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            ResultDetails = (error + "\n" + output).Trim();
            if (recorder.ExitCode != 0)
                throw new InvalidOperationException($"TTD exited with code {recorder.ExitCode}. Files remain in {workingDirectory}. {ResultDetails}");
            if (!File.Exists(workingTrace) || new FileInfo(workingTrace).Length == 0)
                throw new InvalidOperationException($"TTD exited without a trace. Files remain in {workingDirectory}. {ResultDetails}");
            try
            {
                File.Move(workingTrace, Path);
                var sidecar = System.IO.Path.ChangeExtension(workingTrace, ".out");
                if (File.Exists(sidecar)) File.Move(sidecar, System.IO.Path.ChangeExtension(Path, ".out"));
                Directory.Delete(workingDirectory);
            }

            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Could not finish saving the trace. Remaining files: {workingDirectory}. {exception.Message}", exception);
            }
        }
        finally
        {
            Recordings.TryRemove(new KeyValuePair<(int, long), TtdRecording>((Identity.ProcessId, Identity.CreateTime), this));
            target.Dispose();
            recorder.Dispose();
        }
    }

    private async Task CompleteAsync()
    {
        Exception? error = null;
        try
        {
            await ObserveAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            error = exception;
            completion.TrySetException(exception);
        }
        Finished?.Invoke(this, error);
    }

    private static ProcessStartInfo CreateStartInfo(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
