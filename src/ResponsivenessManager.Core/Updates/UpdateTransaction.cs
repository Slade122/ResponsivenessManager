// Shared with the standalone Windows PowerShell recovery worker. C# 5 / .NET Framework compatible.
namespace ResponsivenessManager.Core.Updates
{
    using System;
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Runtime.Serialization;
    using System.Runtime.Serialization.Json;
    using System.Security.Cryptography;

    /// <summary>A flushed write-ahead snapshot, idempotent rollback, and one active job per installation.</summary>
    public sealed class UpdateTransaction : IDisposable
    {
        public const string MarkerName = ".rm-update-transaction.json";
        public const string JournalName = "transaction.json";
        private readonly string job;
        private readonly string target;
        private readonly string backup;
        private readonly UpdatePathGuard jobGuard;
        private readonly UpdatePathGuard targetGuard;
        private readonly UpdatePathGuard installationTreeGuard;
        private readonly FileStream installationLock;
        private UpdatePathGuard backupGuard = new UpdatePathGuard();
        private bool backupValidated;
        private Snapshot snapshot = new Snapshot();
        private bool snapshotAvailable;
        private bool ownsClaim;

        [DataContract]
        private sealed class Claim
        {
            [DataMember(IsRequired = true)] public string Job = "";
            [DataMember(IsRequired = true)] public string Phase = "";
        }

        [DataContract]
        private sealed class Snapshot
        {
            [DataMember(IsRequired = true)] public int Version;
            [DataMember(IsRequired = true)] public string Job = "";
            [DataMember(IsRequired = true)] public string Target = "";
            [DataMember(IsRequired = true)] public string State = "";
            [DataMember(IsRequired = true)] public Entry[] Files = new Entry[0];
        }

        [DataContract]
        private sealed class Entry
        {
            [DataMember(IsRequired = true)] public string Path = "";
            [DataMember(IsRequired = true)] public bool OriginalExists;
            [DataMember(IsRequired = true)] public string OriginalHash = "";
            [DataMember(IsRequired = true)] public string UpdatedHash = "";
        }

        public string State { get { return !snapshotAvailable ? "NoChanges" : snapshot.State; } }
        public bool NeedsRestart { get { return State == "InstalledPendingRestart" || State == "RolledBackPendingRestart"; } }
        public bool RecoveredUnchanged { get; private set; }

        private UpdateTransaction(string directory, string installation)
        {
            job = UpdatePathGuard.Canonical(directory);
            target = UpdatePathGuard.Canonical(installation);
            Guid identifier;
            if (!Guid.TryParseExact(new DirectoryInfo(job).Name, "N", out identifier))
                throw new IOException("Invalid protected recovery job name.");
            backup = System.IO.Path.Combine(job, "backup");
            jobGuard = UpdatePathGuard.LockBoundary(job);
            try
            {
                using (var anchor = UpdatePathGuard.LockAnchor(System.IO.Path.GetDirectoryName(target) ?? ""))
                    targetGuard = UpdatePathGuard.LockPath(target, true, false);
                string lockPath = System.IO.Path.Combine(target, ".rm-update.lock");
                if (File.Exists(lockPath)) using (var verified = UpdatePathGuard.LockPath(lockPath, true, false)) { }
                installationLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // Enumerate only after acquiring the writer lock: Complete can otherwise remove a
                // claim between enumeration and validation. The lock file itself was checked above.
                installationTreeGuard = UpdatePathGuard.LockInstallationExceptTransactionLock(target);
            }
            catch { Dispose(); throw; }
        }

