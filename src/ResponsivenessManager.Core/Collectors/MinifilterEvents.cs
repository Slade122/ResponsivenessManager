using System.Buffers.Binary;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>
/// Decodes the kernel's minifilter callback timing events (FileIo task, opcodes 96–99). Layouts were taken from
/// recorded traces: inits carry the issuing thread in the header; completions carry the init QPC, so a duration
/// needs no matching. Matching is only used to name the process that issued the I/O behind the longest callback.
/// </summary>
internal static class MinifilterEvents
{
    public static readonly Guid FileIoTask = new("90cbdc39-4a3e-11d1-84f4-0000f80464e3");
    public const int GroupMaskIndex = 4;
    // PERF_FLT_IO_INIT | PERF_FLT_IO | PERF_FLT_FASTIO. Failures (0x00400000) aren't timed, so they're left off.
    public const uint GroupMaskBits = 0x00080000 | 0x00100000 | 0x00200000;
    public const int PreOperationInit = 96;
    public const int PreOperationCompletion = 98;
    public const int PostOperationCompletion = 99;
    public const int MaxPending = 65_536;
    private const double MaxPlausibleMs = 60_000;

    public readonly record struct CallbackKey(ulong Routine, ulong Context, ulong CallbackData);

    public readonly record struct Completion(ulong Routine, double DurationMs, int ProcessId, bool PostOperation = false);

    public static Completion? Read(int opcode, int processId, long timestampQpc, long qpcFrequency, ReadOnlySpan<byte> data,
        Dictionary<CallbackKey, int> pending)
    {
        switch (opcode)
        {
            case PreOperationInit when data.Length >= 24:
                if (processId > 0)
                {
                    if (pending.Count >= MaxPending)
                    {
                        pending.Clear();
                    }

                    pending[new(U64(data, 0), U64(data, 8), U64(data, 16))] = processId;
                }

                return null;
            case PreOperationCompletion or PostOperationCompletion when data.Length >= 32:
                var routine = U64(data, 8);
                var durationMs = (timestampQpc - (long)U64(data, 0)) * 1000.0 / qpcFrequency;
                var issuer = opcode == PreOperationCompletion && pending.Remove(new(routine, U64(data, 16), U64(data, 24)), out var id) ? id : -1;
                return durationMs is >= 0 and < MaxPlausibleMs ? new Completion(routine, durationMs, issuer, opcode == PostOperationCompletion) : null;
            default:
                return null;
        }
    }

    public static void Add(KernelWindow window, Completion completion)
    {
        if (!window.FilterRoutines.TryGetValue(completion.Routine, out var stats))
        {
            stats = new FilterRoutineStats();
            window.FilterRoutines[completion.Routine] = stats;
        }

        stats.Count++;
        stats.TotalMs += completion.DurationMs;
        if (completion.PostOperation) stats.PostOperationMs += completion.DurationMs;
        if (completion.DurationMs >= 1) stats.SlowCount++;
        if (completion.DurationMs >= 10) stats.VerySlowCount++;

        if (completion.DurationMs > stats.LongestMs)
        {
            stats.LongestMs = completion.DurationMs;
            stats.LongestProcessId = completion.ProcessId;
        }
    }

    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
}
