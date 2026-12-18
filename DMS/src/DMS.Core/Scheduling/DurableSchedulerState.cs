using System.Globalization;
using System.Text.Json;

namespace DMS.Core.Scheduling;

public sealed class DurableSchedulerState
{
    public int Version { get; set; } = 1;
    public Dictionary<string, SchedulerJobCursor> Cursors { get; set; } = new();
    public Dictionary<string, SchedulerRunRecord> Runs { get; set; } = new();
}

public sealed class SchedulerJobCursor
{
    public string Signature { get; set; } = "";
    public DateTime ScannedThroughUtc { get; set; }
    public DateTime? NextLocal { get; set; }
    public string TimeZone { get; set; } = "";
    public DateTime? NextCheckedUtc { get; set; }
    public string? Error { get; set; }
}

public sealed class SchedulerRunRecord
{
    public string Key { get; set; } = "";
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public string Signature { get; set; } = "";
    public DateTime ScheduledUtc { get; set; }
    public DateTime ScheduledLocal { get; set; }
    public string State { get; set; } = "Queued";
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public DateTime? NotBeforeUtc { get; set; }
    public string? Error { get; set; }
    public int Delivered { get; set; }
}

public sealed class SchedulerLiveStatus
{
    public int Version { get; set; } = 1;
    public string Mode { get; set; } = "";
    public string Host { get; set; } = "";
    public int ProcessId { get; set; }
    public string Account { get; set; } = "";
    public string State { get; set; } = "";
    public DateTime HeartbeatUtc { get; set; }
    public string? Error { get; set; }
    public int Configured { get; set; }
    public int Enabled { get; set; }
    public int Queued { get; set; }
    public int Running { get; set; }
    public int Uncertain { get; set; }
    public SchedulerDependencyStatus? Sql { get; set; }
    public List<SchedulerJobStatus> Jobs { get; set; } = new();
}

// An immutable snapshot; null means that no SQL probe has run yet.
public sealed record SchedulerDependencyStatus(bool Ready, DateTime CheckedUtc, string? Error);

public sealed class SchedulerJobStatus
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public DateTime? NextLocal { get; set; }
    public string TimeZone { get; set; } = "";
    public string? LastState { get; set; }
    public DateTime? LastScheduledLocal { get; set; }
    public string? Error { get; set; }
}

public static class SchedulerStateFiles
{
    public const string StateFileName = "scheduler-state-v1.json";
    public const string StatusFileName = "scheduler-status-v1.json";
    public const string LeaseFileName = "scheduler-owner-v1.lock";
    public const string PrimaryLeaseFileName = "scheduler-primary-v1.lock";
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    // Windows/SMB can briefly deny a rename while a reader or antivirus
    // holds the destination, including when readers allow FileShare.Delete.
    // Retry only sharing/access failures, never remove the destination and
    // never fall back to a non-atomic in-place write.
    private const int FileAccessAttempts = 12;
    private static bool IsTransientFileAccess(Exception ex) =>
        (ex is IOException or UnauthorizedAccessException) &&
        (ex.HResult & 0xFFFF) is 5 or 11 or 32 or 33;

    private static void Backoff(int attempt) =>
        Thread.Sleep(Math.Min(25 * (1 << Math.Min(attempt, 4)), 250));

    public static T Read<T>(string path) where T : class
    {
        byte[] bytes;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Release the shared read handle before deserializing. This
                // shortens the Windows destination-lock window substantially.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    bytes = memory.ToArray();
                }
                break;
            }
            catch (Exception ex) when (IsTransientFileAccess(ex) && attempt + 1 < FileAccessAttempts)
            {
                Backoff(attempt);
            }
        }

        // Preserve the reader's existing UTF-8 BOM tolerance.
        ReadOnlySpan<byte> json = bytes;
        if (json.Length >= 3 && json[0] == 0xEF && json[1] == 0xBB && json[2] == 0xBF)
            json = json[3..];
        try { return JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException($"Empty JSON: {path}"); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid JSON: {path}", ex); }
    }

    public static void Write<T>(string path, T value) => Write(path, value, null);

    public static void Write<T>(string path, T value, Action? verifyOwnership)
    {
        // Same-directory rename: readers see either the old or the complete new state.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Options);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; ; attempt++)
            {
                // If the SMB owner handle was lost during backoff, abort.
                // Ownership verification is deliberately outside the retry catch.
                verifyOwnership?.Invoke();
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (IsTransientFileAccess(ex))
                {
                    if (attempt + 1 >= FileAccessAttempts)
                        throw new IOException($"Could not atomically replace '{path}' after {FileAccessAttempts} attempts. Check active file handles and write/delete permissions.", ex);
                    Backoff(attempt);
                }
            }
        }
        finally { try { File.Delete(temp); } catch { } }
    }

    public static DurableSchedulerState LoadState(string root)
    {
        var path = Path.Combine(root, StateFileName);
        try
        {
            var state = Read<DurableSchedulerState>(path);
            if (state.Version != 1 || state.Cursors is null || state.Runs is null ||
                state.Runs.Any(x => x.Value is null || x.Key != x.Value.Key ||
                    x.Value.State is not ("Queued" or "Running" or "Success" or "Failed" or "Uncertain" or "Cancelled")))
                throw new InvalidDataException("Invalid or unsupported scheduler state; refusing to replay jobs.");
            return state;
        }
        catch (FileNotFoundException) { return new DurableSchedulerState(); }
    }
}

