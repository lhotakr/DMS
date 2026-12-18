namespace DMS.Core.Scheduling;

/// <summary>Persistent planner + serial consumer, independent of the Windows host.</summary>
public sealed class DurableSchedulerEngine
{
    private readonly string _root, _jobsPath;
    private readonly Func<ScheduledJobDefinition, DateTime, CancellationToken, Task<ScheduledJobRunResult>> _run;
    private readonly Action _verifyInputs;
    private readonly Action<ScheduledJobDefinition> _verifyOutputs;
    private readonly Func<ScheduledJobDefinition, CancellationToken, Task<string?>>? _verifyJobReady;
    private readonly Action<string>? _log;
    private readonly Func<SchedulerDependencyStatus?>? _sqlStatus;
    private readonly Func<DateTime> _utcNow;
    private readonly object _gate = new();
    private DurableSchedulerState _state = new();
    private IReadOnlyList<ScheduledJobDefinition> _jobs = Array.Empty<ScheduledJobDefinition>();
    private SchedulerShareLease? _lease;
    private SchedulerShareLease? _primaryLease;
    private bool _hasPublished;

    public DurableSchedulerEngine(string root, string jobsPath,
        Func<ScheduledJobDefinition, DateTime, CancellationToken, Task<ScheduledJobRunResult>> run,
        Action verifyInputs, Action<ScheduledJobDefinition> verifyOutputs,
        Action<string>? log = null, Func<DateTime>? utcNow = null,
        Func<ScheduledJobDefinition, CancellationToken, Task<string?>>? verifyJobReady = null,
        Func<SchedulerDependencyStatus?>? sqlStatus = null)
    {
        _root = root; _jobsPath = jobsPath; _run = run;
        _verifyInputs = verifyInputs; _verifyOutputs = verifyOutputs;
        _log = log; _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _verifyJobReady = verifyJobReady;
        _sqlStatus = sqlStatus;
    }

    private IReadOnlyList<ScheduledJobDefinition> ReadJobs()
    {
        _verifyInputs();
        var file = SchedulerStateFiles.Read<ScheduledJobFile>(_jobsPath);
        if (file.Jobs is null) throw new InvalidDataException("Jobs collection is null.");
        DurableSchedulerPlanner.ValidateJobs(file.Jobs);
        return file.Jobs;
    }

