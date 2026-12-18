using DMS.Core.Transactions;

namespace DMS.Core.Scheduling;

public static class ScheduledJobsTransactionDefinitions
{
    public static IReadOnlyList<TransactionDefinition> AddMissing(
        IEnumerable<TransactionDefinition> source, bool monitorDisabled = false)
    {
        var result = source?.ToList() ?? new List<TransactionDefinition>();
        var job = result.FirstOrDefault(item =>
            string.Equals(item.Code, "JOB10", StringComparison.OrdinalIgnoreCase));
        if (job is null)
        {
            job = new TransactionDefinition
            {
                Code = "JOB10",
                Name = "Automatic jobs",
                Module = "System",
                Description = "Schedule automatic MES/SAP reports and deliveries.",
                HandlerKey = "JobScheduler",
                RequiresArticleNumber = false,
                IsActive = true,
                Roles = new List<string> { "DMS_ADMIN", "DMS_TECHNOLOGIE" }
            };
            result.Add(job);
        }

        // An explicitly disabled SCH00 is not a missing transaction.
        // The caller knows the inactive raw configuration; do not re-enable it.
        if (monitorDisabled) return result;

        // Register SCH00 even when JOB10 is already in the deployed JSON.
        // Preserve configured visibility, module, name and roles; correct the
        // handler and parameter contract for a previously manually added SCH00.
        var monitorIndex = result.FindIndex(item =>
            string.Equals(item.Code, "SCH00", StringComparison.OrdinalIgnoreCase));
        var existing = monitorIndex < 0 ? null : result[monitorIndex];
        var monitor = new TransactionDefinition
        {
            Code = "SCH00",
            Name = string.IsNullOrWhiteSpace(existing?.Name) ? "Scheduler monitor" : existing.Name,
            Module = string.IsNullOrWhiteSpace(existing?.Module) ? job.Module : existing.Module,
            Description = string.IsNullOrWhiteSpace(existing?.Description)
                ? "Read-only shared scheduler heartbeat, SQL readiness and job queue."
                : existing.Description,
            HandlerKey = "SchedulerMonitor",
            RequiresArticleNumber = false,
            IsActive = existing?.IsActive ?? true,
            Roles = new List<string>(existing?.Roles ?? job.Roles ?? new List<string> { "DMS_ADMIN", "DMS_TECHNOLOGIE" })
        };
        if (monitorIndex < 0) result.Add(monitor);
        else result[monitorIndex] = monitor;

        return result;
    }
}
