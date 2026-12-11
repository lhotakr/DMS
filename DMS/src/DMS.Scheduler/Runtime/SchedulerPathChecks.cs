using DMS.Core.Scheduling;
using DMS.Scheduler.Configuration;

namespace DMS.Scheduler.Runtime;

internal static class SchedulerPathChecks
{
    public static void VerifyOutputs(SchedulerSettings settings, ScheduledJobDefinition job)
    {
        foreach (var delivery in job.Deliveries.Where(d => d.IsEnabled &&
                     string.Equals(d.Type, "ServerFolder", StringComparison.OrdinalIgnoreCase)))
        {
            var target = ResolveTarget(settings, delivery.TargetPath);
            if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target))
                throw new IOException("ServerFolder delivery requires an absolute path.");
            // Never save this adjustment to jobs.json. It only adapts the known
            // DMS drive alias for the currently configured environment.
            delivery.TargetPath = target;
            ProbeWritableDirectory(target);
        }
    }

    internal static string ResolveTarget(SchedulerSettings settings, string? target)
    {
        var path = Environment.ExpandEnvironmentVariables(target?.Trim() ?? "");
        // The DMS desktop historically writes Z:\SAP\DMS-db\<env> into JOB10.
        // Only rewrite that exact root (not arbitrary mapped drives or another environment).
        var legacy = @"Z:\SAP\DMS-db\" + settings.EnvironmentName;
        if (!settings.DataRoot.StartsWith(@"\\", StringComparison.Ordinal)) return path;
        if (string.Equals(path.TrimEnd('\\', '/'), legacy, StringComparison.OrdinalIgnoreCase)) return settings.DataRoot;
        if (path.StartsWith(legacy + "\\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(legacy + "/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = path[(legacy.Length + 1)..];
            if (relative.Split('\\', '/').Any(part => part is ".." or ".") || Path.IsPathRooted(relative))
                throw new IOException("Unsafe relative segment in legacy DMS output path.");
            return Path.Combine(settings.DataRoot, relative);
        }
        return path;
    }

    private static void ProbeWritableDirectory(string path)
    {
        Directory.CreateDirectory(path);
        var probe = Path.Combine(path, ".dms-scheduler-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.WriteByte(1);
            stream.Flush(flushToDisk: true);
        }
        File.Delete(probe);
    }
}