        public static UpdateTransaction Begin(string directory, string installation, string[] paths, string[] updatedHashes)
        {
            var transaction = new UpdateTransaction(directory, installation);
            try
            {
                if (paths.Length == 0 || paths.Length != updatedHashes.Length || paths.Length > 25000)
                    throw new IOException("Invalid update snapshot file list.");
                if (File.Exists(transaction.JournalPath) || Directory.Exists(transaction.backup))
                    throw new IOException("The update journal or backup directory already exists.");
                if (File.Exists(transaction.MarkerPath))
                    throw new IOException("A previous update requires recovery before another update can start. See " + transaction.MarkerPath);
                var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var entries = new Entry[paths.Length];
                transaction.snapshot = new Snapshot { Version = 1, Job = transaction.job, Target = transaction.target,
                    State = "Applying", Files = entries };
                transaction.snapshotAvailable = true;
                for (int index = 0; index < paths.Length; index++)
                {
                    string relative = ValidateRelative(paths[index]);
                    if (!unique.Add(relative) || !IsHash(updatedHashes[index])) throw new IOException("Invalid update snapshot entry.");
                    string destination = System.IO.Path.Combine(transaction.target, relative);
                    if (Directory.Exists(destination)) throw new IOException("An update file collides with an existing directory: " + relative);
                    entries[index] = new Entry { Path = relative, OriginalExists = File.Exists(destination),
                        OriginalHash = File.Exists(destination) ? Hash(destination) : "", UpdatedHash = updatedHashes[index] };
                    if (File.Exists(transaction.Temporary(index, false)) || File.Exists(transaction.Temporary(index, true)))
                        throw new IOException("An update temporary file already exists.");
                }
                // Claim first. If killed during snapshot creation, no installation file has changed.
                WriteAtomic(transaction.MarkerPath, new Claim { Job = transaction.job, Phase = "Preparing" });
                transaction.ownsClaim = true;
                Directory.CreateDirectory(transaction.backup);
                for (int index = 0; index < entries.Length; index++)
                {
                    Entry entry = entries[index];
                    if (!entry.OriginalExists) continue;
                    string copy = System.IO.Path.Combine(transaction.backup, entry.Path);
                    CopyFlushed(System.IO.Path.Combine(transaction.target, entry.Path), copy);
                    if (!EqualHash(copy, entry.OriginalHash)) throw new IOException("Original backup verification failed: " + entry.Path);
                }
                transaction.backupGuard = UpdatePathGuard.LockTree(transaction.backup, true);
                transaction.backupValidated = true;
                // This entire manifest is durable BEFORE the first installed file can be changed.
                WriteAtomic(transaction.JournalPath, transaction.snapshot);
                WriteAtomic(transaction.MarkerPath, new Claim { Job = transaction.job, Phase = "Applying" });
                return transaction;
            }
            catch { transaction.Dispose(); throw; }
        }

        public void Install(int index, string stage)
        {
            if (State != "Applying") throw new IOException("This transaction is not applying files.");
            Entry entry = snapshot.Files[index];
            string source = System.IO.Path.Combine(stage, entry.Path);
            if (!EqualHash(source, entry.UpdatedHash)) throw new IOException("Staged file verification failed: " + entry.Path);
            ReplaceFrom(source, System.IO.Path.Combine(target, entry.Path), Temporary(index, false), entry.UpdatedHash);
        }

        public void CommitFiles()
        {
            if (State != "Applying") throw new IOException("Invalid update commit state.");
            foreach (Entry entry in snapshot.Files)
                if (!EqualHash(System.IO.Path.Combine(target, entry.Path), entry.UpdatedHash))
                    throw new IOException("Installed file verification failed: " + entry.Path);
            SaveState("InstalledPendingRestart");
        }

        /// <summary>Open a protected job after the writer exits. Does not require the app, its DLLs, or staged new files.</summary>
        public static UpdateTransaction OpenRecovery(string directory, string installation)
        {
            return OpenRecovery(directory, installation, false);
        }

        public static UpdateTransaction OpenRecovery(string directory, string installation, bool appRunning)
        {
            return OpenRecoveryWithRetry(directory, installation, appRunning, false);
        }