/// <summary>One cooperating automatic scheduler per shared Scheduler directory.</summary>
public sealed class SchedulerShareLease : IDisposable
{
    private readonly FileStream _stream;
    private SchedulerShareLease(FileStream stream) => _stream = stream;

    public static SchedulerShareLease? TryAcquire(string root) => TryAcquireFile(root, SchedulerStateFiles.LeaseFileName);

    // The Windows service keeps this handle while waiting for or owning the queue.
    // The user worker probes it and briefly holds it while claiming a run.
    // Never delete either lock file; ownership is the open SMB handle, not file existence.
    public static SchedulerShareLease? TryAcquirePrimary(string root) =>
        TryAcquireFile(root, SchedulerStateFiles.PrimaryLeaseFileName);

    public static SchedulerShareLease? TryAcquireJob(string root, string jobId)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(DurableSchedulerPlanner.JobKey(jobId))));
        return TryAcquireFile(Path.Combine(root, "SchedulerJobLocks"), hash + ".lock");
    }

    private static SchedulerShareLease? TryAcquireFile(string root, string fileName)
    {
        Directory.CreateDirectory(root);
        try
        {
            return new SchedulerShareLease(new FileStream(Path.Combine(root, fileName),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough));
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 or 11) { return null; }
    }

    public void Verify()
    {
        // Force a write to the server-side handle before any state transition.
        _stream.Position = 0;
        _stream.WriteByte(1);
        _stream.Flush(flushToDisk: true);
    }
    public void Dispose() => _stream.Dispose();
}

public static class DurableSchedulerPlanner
{
    public const int CatchupHours = 48;
    public const int HistoryDays = 90;
    public static DateTime Minute(DateTime utc) => new(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, DateTimeKind.Utc);
    public static string JobKey(string id) => id.Trim().ToUpperInvariant();
    public static string Signature(ScheduledJobDefinition job) => $"{job.IsEnabled}|{job.CronExpression?.Trim()}|{job.TimeZoneId?.Trim()}";

    public static void ValidateJobs(IReadOnlyList<ScheduledJobDefinition> jobs)
    {
        if (jobs.Any(j => j is null || string.IsNullOrWhiteSpace(j.Id)) ||
            jobs.GroupBy(j => JobKey(j.Id)).Any(g => g.Count() > 1))
            throw new InvalidDataException("Missing or duplicate scheduler job IDs.");
    }

    public static void RecoverInterrupted(DurableSchedulerState state, DateTime now, Action<string>? log = null)
    {
        foreach (var run in state.Runs.Values.Where(r => r.State == "Running"))
        {
            run.State = "Uncertain";
            run.FinishedUtc = now;
            run.Error = "Interrupted after durable start; automatic retry suppressed because delivery may have happened.";
            log?.Invoke($"JOB_UNCERTAIN Id={run.JobId}; Scheduled={run.ScheduledLocal:O}");
        }
    }

