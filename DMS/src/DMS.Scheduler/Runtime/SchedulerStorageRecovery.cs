using DMS.Core.Scheduling;
using DMS.Scheduler.Configuration;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DMS.Scheduler.Runtime;

/// <summary>Pause on storage failure; reload the durable queue only after the share recovers.</summary>
public static class SchedulerStorageRecovery
{
    public static void VerifyRequiredFiles(SchedulerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Directory.Exists(settings.DataRoot))
            throw new IOException($"DMS data root is unavailable: {settings.DataRoot}. Configure UNC access for the service account.");
        foreach (var (label, path) in new[]
        {
            ("MESSET", settings.MesDatabaseSettingsPath), ("JOBS", settings.JobsPath), ("TEMPLATES", settings.TemplatesPath)
        })
        {
            try { using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException ex) { throw new IOException($"Required scheduler source {label} is not accessible: {path}. {ex.Message}", ex); }
        }
    }

    public static async Task RunAsync(SchedulerSettings settings, string mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        var logger = new SchedulerTextLogger(settings.LogPath, settings.LocalFallbackLogPath);
        logger.Write($"SCHEDULER_START Mode={mode}; Environment={settings.EnvironmentName}; DataRoot={settings.DataRoot}; FallbackLog={settings.LocalFallbackLogPath}");
        var unavailable = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var runtime = SchedulerRuntimeFactory.Create(settings, logger);
                    if (unavailable)
                    {
                        logger.Write($"STORAGE_RESTORED DataRoot={settings.DataRoot}; Mode={mode}");
                        unavailable = false;
                    }
                    // A read-only probe under the actual Windows service identity
                    // also runs when the existing PC scheduler owns the queue.
                    // SQL unavailability is not a storage failure and never
                    // prevents planning; individual jobs defer before a claim.
                    if (string.Equals(mode, "SERVICE", StringComparison.OrdinalIgnoreCase))
                        _ = await runtime.SqlReadiness.CheckAsync(cancellationToken);
                    // The durable engine emits ACTIVE only once the shared owner lock has been acquired.
                    await runtime.Engine.RunLoopAsync(mode, TimeSpan.FromSeconds(settings.PollingSeconds), cancellationToken);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (IsStorageFailure(ex))
                {
                    if (!unavailable)
                    {
                        logger.Write($"STORAGE_UNAVAILABLE Mode={mode}; DataRoot={settings.DataRoot}; ErrorType={ex.GetType().Name}; Error={ex.Message}");
                        logger.Write("SCHEDULER_PAUSED Reason=StorageUnavailable; Durable queue will resume on recovery.");
                        unavailable = true;
                    }
                    PublishInactive(settings, mode, "Paused", ex.Message);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.PollingSeconds, 10, 30)), cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.Write($"SCHEDULER_FATAL Mode={mode}; ErrorType={ex.GetType().Name}; Error={ex}");
            PublishInactive(settings, mode, "Failed", ex.Message);
            throw;
        }
        finally { logger.Write($"SCHEDULER_STOP Mode={mode}"); }
    }

    private static void PublishInactive(SchedulerSettings settings, string mode, string state, string error)
    {
        // If only inputs failed but the share is writable, show why in JOB10.
        // Never overwrite another instance's live status.
        try
        {
            var primary = string.Equals(mode, "SERVICE", StringComparison.OrdinalIgnoreCase);
            using var gate = primary ? null : SchedulerShareLease.TryAcquirePrimary(settings.SchedulerRoot);
            if (!primary && gate is null) return;
            using var lease = SchedulerShareLease.TryAcquire(settings.SchedulerRoot);
            if (lease is null) return;
            lease.Verify();
            var path = Path.Combine(settings.SchedulerRoot, SchedulerStateFiles.StatusFileName);
            SchedulerLiveStatus status;
            try { status = SchedulerStateFiles.Read<SchedulerLiveStatus>(path); }
            catch { status = new SchedulerLiveStatus(); }
            status.Mode = mode; status.State = state; status.Error = error; status.Host = Environment.MachineName;
            status.ProcessId = Environment.ProcessId; status.Account = Environment.UserDomainName + "\\" + Environment.UserName;
            status.HeartbeatUtc = DateTime.UtcNow;
            status.Sql = null;
            SchedulerStateFiles.Write(path, status, () => { gate?.Verify(); lease.Verify(); });
        }
        catch { /* Share unavailable; last heartbeat becomes stale. */ }
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException || ex is InvalidDataException;
}
