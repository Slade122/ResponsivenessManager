using System.Globalization;
using System.ComponentModel;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Win32.SafeHandles;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed class InspectorSymbolSession
{
    private readonly Dictionary<TracePdb, (string? Directory, string Status, DateTime Time)> downloads = [];
    private string? symbolPath;

    internal void Configure(string path)
    {
        if (string.Equals(symbolPath, path, StringComparison.Ordinal)) return;
        downloads.Clear();
        symbolPath = path;
    }

    internal bool TryGet(TracePdb pdb, out (string? Directory, string Status) result)
    {
        if (downloads.TryGetValue(pdb, out var cached) && cached.Time >= DateTime.UtcNow.AddMinutes(-5) &&
            (cached.Directory is null || File.Exists(Path.Combine(cached.Directory, pdb.PdbName))))
        {
            result = (cached.Directory, cached.Status);
            return true;
        }
        downloads.Remove(pdb);
        result = default;
        return false;
    }

    internal void Remember(TracePdb pdb, (string? Directory, string Status) result)
    {
        if (downloads.Count >= 256) downloads.Clear();
        downloads[pdb] = (result.Directory, result.Status, DateTime.UtcNow);
    }
}

/// <summary>Symbol lookup for a selected module or thread.</summary>
public static class InspectorSymbols
{
    internal static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<InspectorResult> ResolveAsync(ProcessIdentity identity, InspectorEntry selected,
        bool moduleEntry, CancellationToken token, SymbolSettings? settings = null, InspectorSymbolSession? session = null)
    {
        token.ThrowIfCancellationRequested();
        if (settings?.Validate() is { } error) return new([], "Invalid symbol settings: " + error);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Resolve(identity, selected, moduleEntry, token, settings, session), token).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    public static async Task<InspectorResult> StackAsync(ProcessIdentity identity, InspectorEntry selected,
        CancellationToken token, SymbolSettings? settings = null)
    {
        token.ThrowIfCancellationRequested();
        if (settings?.Validate() is { } error) return new([], "Invalid symbol settings: " + error);
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var result = CaptureStack(identity, selected, token);
                return result.Rows.Count == 0 ? result : ResolveStack(identity, selected, result, token, settings);
            }, token).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    private static InspectorResult CaptureStack(ProcessIdentity identity, InspectorEntry selected, CancellationToken token)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return new([], "Stack snapshots currently require an x64 inspector and x64 target.");
        using var process = OpenProcess(0x0490, false, (uint)identity.ProcessId);
        if (process.IsInvalid) return new([], $"Cannot open process for snapshot (Windows error {Marshal.GetLastWin32Error()}).");
        if (!Alive(process, identity)) return new([], "Process exited or its PID was reused; details withheld.");
        using var thread = OpenSelectedThread(identity, selected);
        if (thread is null || selected.ThreadCreated is not { } created || !int.TryParse(selected.Item, out var threadId))
            return new([], "Thread exited or its identity changed; details withheld.");
        if (!IsWow64Process2(process, out var processMachine, out var nativeMachine) ||
            processMachine != 0 || nativeMachine != 0x8664)
            return new([], "Stack snapshots currently support native x64 targets only.");

        token.ThrowIfCancellationRequested();
        var error = PssCaptureSnapshot(process, 0x181, 0x10000B, out var snapshot);
        if (error != 0)
            return SnapshotFailure(identity, selected, token, error);
        try
        {
            error = PssQuerySnapshot(snapshot, 1, out var clone, (uint)IntPtr.Size);
            if (error != 0 || clone == 0) return new([], $"Snapshot clone unavailable (Windows error {error}).");
            error = PssWalkMarkerCreate(0, out var marker);
            if (error != 0) return new([], $"Snapshot thread enumeration failed (Windows error {error}).");
            try
            {
                var size = (uint)Marshal.SizeOf<SnapshotThread>();
                while ((error = PssWalkSnapshot(snapshot, 3, marker, out var entry, size)) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.ThreadId != threadId || entry.ProcessId != identity.ProcessId ||
                        entry.Created.Value != created) continue;
                    if (entry.Context == 0 || entry.ContextSize < 1232 || (entry.Flags & 1) != 0)
                        return new([], "The captured thread context is unavailable.");
                    var result = WalkSnapshot(clone, thread.DangerousGetHandle(), entry.Context, token);
                    if (!Alive(process, identity) || !SameThread(thread, identity.ProcessId, created))
                        return new([], "Process or thread exited during capture; details withheld.");
                    return result;
                }
                return new([], error == 259 ? "The selected thread was not present in the snapshot." :
                    $"Snapshot thread enumeration failed (Windows error {error}).");
            }
            finally
            {
                var cleanup = PssWalkMarkerFree(marker);
                if (cleanup != 0) throw new Win32Exception((int)cleanup, "Could not release the snapshot walk marker.");
            }
        }
        finally
        {
            var cleanup = PssFreeSnapshot(GetCurrentProcess(), snapshot);
            if (cleanup != 0) throw new Win32Exception((int)cleanup, "Could not release the process snapshot.");
        }
    }

    private static InspectorResult SnapshotFailure(ProcessIdentity identity, InspectorEntry selected, CancellationToken token, uint error)
    {
        if (error is not (1816 or 1455))
            return new([], $"Process snapshot unavailable (Windows error {error}: {new Win32Exception((int)error).Message}).");
        var fallback = CaptureThreadStack(identity, selected, token);
        return fallback with
        {
            Status = $"Process snapshot unavailable (Windows error {error}); " + fallback.Status
        };
    }

    private sealed record CapturedThreadStack(ulong RegionStart, ulong Start, ulong RegionEnd, byte[] Bytes, int Length);

    private static InspectorResult CaptureThreadStack(ProcessIdentity identity, InspectorEntry selected, CancellationToken token)
    {
        if (identity.ProcessId == Environment.ProcessId)
            return new([], "A thread-only capture of the inspector itself is not supported.");
        using var process = OpenProcess(0x0410, false, (uint)identity.ProcessId);
        using var thread = OpenSelectedThread(identity, selected, 0x080A);
        if (process.IsInvalid || !Alive(process, identity) || thread is null || selected.ThreadCreated is not { } created)
            return new([], "Cannot open the process or thread for a thread-only capture, or its identity changed.");
        if (!IsWow64Process2(process, out var processMachine, out var nativeMachine) ||
            processMachine != 0 || nativeMachine != 0x8664)
            return new([], "Thread-only capture currently supports native x64 targets only.");

        const int contextSize = 1232;
        const int maximumStackBytes = 1024 * 1024;
        var buffer = new byte[maximumStackBytes];
        var contextBuffer = Marshal.AllocHGlobal(contextSize + 16);
        try
        {
            var context = (nint)((contextBuffer.ToInt64() + 15) & ~15L);
            Marshal.Copy(new byte[contextSize], 0, context, contextSize);
            Marshal.WriteInt32(context, 48, 0x10000B);
            var resumed = 0;
            var resumeError = 0;
            var timedOut = 0;
            using var resumeComplete = new ManualResetEvent(false);
            void Resume(bool deadline)
            {
                if (Interlocked.CompareExchange(ref resumed, 1, 0) != 0) return;
                if (deadline) Volatile.Write(ref timedOut, 1);
                if (ResumeThread(thread) == uint.MaxValue)
                {
                    resumeError = Marshal.GetLastWin32Error();
                    if (resumeError == 0) resumeError = 31;
                }
                resumeComplete.Set();
            }
            using var watchdog = new Timer(_ => Resume(true), null, Timeout.Infinite, Timeout.Infinite);
            token.ThrowIfCancellationRequested();
            if (SuspendThread(thread) == uint.MaxValue)
                return new([], $"Cannot suspend the selected thread (Windows error {Marshal.GetLastWin32Error()}).");

            var failure = 0;
            var regionStart = 0UL;
            var start = 0UL;
            var regionEnd = 0UL;
            var bytesRead = (nuint)0;
            try
            {
                watchdog.Change(250, Timeout.Infinite);
                if (!GetThreadContext(thread, context))
                    failure = Marshal.GetLastWin32Error();
                else
                {
                    start = unchecked((ulong)Marshal.ReadInt64(context, 152));
                    if (start == 0 || VirtualQueryEx(process, unchecked((nint)start), out var region,
                        (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
                        failure = Marshal.GetLastWin32Error();
                    else
                    {
                        regionStart = unchecked((ulong)region.BaseAddress.ToInt64());
                        regionEnd = regionStart + (ulong)region.RegionSize;
                        if (regionEnd <= start || start < regionStart || region.State != 0x1000 ||
                            (region.Protect & 0x101) != 0)
                            failure = -1;
                        else
                        {
                            var length = (nuint)Math.Min((ulong)maximumStackBytes, regionEnd - start);
                            if (!ReadProcessMemory(process, unchecked((nint)start), buffer, length, out bytesRead) || bytesRead != length)
                                failure = Marshal.GetLastWin32Error();
                        }
                    }
                }
            }
            finally
            {
                Resume(false);
                watchdog.Dispose();
                resumeComplete.WaitOne();
                if (resumeError != 0)
                    throw new Win32Exception(resumeError, "Could not resume the captured thread.");
            }

            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref timedOut) != 0)
                return new([], "Thread-only capture exceeded its pause deadline; the thread was resumed.");
            if (failure != 0 || bytesRead == 0)
                return new([], failure < 0 ? "The selected thread's stack memory is not readable." :
                    $"Thread-only stack capture failed (Windows error {failure}).");
            if (!Alive(process, identity) || !SameThread(thread, identity.ProcessId, created))
                return new([], "Process or thread exited during capture; details withheld.");
            var captured = new CapturedThreadStack(regionStart, start, regionEnd, buffer, (int)bytesRead);
            var result = WalkSnapshot(process.DangerousGetHandle(), thread.DangerousGetHandle(), context, token, captured);
            return !Alive(process, identity) || !SameThread(thread, identity.ProcessId, created)
                ? new([], "Process or thread exited during capture; details withheld.") : result;
        }
        finally { Marshal.FreeHGlobal(contextBuffer); }
    }

    private static InspectorResult WalkSnapshot(nint clone, nint thread, nint capturedContext, CancellationToken token,
        CapturedThreadStack? capturedStack = null)
    {
        var path = TraceSymbolizer.CacheDirectory;
        Directory.CreateDirectory(path);
        if (!SymInitialize(clone, path, true))
            return new([], $"Stack symbol initialization failed (Windows error {Marshal.GetLastWin32Error()}).");
        var contextBuffer = Marshal.AllocHGlobal(1232 + 16);
        var frame = Marshal.AllocHGlobal(512);
        try
        {
            var context = (nint)((contextBuffer.ToInt64() + 15) & ~15L);
            var bytes = new byte[1232];
            Marshal.Copy(capturedContext, bytes, 0, bytes.Length);
            Marshal.Copy(bytes, 0, context, bytes.Length);
            for (var index = 0; index < 512; index++) Marshal.WriteByte(frame, index, 0);
            Marshal.WriteInt64(frame, 0, Marshal.ReadInt64(context, 248));
            Marshal.WriteInt32(frame, 12, 3);
            Marshal.WriteInt64(frame, 32, Marshal.ReadInt64(context, 160));
            Marshal.WriteInt32(frame, 44, 3);
            Marshal.WriteInt64(frame, 48, Marshal.ReadInt64(context, 152));
            Marshal.WriteInt32(frame, 60, 3);
            var dbghelp = NativeLibrary.Load("dbghelp.dll");
            try
            {
                var functionTable = NativeLibrary.GetExport(dbghelp, "SymFunctionTableAccess64");
                var moduleBase = NativeLibrary.GetExport(dbghelp, "SymGetModuleBase64");
                ReadMemoryRoutine? reader = capturedStack is null ? null : (nint process, ulong address, nint destination, uint count, out uint read) =>
                {
                    read = 0;
                    if (address >= capturedStack.RegionStart && address < capturedStack.RegionEnd)
                    {
                        if (address < capturedStack.Start) return false;
                        var offset = address - capturedStack.Start;
                        if (offset > (ulong)capturedStack.Length || count > (ulong)capturedStack.Length - offset) return false;
                        Marshal.Copy(capturedStack.Bytes, (int)offset, destination, (int)count);
                        read = count;
                        return true;
                    }
                    var success = ReadProcessMemoryRaw(process, unchecked((nint)address), destination, count, out var received);
                    read = (uint)received;
                    return success;
                };
                var readMemory = reader is null ? 0 : Marshal.GetFunctionPointerForDelegate(reader);
                var rows = new List<InspectorEntry>();
                var seen = new HashSet<(ulong Pc, ulong Sp)>();
                var matchingImages = new Dictionary<ulong, bool>();
                var mismatched = false;
                using var cloneHandle = new SafeProcessHandle(clone, false);
                var modules = EnumerateModules(cloneHandle, token, out var moduleError);
                for (var attempt = 0; attempt < 128 && rows.Count < 64; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    var pc = unchecked((ulong)Marshal.ReadInt64(frame, 0));
                    var sp = unchecked((ulong)Marshal.ReadInt64(frame, 48));
                    if (pc == 0) break;
                    if (capturedStack is not null && (sp < capturedStack.Start ||
                        sp - capturedStack.Start >= (ulong)capturedStack.Length)) break;
                    if (seen.Add((pc, sp)))
                    {
                        var module = modules.FirstOrDefault(item => pc >= item.Base && pc - item.Base < item.Size);
                        if (module is not null && !matchingImages.TryGetValue(module.Base, out var matches))
                        {
                            matches = !module.Path.StartsWith(@"\\", StringComparison.Ordinal) && ImageMatchesFile(cloneHandle, module);
                            matchingImages.Add(module.Base, matches);
                        }
                        var verified = module is not null && matchingImages[module.Base];
                        var (symbol, displacement) = verified ? SymbolAt(clone, pc) : (null, 0UL);
                        rows.Add(new InspectorEntry(rows.Count.ToString("D2"), $"0x{pc:X}", module?.Path ?? "")
                        {
                            Fields = [rows.Count.ToString("D2"), $"0x{pc:X}", module is null ? "Unavailable" : Path.GetFileName(module.Path),
                                symbol ?? "Unavailable", symbol is null ? "" : $"0x{displacement:X}"]
                        });
                        if (module is not null && !verified) { mismatched = true; break; }
                    }
                    else if (attempt > 1) break;
                    if (!StackWalk64(0x8664, clone, thread, frame, context, readMemory, functionTable, moduleBase, 0)) break;
                }
                GC.KeepAlive(reader);
                return new(rows, rows.Count == 0 ? "No stack frames were available." :
                    (capturedStack is null
                        ? "Point-in-time user-mode stack from a process snapshot; up to 64 frames. Capture pauses the process and may affect responsiveness. "
                        : "Thread-only stack copy; up to 64 frames. The selected thread was briefly paused; module data may have changed after capture. ") +
                    "Symbols are nearest symbols or exports, not necessarily exact functions; stacks can be incomplete." +
                    (moduleError is null ? "" : " " + moduleError) +
                    (mismatched ? " Stack walk stopped because a loaded image could not be matched to its file." : ""));
            }
            finally { NativeLibrary.Free(dbghelp); }
        }
        finally
        {
            Marshal.FreeHGlobal(frame);
            Marshal.FreeHGlobal(contextBuffer);
            if (!SymCleanup(clone)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not release the stack symbol session.");
        }
    }

    private static InspectorResult Resolve(ProcessIdentity identity, InspectorEntry selected, bool moduleEntry,
        CancellationToken token, SymbolSettings? settings, InspectorSymbolSession? session)
    {
        token.ThrowIfCancellationRequested();
        using var process = OpenProcess(0x0410, false, (uint)identity.ProcessId);
        if (process.IsInvalid) return new([], $"Cannot open process (Windows error {Marshal.GetLastWin32Error()}).");
        if (!Alive(process, identity)) return new([], "Process exited or its PID was reused; details withheld.");
        using var thread = moduleEntry ? null : OpenSelectedThread(identity, selected);
        if (!moduleEntry && thread is null) return new([], "Thread exited or its identity changed; details withheld.");

        var text = selected.Field(moduleEntry ? 2 : 8);
        if (!text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            !ulong.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address) || address == 0)
            return new([], "Address unavailable.");
        var modules = EnumerateModules(process, token, out var error);
        if (error is not null && modules.Count == 0) return new([], error);
        var found = moduleEntry
            ? modules.FirstOrDefault(module => module.Base == address &&
                string.Equals(module.Path, selected.Field(1), StringComparison.OrdinalIgnoreCase))
            : modules.FirstOrDefault(module => address >= module.Base && address - module.Base < module.Size);
        if (found is null) return new([], "The address was not found in the accessible module inventory; the module may have changed." +
            (error is null ? "" : " " + error));
        if (moduleEntry)
        {
            if (found.Entry == 0) return new([], "The module has no entry point.");
            address = found.Entry;
        }

        var download = Download(process, found, settings, token, session);
        var lookup = Lookup(process, found, address, token, settings, download.Directory);
        token.ThrowIfCancellationRequested();
        if (!Alive(process, identity) || !SameModule(process, found) || (lookup.Symbol is not null && !ImageMatchesFile(process, found)) ||
            (!moduleEntry && !SameThread(thread!, identity.ProcessId, selected.ThreadCreated!.Value)))
            return new([], "Process, thread, or module changed during lookup; details withheld.");
        var row = new InspectorEntry($"0x{address:X}", lookup.Symbol ?? "Unavailable")
        {
            Fields = [$"0x{address:X}", Path.GetFileName(found.Path), lookup.Symbol ?? "Unavailable",
                lookup.Symbol is null ? "" : $"0x{lookup.Displacement:X}", found.Path]
        };
        return new([row], lookup.Status + " Nearest symbols may not identify the exact function. " +
            (settings?.DownloadSymbols == true ? download.Status : "Local symbols and exports only; no symbol-server downloads.") +
            (error is null ? "" : " " + error));
    }

    private static InspectorResult ResolveStack(ProcessIdentity identity, InspectorEntry selected, InspectorResult captured,
        CancellationToken token, SymbolSettings? settings)
    {
        using var process = OpenProcess(0x0410, false, (uint)identity.ProcessId);
        using var thread = OpenSelectedThread(identity, selected);
        if (process.IsInvalid || !Alive(process, identity) || thread is null)
            return new([], "Process or thread exited after capture; details withheld.");
        var modules = EnumerateModules(process, token, out var error);
        var rows = captured.Rows.ToArray();
        var moduleResults = new Dictionary<ulong, (string? Directory, string Status)>();
        var limited = false;
        var changed = false;
        foreach (var (row, index) in rows.Select((row, index) => (row, index)))
        {
            token.ThrowIfCancellationRequested();
            if (!ulong.TryParse(row.Field(1).AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address))
                continue;
            var module = modules.FirstOrDefault(item => address >= item.Base && address - item.Base < item.Size &&
                string.Equals(item.Path, row.Detail, StringComparison.OrdinalIgnoreCase));
            if (module is null || !SameModule(process, module) || !ImageMatchesFile(process, module))
            {
                changed = true;
                continue;
            }
            if (!moduleResults.TryGetValue(module.Base, out var download))
            {
                if (moduleResults.Count >= 8) { limited = true; continue; }
                download = Download(process, module, settings, token);
                moduleResults.Add(module.Base, download);
            }
            var lookup = Lookup(process, module, address, token, settings, download.Directory);
            if (lookup.Symbol is null) continue;
            if (!SameModule(process, module) || !ImageMatchesFile(process, module)) { changed = true; continue; }
            var fields = row.Fields!.ToArray();
            fields[3] = lookup.Symbol;
            fields[4] = $"0x{lookup.Displacement:X}";
            rows[index] = row with { Fields = fields };
        }
        if (!Alive(process, identity) || !SameThread(thread, identity.ProcessId, selected.ThreadCreated!.Value))
            return new([], "Process or thread exited during symbol lookup; details withheld.");
        var failures = moduleResults.Values.Select(item => item.Status)
            .Where(status => status.Length > 0).Distinct().ToArray();
        return captured with
        {
            Rows = rows,
            Status = captured.Status + (settings?.DownloadSymbols == true ? " Symbol downloads run after capture." : " Local symbols only.") +
                (limited ? " Symbol lookup limited to the first eight modules." : "") +
                (changed ? " Some modules changed or could not be verified after capture." : "") +
                (error is null ? "" : " " + error) +
                (failures.Length == 0 ? "" : " " + string.Join(" ", failures))
        };
    }

    private static (string? Directory, string Status) Download(SafeProcessHandle process, Module module,
        SymbolSettings? settings, CancellationToken token, InspectorSymbolSession? session = null)
    {
        if (settings?.DownloadSymbols != true) return (null, "");
        if (module.Path.StartsWith(@"\\", StringComparison.Ordinal) || !SameModule(process, module) || !ImageMatchesFile(process, module))
            return (null, "The loaded image could not be verified; symbol download skipped.");
        try
        {
            using var stream = File.OpenRead(module.Path);
            using var pe = new PEReader(stream);
            var entry = pe.ReadDebugDirectory().FirstOrDefault(item => item.Type == DebugDirectoryEntryType.CodeView);
            if (entry.Type != DebugDirectoryEntryType.CodeView) return (null, "No PDB identity is available.");
            var pdb = pe.ReadCodeViewDebugDirectoryData(entry);
            var name = Path.GetFileName(pdb.Path);
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny([';', '*', '\0']) >= 0)
                return (null, "The PDB name is invalid.");
            var identity = new TracePdb(name, pdb.Guid, pdb.Age);
            var symbolPath = settings.SymbolPath();
            session?.Configure(symbolPath);
            if (session is not null && session.TryGet(identity, out var previous)) return previous;
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(settings.CacheDirectory);
            var cached = TraceSymbolizer.FindCachedSymbol(identity, symbolPath, TextWriter.Null);
            if (cached is not null)
            {
                var existing = (Path.GetDirectoryName(cached), "");
                session?.Remember(identity, existing);
                return existing;
            }
            using var reader = new SymbolReader(TextWriter.Null, symbolPath)
            { SecurityCheck = _ => true, ServerTimeout = TimeSpan.FromSeconds(8) };
            var path = reader.FindSymbolFilePath(name, pdb.Guid, pdb.Age);
            token.ThrowIfCancellationRequested();
            var result = path is null ? (null, "Matching PDB not found or symbol server unavailable.") : (Path.GetDirectoryName(path), "");
            session?.Remember(identity, result);
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException or
            InvalidOperationException or HttpRequestException)
        {
            return (null, "Symbol download failed: " + exception.Message);
        }
    }

    private static (string? Symbol, ulong Displacement, string Status) Lookup(SafeProcessHandle process, Module module, ulong address,
        CancellationToken token, SymbolSettings? settings, string? downloadedDirectory = null)
    {
        if (module.Path.StartsWith(@"\\", StringComparison.Ordinal))
            return (null, 0, "Network module paths are not loaded for symbol lookup.");
        if (!ImageMatchesFile(process, module))
            return (null, 0, "The loaded image could not be matched to its file; symbols withheld.");
        var (localPath, searchWarning) = LocalSymbolPath(module.Path, settings);
        if (downloadedDirectory is not null) localPath += ";" + downloadedDirectory;
        var processHandle = process.DangerousGetHandle();
        if (!SymInitialize(processHandle, localPath, false))
            return (null, 0, $"Symbol initialization failed (Windows error {Marshal.GetLastWin32Error()}).");
        try
        {
            token.ThrowIfCancellationRequested();
            if (SymLoadModuleEx(processHandle, 0, module.Path, null, module.Base, module.Size, 0, 0) == 0)
                return (null, 0, $"Module symbols unavailable (Windows error {Marshal.GetLastWin32Error()}).");
            var (name, displacement) = SymbolAt(processHandle, address);
            var status = name is null ? "No local symbol or export found." : "Symbol lookup complete.";
            return (name, displacement, status + (searchWarning is null ? "" : " " + searchWarning));
        }
        finally
        {
            if (!SymCleanup(processHandle)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not release the symbol session.");
        }
    }

    private static bool ImageMatchesFile(SafeProcessHandle process, Module module)
    {
        var dos = new byte[64];
        if (!ReadProcessMemory(process, unchecked((nint)module.Base), dos, (nuint)dos.Length, out var read) ||
            read != (nuint)dos.Length || BitConverter.ToUInt16(dos, 0) != 0x5A4D) return false;
        var offset = BitConverter.ToInt32(dos, 0x3c);
        if (offset < 64 || offset > 1024 * 1024 || (ulong)offset + 84 > module.Size) return false;
        var header = new byte[84];
        if (!ReadProcessMemory(process, unchecked((nint)(module.Base + (ulong)offset)), header, (nuint)header.Length, out read) ||
            read != (nuint)header.Length || BitConverter.ToUInt32(header, 0) != 0x4550) return false;
        try
        {
            using var stream = File.OpenRead(module.Path);
            using var pe = new PEReader(stream);
            return pe.PEHeaders.PEHeader is { } optional && optional.SizeOfImage == module.Size &&
                pe.PEHeaders.CoffHeader.TimeDateStamp == BitConverter.ToInt32(header, 8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }

    private static (string Path, string? Warning) LocalSymbolPath(string image, SymbolSettings? settings)
    {
        Directory.CreateDirectory(settings?.CacheDirectory ?? TraceSymbolizer.CacheDirectory);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { settings?.CacheDirectory ?? TraceSymbolizer.CacheDirectory };
        if (settings is not null)
            foreach (var directory in settings.LocalDirectories) roots.Add(directory);
        var configured = Environment.GetEnvironmentVariable("_NT_SYMBOL_PATH") ?? "";
        foreach (var part in (settings is null ? configured : "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in part.Split('*', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!System.IO.Path.IsPathFullyQualified(candidate) || candidate.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                var root = System.IO.Path.GetPathRoot(candidate);
                if (root is null || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (Directory.Exists(candidate)) roots.Add(candidate);
            }
        }
        var paths = new List<string>(roots);
        try
        {
            using var stream = File.OpenRead(image);
            using var pe = new PEReader(stream);
            foreach (var entry in pe.ReadDebugDirectory().Where(entry => entry.Type == DebugDirectoryEntryType.CodeView))
            {
                var codeView = pe.ReadCodeViewDebugDirectoryData(entry);
                var name = System.IO.Path.GetFileName(codeView.Path);
                if (string.IsNullOrEmpty(name)) continue;
                var key = codeView.Guid.ToString("N").ToUpperInvariant() + codeView.Age.ToString("X", CultureInfo.InvariantCulture);
                foreach (var root in roots)
                {
                    var directory = System.IO.Path.Combine(root, name, key);
                    if (File.Exists(System.IO.Path.Combine(directory, name))) paths.Add(directory);
                }
            }
            return (string.Join(';', paths), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return (string.Join(';', paths), $"PDB identity unavailable: {exception.Message}");
        }
    }

    private static (string? Name, ulong Displacement) SymbolAt(nint process, ulong address)
    {
        var buffer = Marshal.AllocHGlobal(88 + 2048);
        try
        {
            for (var index = 0; index < 88 + 2048; index++) Marshal.WriteByte(buffer, index, 0);
            Marshal.WriteInt32(buffer, 0, 88);
            Marshal.WriteInt32(buffer, 80, 1024);
            if (!SymFromAddr(process, address, out var displacement, buffer)) return (null, 0);
            var length = Marshal.ReadInt32(buffer, 76);
            return (length is > 0 and < 1024 ? Marshal.PtrToStringUni(buffer + 84, length) : null, displacement);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private sealed record Module(ulong Base, uint Size, ulong Entry, string Path);

    private static List<Module> EnumerateModules(SafeProcessHandle process, CancellationToken token, out string? error)
    {
        error = null;
        var handles = new nint[1024];
        uint needed;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!EnumProcessModulesEx(process, handles, (uint)(handles.Length * IntPtr.Size), out needed, 3))
            {
                error = $"Module enumeration failed (Windows error {Marshal.GetLastWin32Error()}).";
                return [];
            }
            if (needed <= handles.Length * IntPtr.Size) break;
            if (attempt >= 3 || needed > 32768 * IntPtr.Size)
            {
                error = "Module inventory changed repeatedly or exceeded 32,768 entries.";
                return [];
            }
            handles = new nint[(needed + (uint)IntPtr.Size - 1) / (uint)IntPtr.Size];
        }
        var modules = new List<Module>();
        var failed = 0;
        foreach (var handle in handles.Take((int)(needed / IntPtr.Size)))
        {
            token.ThrowIfCancellationRequested();
            if (!GetModuleInformation(process, handle, out var info, (uint)Marshal.SizeOf<ModuleInfo>())) { failed++; continue; }
            var path = ModulePath(process, handle);
            if (path is null) { failed++; continue; }
            modules.Add(new(unchecked((ulong)info.Base.ToInt64()), info.Size,
                unchecked((ulong)info.Entry.ToInt64()), path));
        }
        if (failed > 0) error = $"{failed} module(s) were unavailable in the snapshot.";
        return modules;
    }

    private static bool SameModule(SafeProcessHandle process, Module module)
    {
        var handle = unchecked((nint)module.Base);
        if (!GetModuleInformation(process, handle, out var info, (uint)Marshal.SizeOf<ModuleInfo>()) ||
            unchecked((ulong)info.Base.ToInt64()) != module.Base || info.Size != module.Size ||
            unchecked((ulong)info.Entry.ToInt64()) != module.Entry) return false;
        return string.Equals(ModulePath(process, handle), module.Path, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ModulePath(SafeProcessHandle process, nint module)
    {
        for (var capacity = 512; capacity <= 32768; capacity *= 2)
        {
            var path = new StringBuilder(capacity);
            var length = GetModuleFileNameEx(process, module, path, capacity);
            if (length == 0) return null;
            if (length < capacity) return path.ToString();
        }
        return null;
    }

    private static SafeWaitHandle? OpenSelectedThread(ProcessIdentity identity, InspectorEntry selected, uint access = 0x0800)
    {
        if (selected.ThreadCreated is not { } created || !int.TryParse(selected.Item, out var id)) return null;
        var thread = OpenThread(access, false, (uint)id);
        if (!thread.IsInvalid && SameThread(thread, identity.ProcessId, created)) return thread;
        thread.Dispose();
        return null;
    }

    private static bool SameThread(SafeWaitHandle thread, int pid, long created) =>
        GetProcessIdOfThread(thread) == pid && GetThreadTimes(thread, out var start, out var exit, out _, out _) &&
        start == created && exit == 0;

    private static bool Alive(SafeProcessHandle process, ProcessIdentity identity) =>
        GetProcessTimes(process, out var start, out var exit, out _, out _) && start == identity.CreateTime && exit == 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo { public nint Base; public uint Size; public nint Entry; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State, Protect, Type;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool ReadMemoryRoutine(nint process, ulong address, nint buffer, uint size, out uint read);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low, High;
        public readonly long Value => unchecked((long)(((ulong)High << 32) | Low));
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SnapshotThread
    {
        public uint ExitStatus;
        public nint Teb;
        public int ProcessId, ThreadId;
        public nuint Affinity;
        public int Priority, BasePriority;
        public nint LastSyscallArgument;
        public ushort LastSyscall;
        public NativeFileTime Created, Exited, Kernel, User;
        public nint StartAddress;
        public NativeFileTime Captured;
        public uint Flags;
        public ushort SuspendCount, ContextSize;
        public nint Context;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GetProcessIdOfThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadTimes(SafeWaitHandle thread, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, [Out] byte[] buffer,
        nuint size, out nuint read);
    [DllImport("kernel32.dll", EntryPoint = "ReadProcessMemory", SetLastError = true)]
    private static extern bool ReadProcessMemoryRaw(nint process, nint address, nint buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(SafeProcessHandle process, nint address, out MemoryBasicInformation info, nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SuspendThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadContext(SafeWaitHandle thread, nint context);
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModulesEx(SafeProcessHandle process, [Out] nint[] modules, uint size, out uint needed, uint filter);
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetModuleInformation(SafeProcessHandle process, nint module, out ModuleInfo info, uint size);
    [DllImport("psapi.dll", EntryPoint = "GetModuleFileNameExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameEx(SafeProcessHandle process, nint module, StringBuilder path, int size);
    [DllImport("dbghelp.dll", EntryPoint = "SymInitializeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SymInitialize(nint process, string path, bool invade);
    [DllImport("dbghelp.dll", EntryPoint = "SymLoadModuleExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong SymLoadModuleEx(nint process, nint file, string image, string? module, ulong baseAddress,
        uint size, nint data, uint flags);
    [DllImport("dbghelp.dll", EntryPoint = "SymFromAddrW", SetLastError = true)]
    private static extern bool SymFromAddr(nint process, ulong address, out ulong displacement, nint symbol);
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool SymCleanup(nint process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process2(SafeProcessHandle process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32.dll")]
    private static extern uint PssCaptureSnapshot(SafeProcessHandle process, uint flags, uint contextFlags, out nint snapshot);
    [DllImport("kernel32.dll")]
    private static extern uint PssFreeSnapshot(nint process, nint snapshot);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")]
    private static extern uint PssQuerySnapshot(nint snapshot, int infoClass, out nint info, uint size);
    [DllImport("kernel32.dll")]
    private static extern uint PssWalkMarkerCreate(nint allocator, out nint marker);
    [DllImport("kernel32.dll")]
    private static extern uint PssWalkMarkerFree(nint marker);
    [DllImport("kernel32.dll")]
    private static extern uint PssWalkSnapshot(nint snapshot, int infoClass, nint marker, out SnapshotThread entry, uint size);
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool StackWalk64(uint machine, nint process, nint thread, nint frame, nint context,
        nint readMemory, nint functionTable, nint moduleBase, nint translate);
}
