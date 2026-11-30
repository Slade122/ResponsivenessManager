using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Services;

public sealed class FanControlClient
{
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<FanControlState>> pending = [];
    private readonly TaskCompletionSource<FanControlState> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Process process;
    private readonly Task readTask;
    private readonly Task<string> errorTask;
    private int sequence;
    private bool stopping;
    private bool mutationRequested;
    public FanControlState? Latest { get; private set; }
    public string? Failure { get; private set; }
    public bool CanRestart => process.HasExited && (!mutationRequested ||
        (process.ExitCode == 0 && Latest is { Rules.Count: 0, AsusPaused: false }));
    public event Action<FanControlState>? Updated;
    public event Action<string>? Failed;

    public FanControlClient(bool coolingEnabled)
    {
        if (!Environment.IsPrivilegedProcess)
            throw new InvalidOperationException("Restart Responsiveness Manager as administrator to control fans.");
        using var parent = Process.GetCurrentProcess();
        var executable = Path.Combine(AppContext.BaseDirectory, "ResponsivenessManager.FanWorker.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Fan controller is missing; rebuild the app.", executable);
        process = Process.Start(new ProcessStartInfo(executable)
        {
            Arguments = $"{parent.Id} {parent.StartTime.ToUniversalTime().Ticks}" + (coolingEnabled ? "" : " --lighting-only"),
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        }) ?? throw new InvalidOperationException("Windows did not start the fan controller.");
        errorTask = process.StandardError.ReadToEndAsync();
        readTask = ReadAsync();
    }

    public async Task StartAsync()
    {
        await SendAsync(new("Heartbeat"));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public Task HeartbeatAsync() => SendAsync(new("Heartbeat"));

    private async Task SendAsync(FanControlRequest request)
    {
        await writer.WaitAsync();
        try
        {
            if (Failure is not null) throw new InvalidOperationException(Failure);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
            await process.StandardInput.FlushAsync();
        }
        finally { writer.Release(); }
    }

    public async Task<FanControlState> RequestAsync(FanControlRequest request)
    {
        if (request.Action is "Apply" or "LightingApply") mutationRequested = true;
        var id = Interlocked.Increment(ref sequence);
        var completion = new TaskCompletionSource<FanControlState>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, completion)) throw new InvalidOperationException("Fan command identity collision.");
        try
        {
            await SendAsync(request with { RequestId = id });
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (result.Error is not null) throw new InvalidOperationException(result.Error);
            return result;
        }
        finally { pending.TryRemove(id, out _); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var state = JsonSerializer.Deserialize<FanControlState>(line)
                    ?? throw new InvalidDataException("Invalid fan controller response.");
                Latest = state;
                ready.TrySetResult(state);
                if (state.RequestId != 0 && pending.TryGetValue(state.RequestId, out var completion))
                    completion.TrySetResult(state);
                Updated?.Invoke(state);
            }
            await process.WaitForExitAsync();
            var error = (await errorTask).Trim();
            if (process.ExitCode != 0 || !stopping)
                throw new InvalidOperationException(error.Length > 0 ? error :
                    process.ExitCode == 0 && Latest is { Rules.Count: 0, AsusPaused: false }
                        ? "Fan controller stopped after releasing its controls. Reopen fan controls to reconnect." :
                    $"Fan controller exited ({process.ExitCode}). Automatic restoration is not confirmed; inspect cooling before retrying.");
        }
        catch (Exception exception)
        {
            Failure = exception.Message;
            ready.TrySetException(exception);
            foreach (var completion in pending.Values) completion.TrySetException(exception);
            Failed?.Invoke(exception.Message);
        }
    }

    public async Task StopAsync()
    {
        if (CanRestart)
        {
            await readTask;
            process.Dispose();
            return;
        }
        if (Failure is not null) throw new InvalidOperationException(Failure);
        stopping = true;
        try
        {
            await RequestAsync(new("Shutdown"));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await readTask;
            if (Failure is not null) throw new InvalidOperationException(Failure);
            process.Dispose();
        }
        catch { stopping = false; throw; }
    }
}