        /// <summary>Holds the installation lock without rolling back under a live startup process.</summary>
        public static UpdateTransaction OpenStartupRecovery(string directory, string installation)
        {
            return OpenRecoveryWithRetry(directory, installation, false, true);
        }

        private static UpdateTransaction OpenRecoveryWithRetry(string directory, string installation, bool appRunning, bool deferRollback)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                try { return OpenRecoveryCore(directory, installation, appRunning, deferRollback); }
                catch (Exception exception)
                {
                    if (!IsSharingViolation(exception) || DateTime.UtcNow >= deadline) throw;
                    // Windows can signal process exit before its final file handles finish closing.
                    System.Threading.Thread.Sleep(50);
                }
            }
        }

        public static bool IsSharingViolation(Exception exception)
        {
            var native = exception as Win32Exception;
            int code = native != null ? native.NativeErrorCode : exception is IOException ? exception.HResult & 0xFFFF : 0;
            return code == 32 || code == 33;
        }

        private static UpdateTransaction OpenRecoveryCore(string directory, string installation, bool appRunning, bool deferRollback)
        {
            var transaction = new UpdateTransaction(directory, installation);
            try
            {
                string phase = "";
                if (File.Exists(transaction.MarkerPath))
                {
                    Claim claim = Read<Claim>(transaction.MarkerPath, false);
                    if (!Same(claim.Job, transaction.job)) throw new IOException("A different job owns the active update marker.");
                    if (claim.Phase != "Preparing" && claim.Phase != "Applying") throw new IOException("Invalid recovery marker phase.");
                    phase = claim.Phase;
                    transaction.ownsClaim = true;
                }
                if (!File.Exists(transaction.JournalPath))
                {
                    if (transaction.ownsClaim && phase != "Preparing") throw new IOException("The durable recovery journal is missing. Recovery refuses to restart an ambiguous installation.");
                    // Begin has not published the write-ahead snapshot: installation writes were forbidden.
                    if (transaction.ownsClaim) { transaction.RecoveredUnchanged = true; transaction.ClearClaim(); }
                    return transaction;
                }
                transaction.snapshot = Read<Snapshot>(transaction.JournalPath, true);
                transaction.snapshotAvailable = true;
                transaction.ValidateSnapshot();
                if (!transaction.ownsClaim && transaction.State != "Completed" && transaction.State != "RolledBack")
                    throw new IOException("The active update marker is missing. Recovery refuses an ambiguous or superseded job.");
                if (transaction.State == "Completed" || transaction.State == "RolledBack")
                {
                    if (transaction.ownsClaim && !deferRollback) transaction.ClearClaim();
                    return transaction;
                }
                if (!deferRollback && (transaction.State == "Applying" || transaction.State == "RollingBack"))
                {
                    if (appRunning) throw new IOException("Recovery deferred because an application instance is running. Close it before running recover.ps1.");
                    transaction.Rollback();
                }
                return transaction;
            }
            catch { transaction.Dispose(); throw; }
        }

        /// <summary>A startup process already exists: coherent files need no exit/restart handoff.</summary>
        public bool CanContinueStartup()
        {
            if (State == "Applying" || State == "RollingBack") return false;
            if (!snapshotAvailable) return true;
            bool updated = State == "InstalledPendingRestart" || State == "Completed";
            foreach (Entry entry in snapshot.Files)
            {
                string path = System.IO.Path.Combine(target, entry.Path);
                bool valid = updated ? EqualHash(path, entry.UpdatedHash) :
                    entry.OriginalExists ? EqualHash(path, entry.OriginalHash) : !File.Exists(path) && !Directory.Exists(path);
                if (!valid) throw new IOException("The committed application does not match its recovery journal: " + entry.Path);
            }
            return true;
        }

        public void Rollback()
        {
            if (!snapshotAvailable) return;
            if (State == "Completed" || State == "RolledBack")
                throw new IOException("A finalized transaction cannot be rolled back.");
            if (!backupValidated) { backupGuard = UpdatePathGuard.LockTree(backup, true); backupValidated = true; }
            // Validate ALL originals before touching ANY destination. Never consume a backup during rollback.
            foreach (Entry entry in snapshot.Files)
                if (entry.OriginalExists && !EqualHash(System.IO.Path.Combine(backup, entry.Path), entry.OriginalHash))
                    throw new IOException("Recovery backup is missing or corrupt: " + entry.Path);
            SaveState("RollingBack");
            for (int index = snapshot.Files.Length - 1; index >= 0; index--)
            {
                Entry entry = snapshot.Files[index];
                string destination = System.IO.Path.Combine(target, entry.Path);
                if (Directory.Exists(destination)) throw new IOException("Recovery file collides with a directory: " + entry.Path);
                if (entry.OriginalExists)
                {
                    if (!EqualHash(destination, entry.OriginalHash))
                        ReplaceFrom(System.IO.Path.Combine(backup, entry.Path), destination, Temporary(index, true), entry.OriginalHash);
                }
                else if (File.Exists(destination)) File.Delete(destination);
                DeleteTemporary(Temporary(index, false));
                DeleteTemporary(Temporary(index, true));
            }
            SaveState("RolledBackPendingRestart");
        }

        public void Complete()
        {
            if (State == "InstalledPendingRestart") SaveState("Completed");
            else if (State == "RolledBackPendingRestart") SaveState("RolledBack");
            else if (State != "NoChanges" && State != "Completed" && State != "RolledBack")
                throw new IOException("Recovery has not restored a complete application.");
            if (ownsClaim) ClearClaim();
        }

        /// <summary>Used before app initialization. Only a protected installation can designate recovery code.</summary>
        public static string FindActiveJob(string installation)
        {
            string marker = System.IO.Path.Combine(installation, MarkerName);
            if (!File.Exists(marker)) return "";
            string directory = UpdatePathGuard.Canonical(installation);
            using (var anchor = UpdatePathGuard.LockAnchor(System.IO.Path.GetDirectoryName(directory) ?? ""))
            using (var guard = UpdatePathGuard.LockPath(directory, true, false))
            {
                string lockPath = System.IO.Path.Combine(directory, ".rm-update.lock");
                if (File.Exists(lockPath)) using (var verified = UpdatePathGuard.LockPath(lockPath, true, false)) { }
                using (var installationLease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    // Complete/claim deletion uses this same lock. Do not enumerate a tree whose
                    // transient marker can disappear, or trust the initial existence probe.
                    if (!File.Exists(marker)) return "";
                    return Read<Claim>(marker, false).Job;
                }
            }
        }

        private string MarkerPath { get { return System.IO.Path.Combine(target, MarkerName); } }
        private string JournalPath { get { return System.IO.Path.Combine(job, JournalName); } }
        private void SaveState(string state)
        {
            snapshot.State = state;
            WriteAtomic(JournalPath, snapshot);
        }

        private void ClearClaim()
        {
            if (!File.Exists(MarkerPath) || !Same(Read<Claim>(MarkerPath, false).Job, job))
                throw new IOException("The recovery marker changed unexpectedly.");
            File.Delete(MarkerPath);
            ownsClaim = false;
        }

        private void ValidateSnapshot()
        {
            if (snapshot.Version != 1 || !Same(snapshot.Job, job) || !Same(snapshot.Target, target) ||
                snapshot.Files == null || snapshot.Files.Length == 0 || snapshot.Files.Length > 25000 ||
                !new HashSet<string>(new[] { "Applying", "RollingBack", "InstalledPendingRestart", "RolledBackPendingRestart", "Completed", "RolledBack" }).Contains(snapshot.State))
                throw new IOException("Invalid recovery journal identity or state.");
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Entry entry in snapshot.Files)
                if (entry == null || !unique.Add(ValidateRelative(entry.Path)) || !IsHash(entry.UpdatedHash) ||
                    (entry.OriginalExists ? !IsHash(entry.OriginalHash) : entry.OriginalHash != ""))
                    throw new IOException("Invalid recovery journal entry.");
        }

        private string Temporary(int index, bool restore)
        {
            return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.Combine(target, snapshot.Files[index].Path)) ?? target,
                ".rm-update-" + new DirectoryInfo(job).Name + "-" + index + (restore ? ".restore" : ".pending"));
        }

        private static string ValidateRelative(string path)
        {
            if (string.IsNullOrEmpty(path) || System.IO.Path.IsPathRooted(path)) throw new IOException("Unsafe recovery path.");
            string[] parts = path.Replace('/', '\\').Split('\\');
            foreach (string part in parts)
            {
                string stem = part.Split('.')[0].ToUpperInvariant();
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(".") || part.EndsWith(" ") ||
                    part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || stem == "CON" || stem == "NUL" || stem == "PRN" ||
                    stem == "AUX" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".IndexOf(stem[3]) >= 0) ||
                    part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                    part.Equals("Recordings", StringComparison.OrdinalIgnoreCase) || part.Equals("Symbols", StringComparison.OrdinalIgnoreCase) ||
                    part.Equals("crash.log", StringComparison.OrdinalIgnoreCase) || part.StartsWith(".rm-update", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unsafe recovery path: " + path);
            }
            return System.IO.Path.Combine(parts);
        }

        private static bool Same(string first, string second)
        {
            return !string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(second) &&
                string.Equals(UpdatePathGuard.Canonical(first), UpdatePathGuard.Canonical(second), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHash(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char character in value) if (!Uri.IsHexDigit(character)) return false;
            return true;
        }

        private static string Hash(string path)
        {
            using (var input = File.OpenRead(path))
            using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "");
        }

        private static bool EqualHash(string path, string expected)
        {
            return File.Exists(path) && string.Equals(Hash(path), expected, StringComparison.OrdinalIgnoreCase);
        }

        private static T Read<T>(string path, bool high)
        {
            using (var guard = UpdatePathGuard.LockPath(path, true, high))
            using (var input = File.OpenRead(path))
            {
                var value = new DataContractJsonSerializer(typeof(T)).ReadObject(input);
                if (value == null) throw new IOException("Empty recovery record.");
                return (T)value;
            }
        }

        private static void CopyFlushed(string source, string destination)
        {
            string directory = System.IO.Path.GetDirectoryName(destination) ?? "";
            if (directory.Length == 0) throw new IOException("Invalid recovery copy directory.");
            Directory.CreateDirectory(directory);
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
        }

        private static void ReplaceFrom(string source, string destination, string temporary, string expected)
        {
            DeleteTemporary(temporary);
            CopyFlushed(source, temporary);
            if (!EqualHash(temporary, expected)) throw new IOException("Recovery temporary file verification failed.");
            MoveFlushed(temporary, destination);
        }

        private static void DeleteTemporary(string path)
        {
            if (!File.Exists(path)) return;
            using (var guard = UpdatePathGuard.LockPath(path, true, false)) { }
            File.Delete(path);
        }

        private static void WriteAtomic<T>(string path, T value)
        {
            string temporary = path + ".next";
            DeleteTemporary(temporary);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(output, value);
                output.Flush(true);
            }
            MoveFlushed(temporary, path);
        }

        private static void MoveFlushed(string source, string destination)
        {
            if (!MoveFileEx(source, destination, 0x9))
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "Atomic update replacement failed: " + destination + ": " + new Win32Exception(error).Message);
            }
        }

        public void Dispose()
        {
            if (backupGuard != null) backupGuard.Dispose();
            if (installationTreeGuard != null) installationTreeGuard.Dispose();
            if (installationLock != null) installationLock.Dispose();
            if (targetGuard != null) targetGuard.Dispose();
            if (jobGuard != null) jobGuard.Dispose();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
        private static extern bool MoveFileEx(string source, string destination, uint flags);
    }
}
