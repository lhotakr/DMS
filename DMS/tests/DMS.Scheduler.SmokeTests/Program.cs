using DMS.Core.Scheduling;
using DMS.Core.Transactions;
using DMS.Integration.Mes.Database;
using Microsoft.Data.SqlClient;
using System.Collections.Concurrent;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
}
static ScheduledJobDefinition Job(string id, string cron = "* * * * *") => new()
{
    Id = id, Name = id, IsEnabled = true, TimeZoneId = "UTC", CronExpression = cron,
    Deliveries = new() { new() { Type = "ServerFolder", IsEnabled = true } }
};
static async Task Until(Func<bool> predicate, string reason)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!predicate())
    {
        try { await Task.Delay(50, timeout.Token); }
        catch (OperationCanceledException) { throw new Exception("Timeout: " + reason); }
    }
}
static async Task Stop(Task task, CancellationTokenSource cts)
{
    cts.Cancel();
    try { await task.WaitAsync(TimeSpan.FromSeconds(15)); }
    catch (OperationCanceledException) { }
}

var root = Path.Combine(Path.GetTempPath(), "DMS-Scheduler-Test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // Regression: Windows Move(overwrite:true) can fail while another
    // process holds a read handle without delete sharing. The old snapshot
    // must remain readable and the write must succeed after release.
    var atomicPath = Path.Combine(root, "atomic-status.json");
    SchedulerStateFiles.Write(atomicPath, new SchedulerLiveStatus { Configured = 1 });
    var attemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var attempts = 0;
    Task writeTask;
    using (var blockingReader = new FileStream(atomicPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        writeTask = Task.Run(() => SchedulerStateFiles.Write(atomicPath, new SchedulerLiveStatus { Configured = 2 },
            () => { Interlocked.Increment(ref attempts); attemptStarted.TrySetResult(); }));
        await attemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(350);
        if (!writeTask.IsCompleted)
        {
            Check(SchedulerStateFiles.Read<SchedulerLiveStatus>(atomicPath).Configured == 1,
                "Blocked replacement leaves previous complete snapshot visible");
        }
    }
    await writeTask.WaitAsync(TimeSpan.FromSeconds(5));
    Check(SchedulerStateFiles.Read<SchedulerLiveStatus>(atomicPath).Configured == 2 && attempts >= 1,
        "Atomic snapshot replacement succeeds after overlapping reader closes");
    try
    {
        SchedulerStateFiles.Write(atomicPath, new SchedulerLiveStatus { Configured = 3 },
            () => throw new InvalidOperationException("Test owner lost"));
        throw new Exception("Commit without ownership was accepted");
    }
    catch (InvalidOperationException ex) when (ex.Message == "Test owner lost") { }
    Check(SchedulerStateFiles.Read<SchedulerLiveStatus>(atomicPath).Configured == 2 &&
          !Directory.EnumerateFiles(root, "atomic-status.json.*.tmp").Any(),
        "Lost owner aborts commit, preserves old snapshot and cleans temporary file");

    // SCH00 must be installed even if the deployed definition list already
    // includes JOB10. It must not be granted broader roles than JOB10 by default.
    var configuredJob = new TransactionDefinition
    {
        Code = "JOB10", HandlerKey = "JobScheduler", Module = "System", Roles = new() { "CUSTOM_ROLE" }
    };
    var definitions = ScheduledJobsTransactionDefinitions.AddMissing(new[] { configuredJob });
    var monitor = definitions.Single(d => d.Code == "SCH00");
    Check(monitor.HandlerKey == "SchedulerMonitor" && !monitor.RequiresArticleNumber &&
        monitor.Roles.SequenceEqual(configuredJob.Roles) && definitions.Count(d => d.Code == "JOB10") == 1,
        "SCH00 registered independently and inherits JOB10 authorization");
    var oldMonitor = new TransactionDefinition
    {
        Code = "SCH00", HandlerKey = "Legacy", IsActive = false, RequiresArticleNumber = true,
        Module = "System", Roles = new() { "DMS_ADMIN" }
    };
    var repaired = ScheduledJobsTransactionDefinitions.AddMissing(new[] { configuredJob, oldMonitor }).Single(d => d.Code == "SCH00");
    Check(repaired.HandlerKey == "SchedulerMonitor" && !repaired.RequiresArticleNumber &&
        !repaired.IsActive && repaired.Roles.SequenceEqual(oldMonitor.Roles),
        "Existing SCH00 handler repaired without overriding configured roles or visibility");
    Check(!ScheduledJobsTransactionDefinitions.AddMissing(new[] { configuredJob }, monitorDisabled: true)
        .Any(d => d.Code == "SCH00"), "Explicitly disabled SCH00 is not silently re-enabled");

    var start = new DateTime(2026, 12, 11, 6, 0, 0, DateTimeKind.Utc);
    var jobs = new[] { Job("A"), Job("B", "1 6 * * *") };
    var state = new DurableSchedulerState();
    DurableSchedulerPlanner.Plan(state, jobs, start);
    Check(state.Runs.Count == 1, "First launch queues only current minute; no legacy replay");
    DurableSchedulerPlanner.Plan(state, jobs, start.AddMinutes(2));
    Check(state.Runs.Count == 4 && state.Runs.Values.Any(r => r.JobId == "B" && r.ScheduledLocal.Minute == 1), "Missed minutes queued after delay");
    DurableSchedulerPlanner.Plan(state, jobs, start.AddMinutes(2));
    Check(state.Runs.Count == 4, "Repeated tick does not duplicate");
    var running = state.Runs.Values.First(); running.State = "Running";
    SchedulerStateFiles.Write(Path.Combine(root, SchedulerStateFiles.StateFileName), state);
    state = SchedulerStateFiles.LoadState(root);
    DurableSchedulerPlanner.RecoverInterrupted(state, start.AddMinutes(3));
    Check(state.Runs.Values.Count(r => r.State == "Uncertain") == 1, "Interrupted run is never blindly retried");
    DurableSchedulerPlanner.Plan(state, jobs, start.AddMinutes(3));
    Check(state.Runs.Count == 5, "Persistent cursor resumes after restart");
    var newJob = Job("NEW");
    DurableSchedulerPlanner.Plan(state, new[] { newJob }, start.AddMinutes(7));
    Check(state.Runs.Values.Count(r => r.JobId == "NEW") == 1, "New job does not replay earlier minutes");
    newJob.IsEnabled = false;
    DurableSchedulerPlanner.Plan(state, new[] { newJob }, start.AddMinutes(9));
    Check(state.Runs.Values.Count(r => r.JobId == "NEW") == 1, "Disabled job is not planned");
    newJob.IsEnabled = true;
    DurableSchedulerPlanner.Plan(state, new[] { newJob }, start.AddMinutes(11));
    Check(state.Runs.Values.Count(r => r.JobId == "NEW") == 2, "Re-enabled job does not backfill disabled interval");
    var invalid = Job("BAD", "invalid");
    DurableSchedulerPlanner.Plan(state, new[] { invalid, Job("OK") }, start);
    Check(state.Cursors["BAD"].Error is not null && state.Runs.Values.Any(r => r.JobId == "OK"), "Invalid cron does not disable other jobs");
    var capped = new DurableSchedulerState();
    DurableSchedulerPlanner.Plan(capped, new[] { Job("CAP") }, start);
    DurableSchedulerPlanner.Plan(capped, new[] { Job("CAP") }, start.AddDays(3));
    Check(capped.Runs.Count == 1 + 48 * 60, "48-hour catch-up cap");
    var dst = new DurableSchedulerState();
    var prague = Job("DST", "30 2 * * *"); prague.TimeZoneId = "Europe/Prague";
    var fallback = new DateTime(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc);
    DurableSchedulerPlanner.Plan(dst, new[] { prague }, fallback);
    DurableSchedulerPlanner.Plan(dst, new[] { prague }, fallback.AddHours(2));
    Check(dst.Runs.Count == 1, "Repeated DST local minute executes only once");
    using (var lease = SchedulerShareLease.TryAcquire(root))
    {
        Check(lease is not null, "Shared lock acquired");
        using var second = SchedulerShareLease.TryAcquire(root);
        Check(second is null, "Second instance cannot acquire shared lock");
    }
    using (var lease = SchedulerShareLease.TryAcquire(root)) Check(lease is not null, "Released lock can be acquired");
    using (var jobLock = SchedulerShareLease.TryAcquireJob(root, "same"))
    {
        Check(jobLock is not null, "Job lock acquired");
        using var duplicate = SchedulerShareLease.TryAcquireJob(root, "SAME");
        using var different = SchedulerShareLease.TryAcquireJob(root, "different");
        Check(duplicate is null && different is not null, "Manual and automatic runs share a case-insensitive per-job lock");
    }
    var archiveState = new DurableSchedulerState();
    DurableSchedulerPlanner.Plan(archiveState, new[] { Job("ARCHIVE") }, start.AddDays(-91));
    var archived = archiveState.Runs.Values.Single(); archived.State = "Success"; archived.FinishedUtc = start.AddDays(-91);
    DurableSchedulerPlanner.ArchiveHistory(root, archiveState, start);
    var archiveFile = Path.Combine(root, "SchedulerHistory", archived.ScheduledUtc.ToString("yyyy-MM") + ".json");
    Check(archiveState.Runs.Count == 0 && SchedulerStateFiles.Read<Dictionary<string, SchedulerRunRecord>>(archiveFile).ContainsKey(archived.Key), "Old terminal history archived without deletion");
    var broken = Path.Combine(root, "broken.json"); File.WriteAllText(broken, "{");
    try { SchedulerStateFiles.Read<ScheduledJobFile>(broken); throw new Exception("Corrupt config accepted"); }
    catch (InvalidDataException) { Console.WriteLine("PASS: corrupt JSON fails closed"); }

    var liveRoot = Path.Combine(root, "live"); Directory.CreateDirectory(liveRoot);
    var jobsPath = Path.Combine(liveRoot, "jobs.json");
    var statusPath = Path.Combine(liveRoot, SchedulerStateFiles.StatusFileName);
    SchedulerStateFiles.Write(jobsPath, new ScheduledJobFile { Jobs = new() { Job("slow", "0 6 * * *"), Job("next", "1 6 * * *") } });
    long clockTicks = start.Ticks;
    DateTime Clock() => new(Interlocked.Read(ref clockTicks), DateTimeKind.Utc);
    var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var nextStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    async Task<ScheduledJobRunResult> Run(ScheduledJobDefinition j, DateTime when, CancellationToken token)
    {
        Interlocked.Increment(ref calls);
        if (j.Id == "slow") { slowStarted.TrySetResult(); await release.Task.WaitAsync(token); }
        else { Check(when.Minute == 1, "Original scheduled minute passed to generator"); nextStarted.TrySetResult(); }
        return ScheduledJobRunResult.Ok(j.Id, Clock(), Clock(), new[] { "test" });
    }
    using (var cts = new CancellationTokenSource())
    {
        var engine = new DurableSchedulerEngine(liveRoot, jobsPath, Run, () => { }, _ => { }, Console.WriteLine, Clock);
        var task = engine.RunLoopAsync("SERVICE", TimeSpan.FromMilliseconds(100), cts.Token);
        try
        {
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Interlocked.Exchange(ref clockTicks, start.AddMinutes(1).Ticks);
            await Until(() => { try { var s = SchedulerStateFiles.Read<SchedulerLiveStatus>(statusPath); return s.Queued == 1 && s.Running == 1 && s.HeartbeatUtc == Clock(); } catch (IOException) { return false; } }, "Heartbeat / queue while generator blocked");
            Check(calls == 1, "Planner keeps running while report generation is blocked");
            release.TrySetResult();
            await nextStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Until(() => SchedulerStateFiles.LoadState(liveRoot).Runs.Values.Count(r => r.State == "Success") == 2, "Both reports completed");
        }
        finally { await Stop(task, cts); }
    }
    using (var cts = new CancellationTokenSource())
    {
        var restarted = new DurableSchedulerEngine(liveRoot, jobsPath, Run, () => { }, _ => { }, Console.WriteLine, Clock);
        var task = restarted.RunLoopAsync("SERVICE", TimeSpan.FromMilliseconds(100), cts.Token);
        try { await Task.Delay(800); Check(calls == 2, "Restart in same minute does not repeat completed reports"); }
        finally { await Stop(task, cts); }
    }
    var deferRoot = Path.Combine(root, "defer"); Directory.CreateDirectory(deferRoot);
    var deferJobs = Path.Combine(deferRoot, "jobs.json");
    SchedulerStateFiles.Write(deferJobs, new ScheduledJobFile { Jobs = new() { Job("defer", "0 6 * * *") } });
    Interlocked.Exchange(ref clockTicks, start.Ticks);
    var available = 0; var deferCalls = 0;
    using (var cts = new CancellationTokenSource())
    {
        var engine = new DurableSchedulerEngine(deferRoot, deferJobs,
            (j, when, ct) => { Interlocked.Increment(ref deferCalls); return Task.FromResult(ScheduledJobRunResult.Ok(j.Id, Clock(), Clock(), new[] { "test" })); },
            () => { }, _ => { if (Volatile.Read(ref available) == 0) throw new IOException("Test path unavailable"); }, Console.WriteLine, Clock);
        var task = engine.RunLoopAsync("SERVICE", TimeSpan.FromMilliseconds(100), cts.Token);
        try
        {
            await Until(() => SchedulerStateFiles.LoadState(deferRoot).Runs.Values.Any(r => r.State == "Queued" && r.NotBeforeUtc.HasValue), "Deferred output");
            Check(deferCalls == 0, "Unavailable output prevents report/delivery start");
            Volatile.Write(ref available, 1); Interlocked.Exchange(ref clockTicks, start.AddMinutes(1).Ticks);
            await Until(() => SchedulerStateFiles.LoadState(deferRoot).Runs.Values.Any(r => r.State == "Success"), "Output restored");
            Check(deferCalls == 1, "Deferred occurrence resumes exactly once");
        }
        finally { await Stop(task, cts); }
    }
    var sqlRoot = Path.Combine(root, "sql-defer"); Directory.CreateDirectory(sqlRoot);
    var sqlJobs = Path.Combine(sqlRoot, "jobs.json");
    SchedulerStateFiles.Write(sqlJobs, new ScheduledJobFile { Jobs = new() { Job("sql", "0 6 * * *") } });
    Interlocked.Exchange(ref clockTicks, start.Ticks);
    var sqlAvailable = 0; var sqlCalls = 0;
    using (var cts = new CancellationTokenSource())
    {
        var engine = new DurableSchedulerEngine(sqlRoot, sqlJobs,
            (j, when, ct) => { Interlocked.Increment(ref sqlCalls); return Task.FromResult(ScheduledJobRunResult.Ok(j.Id, Clock(), Clock(), new[] { "test" })); },
            () => { }, _ => { }, Console.WriteLine, Clock,
            verifyJobReady: (_, _) => Task.FromResult<string?>(Volatile.Read(ref sqlAvailable) == 0 ? "WINDOWS_AUTH_SSPI" : null));
        var task = engine.RunLoopAsync("SERVICE", TimeSpan.FromMilliseconds(100), cts.Token);
        try
        {
            await Until(() => SchedulerStateFiles.LoadState(sqlRoot).Runs.Values.Any(r => r.State == "Queued" && r.NotBeforeUtc.HasValue && r.Error == "WINDOWS_AUTH_SSPI"), "SQL authentication failure defers occurrence");
            Check(sqlCalls == 0, "SQL preflight failure prevents report generation or delivery");
            Volatile.Write(ref sqlAvailable, 1);
            Interlocked.Exchange(ref clockTicks, start.AddMinutes(1).Ticks);
            await Until(() => SchedulerStateFiles.LoadState(sqlRoot).Runs.Values.Any(r => r.State == "Success"), "SQL connection restored");
            Check(sqlCalls == 1, "Deferred SQL occurrence resumes exactly once without delivery replay");
        }
        finally { await Stop(task, cts); }
    }
    // No real SQL connection: verify the exact endpoint and unchanged Windows/TLS flags.
    var mes = new MesDatabaseConnectionSettings { Server = "legacy-alias", Encrypt = true, TrustServerCertificate = false };
    var factory = new MesSqlConnectionFactory();
    Check(new SqlConnectionStringBuilder(factory.BuildConnectionString(mes)).DataSource == "legacy-alias",
        "No SQL alias preserves configured endpoint");
    mes.SqlAliases["LEGACY-ALIAS"] = "tcp:sql.example.invalid,1544";
    var connection = new SqlConnectionStringBuilder(factory.BuildConnectionString(mes));
    Check(connection.DataSource == "tcp:sql.example.invalid,1544" && connection.IntegratedSecurity &&
        !connection.TrustServerCertificate && mes.Server == "legacy-alias",
        "SQL alias maps exactly without changing Windows authentication or TLS trust");
    mes.SqlAliases["legacy-alias"] = "another.example.invalid";
    try { factory.BuildConnectionString(mes); throw new Exception("Ambiguous alias accepted"); }
    catch (InvalidDataException) { Console.WriteLine("PASS: ambiguous SQL aliases fail closed"); }

    // Primary always owns when available; the secondary takes over after the
    // service releases its SMB handles, then drains work on the service's return.
    var failoverRoot = Path.Combine(root, "failover"); Directory.CreateDirectory(failoverRoot);
    var failoverJobs = Path.Combine(failoverRoot, "jobs.json");
    var failoverStatus = Path.Combine(failoverRoot, SchedulerStateFiles.StatusFileName);
    SchedulerStateFiles.Write(failoverJobs, new ScheduledJobFile { Jobs = new() {
        Job("first", "0 6 * * *"), Job("slow", "1 6 * * *"), Job("final", "2 6 * * *")
    } });
    Interlocked.Exchange(ref clockTicks, start.Ticks);
    var occurrences = new ConcurrentQueue<string>();
    var backupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var backupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    DurableSchedulerEngine NewEngine(string owner) => new(failoverRoot, failoverJobs,
        async (j, when, ct) =>
        {
            occurrences.Enqueue(owner + ":" + j.Id);
            if (owner == "backup" && j.Id == "slow")
            {
                backupStarted.TrySetResult();
                await backupRelease.Task.WaitAsync(ct);
            }
            return ScheduledJobRunResult.Ok(j.Id, Clock(), Clock(), new[] { "test" });
        }, () => { }, _ => { }, Console.WriteLine, Clock);

    bool Active(string mode)
    {
        try
        {
            var s = SchedulerStateFiles.Read<SchedulerLiveStatus>(failoverStatus);
            return s.State == "Active" && s.Mode == mode;
        }
        catch (IOException) { return false; }
    }

    using (var primaryStop = new CancellationTokenSource())
    using (var backupStop = new CancellationTokenSource())
    using (var returningStop = new CancellationTokenSource())
    {
        var primaryTask = NewEngine("primary").RunLoopAsync("SERVICE", TimeSpan.FromMilliseconds(100), primaryStop.Token);
        Task? backupTask = null, returningTask = null;
        try
        {
            await Until(() => Active("SERVICE") && SchedulerStateFiles.LoadState(failoverRoot).Runs.Values.Any(r => r.JobId == "first" && r.State == "Success"), "Primary running");
            backupTask = NewEngine("backup").RunLoopAsync("USER_BACKGROUND", TimeSpan.FromMilliseconds(100), backupStop.Token);
            await Task.Delay(350);
            Check(Active("SERVICE") && occurrences.SequenceEqual(new[] { "primary:first" }), "PC startup keeps active service in control");
            await Stop(primaryTask, primaryStop);
            await Until(() => Active("USER_BACKGROUND"), "Secondary takeover");
            Interlocked.Exchange(ref clockTicks, start.AddMinutes(1).Ticks);
            await backupStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

            returningTask = NewEngine("primary").RunLoopAsync("SERVICE", TimeSpan.FromMilliseconds(100), returningStop.Token);
            await Until(() =>
            {
                using var probe = SchedulerShareLease.TryAcquirePrimary(failoverRoot);
                return probe is null;
            }, "Returning service owns priority gate");
            Interlocked.Exchange(ref clockTicks, start.AddMinutes(2).Ticks);
            await Until(() => SchedulerStateFiles.LoadState(failoverRoot).Runs.Values.Any(r => r.JobId == "final" && r.State == "Queued"),
                "Final occurrence queued while backup is busy");
            Check(Active("USER_BACKGROUND") && !occurrences.Contains("primary:final"), "Returning service waits for in-flight backup job");
            backupRelease.TrySetResult();
            await Until(() => Active("SERVICE") && SchedulerStateFiles.LoadState(failoverRoot).Runs.Values.Count(r => r.State == "Success") == 3,
                "Primary resumes and finishes queued work");
            Check(occurrences.SequenceEqual(new[] { "primary:first", "backup:slow", "primary:final" }),
                "Failover and handover preserve exactly one claim per planned occurrence");
        }
        finally
        {
            backupRelease.TrySetResult();
            // Cancel all contenders before awaiting cleanup.
            primaryStop.Cancel(); backupStop.Cancel(); returningStop.Cancel();
            await Stop(primaryTask, primaryStop);
            if (backupTask is not null) await Stop(backupTask, backupStop);
            if (returningTask is not null) await Stop(returningTask, returningStop);
        }
    }

    Console.WriteLine("ALL SCHEDULER SMOKE TESTS PASSED");
}
finally { Directory.Delete(root, recursive: true); }