    public async Task RunLoopAsync(string mode, TimeSpan pollInterval, CancellationToken token)
    {
        // Old configurations with very large intervals must not suppress the heartbeat.
        var delay = TimeSpan.FromMilliseconds(Math.Clamp(pollInterval.TotalMilliseconds, 50, 20_000));
        var primary = string.Equals(mode, "SERVICE", StringComparison.OrdinalIgnoreCase);
        var announced = false;
        try
        {
            // A service announces its intention before attempting the owner lock.
            // No heartbeat timeout overrides an actual open owner handle.
            if (primary)
            {
                while ((_primaryLease = SchedulerShareLease.TryAcquirePrimary(_root)) is null)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Delay(delay, token);
                }
                _primaryLease.Verify();
                _log?.Invoke("SCHEDULER_PRIMARY_REQUESTED Mode=SERVICE");
            }

            while (true)
            {
                token.ThrowIfCancellationRequested();
                _primaryLease?.Verify();

                // Acquire in consistent order (primary gate, then owner); the
                // secondary releases the gate immediately, keeping only owner.
                using (var gate = primary ? null : SchedulerShareLease.TryAcquirePrimary(_root))
                {
                    if (primary || gate is not null)
                    {
                        gate?.Verify();
                        _lease = SchedulerShareLease.TryAcquire(_root);
                    }
                }
                if (_lease is null)
                {
                    if (!announced)
                    {
                        _log?.Invoke($"SCHEDULER_STANDBY Mode={mode}; Reason={(primary ? "WaitingForOwner" : "PrimaryOrSharedOwnerActive")}");
                        announced = true;
                    }
                    await Task.Delay(delay, token);
                    continue;
                }

                announced = false;
                await RunOwnedAsync(mode, primary, delay, token);
                // Only a voluntary handover returns normally. Re-enter standby
                // and stay available if the service later stops.
            }
        }
        finally
        {
            _primaryLease?.Dispose();
            _primaryLease = null;
        }
    }

    private async Task RunOwnedAsync(string mode, bool primary, TimeSpan delay, CancellationToken token)
    {
        using var ownership = _lease!;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            lock (_gate)
            {
                ownership.Verify();
                _state = SchedulerStateFiles.LoadState(_root);
                DurableSchedulerPlanner.RecoverInterrupted(_state, _utcNow(), _log);
                Persist();
            }
            _log?.Invoke($"SCHEDULER_ACTIVE Mode={mode}; Host={Environment.MachineName}; PID={Environment.ProcessId}; StateRoot={_root}");
            PlanAndPublish(mode);
            // Run report work on a separate task, even if a report has synchronous CPU/SQL setup.
            var planner = Task.Run(() => PlannerLoopAsync(mode, delay, stop.Token), CancellationToken.None);
            var worker = Task.Run(() => WorkerLoopAsync(primary, stop.Token), CancellationToken.None);
            await Task.WhenAny(planner, worker);
            stop.Cancel();
            try { await Task.WhenAll(planner, worker); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested &&
                worker.Status == TaskStatus.RanToCompletion && worker.Result && !planner.IsFaulted)
            {
                // Planned handover: the worker returned only at a safe boundary.
            }
            token.ThrowIfCancellationRequested();
            if (worker.Status == TaskStatus.RanToCompletion && worker.Result)
            {
                lock (_gate) Publish(mode, "Handover");
                _log?.Invoke($"SCHEDULER_HANDOVER Mode={mode}; Reason=PrimaryRequested");
            }
        }
        finally
        {
            // Never advertise "Stopped" until both loops have drained. A lost share
            // leaves the last heartbeat stale; a contender must not overwrite it.
            try { lock (_gate) { if (token.IsCancellationRequested) Publish(mode, "Stopped"); } } catch { }
            _lease = null;
        }
    }

    private async Task PlannerLoopAsync(string mode, TimeSpan delay, CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(delay, token);
            PlanAndPublish(mode);
        }
    }

    private void PlanAndPublish(string mode)
    {
        var jobs = ReadJobs();
        lock (_gate)
        {
            _lease!.Verify();
            _primaryLease?.Verify();
            var previous = _jobs.Count;
            _jobs = jobs;
            DurableSchedulerPlanner.Plan(_state, jobs, _utcNow(), _log);
            DurableSchedulerPlanner.ArchiveHistory(_root, _state, _utcNow(), VerifyOwner);
            Persist();
            Publish(mode, "Active");
            if (!_hasPublished || previous != jobs.Count) _log?.Invoke($"JOBS_LOADED Count={jobs.Count}; Enabled={jobs.Count(j => j.IsEnabled)}");
            _hasPublished = true;
        }
    }

    private async Task<bool> WorkerLoopAsync(bool primary, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!primary)
            {
                using var probe = SchedulerShareLease.TryAcquirePrimary(_root);
                if (probe is null) return true;
                probe.Verify();
            }
            SchedulerRunRecord? pending;
            lock (_gate)
            {
                var now = _utcNow();
                pending = _state.Runs.Values.Where(r => r.State == "Queued" && (r.NotBeforeUtc is null || r.NotBeforeUtc <= now))
                    .OrderBy(r => r.ScheduledUtc).ThenBy(r => r.Key, StringComparer.Ordinal).FirstOrDefault();
            }
            if (pending is null) { await Task.Delay(500, token); continue; }
            // Re-read definitions before claim: deleted, disabled or changed schedules are never executed from a stale queue.
            var job = ReadJobs().FirstOrDefault(j => DurableSchedulerPlanner.JobKey(j.Id) == DurableSchedulerPlanner.JobKey(pending.JobId));
            if (job is null || !job.IsEnabled || DurableSchedulerPlanner.Signature(job) != pending.Signature)
            {
                Finish(pending, "Cancelled", "Job removed, disabled or schedule changed before execution.", 0);
                continue;
            }
            if (job.Deliveries is null || job.Deliveries.Any(d => d is null) || !job.Deliveries.Any(d => d.IsEnabled))
            {
                Finish(pending, "Failed", "No enabled delivery configured.", 0);
                continue;
            }
            // Check external dependencies before claiming the run. A failed
            // preflight cannot have delivered anything, so deferral is safe.
            // Never use this path to replay a run which has already started.
            if (_verifyJobReady is not null)
            {
                var readinessError = await _verifyJobReady(job, token);
                token.ThrowIfCancellationRequested();
                if (readinessError is not null)
                {
                    Defer(pending, readinessError);
                    continue;
                }

                // Settings may have changed during the asynchronous probe.
                job = ReadJobs().FirstOrDefault(j => DurableSchedulerPlanner.JobKey(j.Id) == DurableSchedulerPlanner.JobKey(pending.JobId));
                if (job is null || !job.IsEnabled || DurableSchedulerPlanner.Signature(job) != pending.Signature)
                {
                    Finish(pending, "Cancelled", "Job removed, disabled or schedule changed before execution.", 0);
                    continue;
                }
                if (job.Deliveries is null || job.Deliveries.Any(d => d is null) || !job.Deliveries.Any(d => d.IsEnabled))
                {
                    Finish(pending, "Failed", "No enabled delivery configured.", 0);
                    continue;
                }
            }

            using var jobLock = SchedulerShareLease.TryAcquireJob(_root, job.Id);
            if (jobLock is null)
            {
                Defer(pending, "Another instance is executing this job.");
                continue;
            }
            jobLock.Verify();
            try { _verifyOutputs(job); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                Defer(pending, ex.Message);
                continue;
            }
            token.ThrowIfCancellationRequested();
            jobLock.Verify();
            // Check again after potentially long preflight; serialize the
            // final claim against the service's acquisition of its priority gate.
            using (var claimGate = primary ? null : SchedulerShareLease.TryAcquirePrimary(_root))
            {
                if (!primary && claimGate is null) return true;
                claimGate?.Verify();
                lock (_gate)
                {
                    _lease!.Verify();
                    _primaryLease?.Verify();
                    pending.State = "Running";
                    pending.StartedUtc = _utcNow();
                    pending.Error = null;
                    // Commit the claim BEFORE calling any report/delivery provider.
                    Persist();
                }
            }
            try
            {
                var result = await _run(job, pending.ScheduledLocal, token);
                Finish(pending, result.Success ? "Success" : "Failed", result.Error, result.Destinations.Count);
            }
            catch (OperationCanceledException)
            {
                Finish(pending, "Uncertain", "Cancelled after start; delivery may have happened.", 0);
                throw;
            }
            catch (Exception ex)
            {
                // An exception after start can be from a delivery provider. Never blindly retry.
                Finish(pending, "Uncertain", ex.Message, 0);
            }
        }
    }

    private void Defer(SchedulerRunRecord run, string error)
    {
        lock (_gate)
        {
            _lease!.Verify();
            run.NotBeforeUtc = _utcNow().AddMinutes(1);
            run.Error = error;
            Persist();
        }
        _log?.Invoke($"JOB_DEFERRED Id={run.JobId}; Scheduled={run.ScheduledLocal:O}; Error={error}");
    }

    private void Finish(SchedulerRunRecord run, string state, string? error, int delivered)
    {
        lock (_gate)
        {
            _lease!.Verify();
            run.State = state; run.Error = error; run.Delivered = delivered; run.FinishedUtc = _utcNow();
            Persist();
        }
        _log?.Invoke($"JOB_HISTORY Id={run.JobId}; Scheduled={run.ScheduledLocal:O}; State={state}; Error={error}");
    }

    private void VerifyOwner()
    {
        _lease!.Verify();
        _primaryLease?.Verify();
    }

    private void Persist()
    {
        VerifyOwner();
        SchedulerStateFiles.Write(Path.Combine(_root, SchedulerStateFiles.StateFileName), _state, VerifyOwner);
    }

    private void Publish(string mode, string state)
    {
        _lease!.Verify();
        var runs = _state.Runs.Values.ToArray();
        var status = new SchedulerLiveStatus
        {
            Mode = mode, State = state, Host = Environment.MachineName, ProcessId = Environment.ProcessId,
            Account = Environment.UserDomainName + "\\" + Environment.UserName, HeartbeatUtc = _utcNow(),
            Configured = _jobs.Count, Enabled = _jobs.Count(j => j.IsEnabled),
            Queued = runs.Count(r => r.State == "Queued"), Running = runs.Count(r => r.State == "Running"),
            Uncertain = runs.Count(r => r.State == "Uncertain"), Sql = _sqlStatus?.Invoke()
        };
        var latest = runs.GroupBy(r => DurableSchedulerPlanner.JobKey(r.JobId))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.ScheduledUtc).First());
        foreach (var job in _jobs)
        {
            var key = DurableSchedulerPlanner.JobKey(job.Id);
            _state.Cursors.TryGetValue(key, out var cursor);
            latest.TryGetValue(key, out var last);
            status.Jobs.Add(new SchedulerJobStatus { Id = job.Id, Name = job.Name, Enabled = job.IsEnabled,
                NextLocal = cursor?.NextLocal, TimeZone = cursor?.TimeZone ?? job.TimeZoneId,
                LastState = last?.State, LastScheduledLocal = last?.ScheduledLocal,
                Error = cursor?.Error ?? last?.Error });
        }
        SchedulerStateFiles.Write(Path.Combine(_root, SchedulerStateFiles.StatusFileName), status, VerifyOwner);
    }
}
