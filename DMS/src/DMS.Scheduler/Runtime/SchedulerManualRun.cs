using DMS.Core.Scheduling;
using DMS.Scheduler.Configuration;

namespace DMS.Scheduler.Runtime;

internal static class SchedulerManualRun
{
    public static async Task<ScheduledJobRunResult> RunAsync(SchedulerSettings settings,
        SchedulerRuntime runtime, ScheduledJobDefinition job, CancellationToken token = default)
    {
        var now = DateTime.UtcNow;
        using var jobLock = SchedulerShareLease.TryAcquireJob(settings.SchedulerRoot, job.Id);
        if (jobLock is null)
            return ScheduledJobRunResult.Fail(job.Id, now, DateTime.UtcNow, "Job already running in another scheduler instance.");
        jobLock.Verify();
        // Manual execution is deliberate and has a different identity from a cron occurrence.
        // Never allow it to overlap the same job; do not mark the planned occurrence as completed.
        var historyRoot = Path.Combine(settings.SchedulerRoot, "SchedulerHistory", "Manual");
        Directory.CreateDirectory(historyRoot);
        var key = Guid.NewGuid().ToString("N");
        var historyPath = Path.Combine(historyRoot, key + ".json");
        var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(now, SchedulerTimeZone.Resolve(job.TimeZoneId)), DateTimeKind.Unspecified);
        var record = new SchedulerRunRecord { Key = key, JobId = job.Id, JobName = job.Name,
            ScheduledUtc = now, ScheduledLocal = local, StartedUtc = now, State = "Running" };
        SchedulerStateFiles.Write(historyPath, record, jobLock.Verify);
        try
        {
            if (job.Deliveries is null || !job.Deliveries.Any(d => d.IsEnabled))
                throw new InvalidOperationException("No enabled delivery configured.");
            SchedulerPathChecks.VerifyOutputs(settings, job);
            jobLock.Verify();
            runtime.Logger.Write($"JOB_MANUAL_START Id={job.Id}; Run={key}");
            var result = await runtime.Runner.RunAsync(job, local, token);
            record.State = result.Success ? "Success" : "Failed";
            record.Error = result.Error; record.Delivered = result.Destinations.Count;
            return result;
        }
        catch (OperationCanceledException) { record.State = "Uncertain"; record.Error = "Manual job cancelled."; throw; }
        catch (Exception ex) { record.State = "Failed"; record.Error = ex.Message; return ScheduledJobRunResult.Fail(job.Id, now, DateTime.UtcNow, ex.Message); }
        finally
        {
            record.FinishedUtc = DateTime.UtcNow;
            jobLock.Verify();
            SchedulerStateFiles.Write(historyPath, record, jobLock.Verify);
            runtime.Logger.Write($"JOB_MANUAL_HISTORY Id={job.Id}; Run={key}; State={record.State}");
        }
    }
}
