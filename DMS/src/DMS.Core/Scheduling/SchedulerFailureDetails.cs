using System;
using System.Collections.Generic;
using System.Linq;

namespace DMS.Core.Scheduling;

/// <summary>Keep the exception chain visible even when reflection wraps the cause.</summary>
public static class SchedulerFailureDetails
{
    private static IEnumerable<Exception> Chain(Exception error)
    {
        var pending = new Queue<Exception>();
        pending.Enqueue(error);
        var seen = new HashSet<Exception>();
        while (pending.Count > 0 && seen.Count < 16)
        {
            var current = pending.Dequeue();
            if (!seen.Add(current)) continue;
            yield return current;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions) pending.Enqueue(inner);
            }
            else if (current.InnerException is { } inner) pending.Enqueue(inner);
        }
    }

    private static string SingleLine(string? value, int limit)
    {
        var text = (value ?? "").Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= limit ? text : text[..limit] + "...";
    }

    public static string Summary(Exception error) => string.Join(" -> ",
        Chain(error).Select(e => $"{e.GetType().Name}: {SingleLine(e.Message, 700)}"));

    // No exception.Data, connection strings or configuration dumps. Keep stack frames
    // separate from the concise JOB10 error. Existing log ACLs still apply.
    public static string Stack(Exception error) => string.Join(" | ", Chain(error)
        .Select(e => $"{e.GetType().FullName} HResult=0x{e.HResult:X8} Stack={SingleLine(e.StackTrace, 3500)}"));
}