    public static void Plan(DurableSchedulerState state, IReadOnlyList<ScheduledJobDefinition> jobs, DateTime utcNow, Action<string>? log = null)
    {
        ValidateJobs(jobs);
        var now = Minute(utcNow);
        var present = jobs.Select(j => JobKey(j.Id)).ToHashSet();
        foreach (var key in state.Cursors.Keys.Where(k => !present.Contains(k)).ToArray()) state.Cursors.Remove(key);
        foreach (var job in jobs)
        {
            var key = JobKey(job.Id);
            var signature = Signature(job);
            state.Cursors.TryGetValue(key, out var old);
            var same = old is not null && old.Signature == signature;
            var cursor = same ? old! : new SchedulerJobCursor { Signature = signature, ScannedThroughUtc = now.AddMinutes(-1) };
            state.Cursors[key] = cursor;
            if (!job.IsEnabled) { cursor.ScannedThroughUtc = now; cursor.NextLocal = null; cursor.Error = null; continue; }
            CronSchedule cron;
            TimeZoneInfo zone;
            try
            {
                cron = CronSchedule.Parse(job.CronExpression);
                zone = SchedulerTimeZone.Resolve(job.TimeZoneId);
            }
            catch (Exception ex) when (ex is FormatException or TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
            {
                if (cursor.Error != ex.Message) log?.Invoke($"JOB_INVALID Id={job.Id}; Error={ex.Message}");
                cursor.Error = ex.Message;
                cursor.NextLocal = null;
                cursor.ScannedThroughUtc = now;
                continue;
            }
            cursor.Error = null;
            cursor.TimeZone = zone.Id;
            var earliest = now.AddHours(-CatchupHours).AddMinutes(1);
            var start = cursor.ScannedThroughUtc.AddMinutes(1);
            if (start < earliest)
            {
                log?.Invoke($"CATCHUP_LIMIT Id={job.Id}; From={start:O}; Resuming={earliest:O}");
                start = earliest;
            }
            for (var utc = start; utc <= now; utc = utc.AddMinutes(1))
            {
                var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), DateTimeKind.Unspecified);
                if (!cron.IsMatch(local)) continue;
                // Local minute identity intentionally suppresses the repeated DST hour.
                var runKey = key + "|" + zone.Id + "|" + local.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
                if (state.Runs.ContainsKey(runKey)) continue;
                state.Runs.Add(runKey, new SchedulerRunRecord { Key = runKey, JobId = job.Id, JobName = job.Name,
                    Signature = signature, ScheduledUtc = utc, ScheduledLocal = local });
                log?.Invoke($"JOB_QUEUED Id={job.Id}; Scheduled={local:O}; Utc={utc:O}; Catchup={utc < now}");
            }
            if (now > cursor.ScannedThroughUtc) cursor.ScannedThroughUtc = now;
            var localNow = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(now, zone), DateTimeKind.Unspecified);
            if (!same || cursor.NextCheckedUtc is null ||
                (cursor.NextLocal is null && cursor.NextCheckedUtc.Value.AddDays(1) <= now) ||
                (cursor.NextLocal.HasValue && cursor.NextLocal.Value <= localNow))
            {
                var next = cron.GetNextOccurrence(localNow);
                while (next.HasValue && zone.IsInvalidTime(next.Value)) next = cron.GetNextOccurrence(next.Value);
                cursor.NextLocal = next;
                cursor.NextCheckedUtc = now;
            }
        }
    }

    // Archive terminal history before deleting it from the active state. A crash
    // between archive and state commit is harmless: archive keys are idempotent.
    public static void ArchiveHistory(string root, DurableSchedulerState state, DateTime now, Action? verifyOwnership = null)
    {
        var old = state.Runs.Values.Where(r => r.State is "Success" or "Failed" or "Cancelled")
            .Where(r => r.FinishedUtc.HasValue && r.FinishedUtc.Value < now.AddDays(-HistoryDays)).ToArray();
        if (old.Length == 0) return;
        var folder = Path.Combine(root, "SchedulerHistory");
        Directory.CreateDirectory(folder);
        foreach (var group in old.GroupBy(r => r.ScheduledUtc.ToString("yyyy-MM", CultureInfo.InvariantCulture)))
        {
            var path = Path.Combine(folder, group.Key + ".json");
            Dictionary<string, SchedulerRunRecord> archive;
            try { archive = SchedulerStateFiles.Read<Dictionary<string, SchedulerRunRecord>>(path); }
            catch (FileNotFoundException) { archive = new(); }
            foreach (var run in group) archive[run.Key] = run;
            SchedulerStateFiles.Write(path, archive, verifyOwnership);
            foreach (var run in group) state.Runs.Remove(run.Key);
        }
    }
}
