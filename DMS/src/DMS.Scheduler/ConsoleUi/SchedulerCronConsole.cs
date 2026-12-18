using DMS.Core.Scheduling;
using DMS.Scheduler.Configuration;
using DMS.Scheduler.Runtime;
using DMS.Scheduler.Service;
using System.Text;

namespace DMS.Scheduler.ConsoleUi;

/// <summary>Operator console; reads shared snapshots without owning the scheduler.</summary>
internal sealed class SchedulerCronConsole(SchedulerSettings settings)
{
    private const int DefaultLimit = 25;
    private string Root => settings.SchedulerRoot;
    private string StatusPath => Path.Combine(Root, SchedulerStateFiles.StatusFileName);
    private string StatePath => Path.Combine(Root, SchedulerStateFiles.StateFileName);

    public static bool IsCommand(string command) => command.Equals("console", StringComparison.OrdinalIgnoreCase)
        || command.Equals("shell", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> EntryAsync(string[] args, SchedulerSettingsRepository repository)
    {
        // Explicit root is session-only. Do not write to the user's settings or use
        // machine-level service configuration as if it were the caller's identity.
        SchedulerSettings config;
        if (args.Length > 0 && args[0].Equals("--data-root", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length < 2 || !Path.IsPathFullyQualified(args[1]))
            {
                Console.Error.WriteLine("Usage: console [--data-root <absolute-path>] [command ...]");
                return 2;
            }
            var root = Path.GetFullPath(args[1]);
            config = new SchedulerSettings { DataRoot = root, EnvironmentName = Path.GetFileName(root.TrimEnd('\\', '/')) };
            args = args.Skip(2).ToArray();
        }
        else config = await repository.LoadAsync();
        config.Normalize();
        var shell = new SchedulerCronConsole(config);
        return args.Length == 0 ? await shell.RunAsync() : await shell.ExecuteSafeAsync(args, false);
    }

    public async Task<int> RunAsync()
    {
        Write("DMS Scheduler / Cron console", ConsoleColor.Green);
        Console.WriteLine($"Environment: {settings.EnvironmentName} | Data root: {settings.DataRoot}");
        Console.WriteLine("Type HELP for commands, EXIT to return. Shared status is not local service control.");
        await ExecuteSafeAsync(["status"], true);
        while (true)
        {
            Console.Write($"DMS/{settings.EnvironmentName}:/ > ");
            var line = Console.ReadLine();
            if (line is null) return 0;
            string[] words;
            try { words = Tokenize(line); }
            catch (FormatException ex) { Write(ex.Message, ConsoleColor.Yellow); continue; }
            if (words.Length == 0) continue;
            if (words.Length == 1 && (words[0].Equals("exit", StringComparison.OrdinalIgnoreCase) || words[0].Equals("quit", StringComparison.OrdinalIgnoreCase))) return 0;
            await ExecuteSafeAsync(words, true);
        }
    }

    internal static string[] Tokenize(string line)
    {
        // Quotes group job names/paths; backslashes remain literal (UNC paths).
        var result = new List<string>();
        var buffer = new StringBuilder();
        bool quoted = false, started = false;
        foreach (var ch in line)
        {
            if (ch == '"') { quoted = !quoted; started = true; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (started) { result.Add(buffer.ToString()); buffer.Clear(); started = false; }
                continue;
            }
            buffer.Append(ch); started = true;
        }
        if (quoted) throw new FormatException("Unclosed quote. Use double quotes around names with spaces.");
        if (started) result.Add(buffer.ToString());
        return result.ToArray();
    }

    private async Task<int> ExecuteSafeAsync(string[] args, bool interactive)
    {
        try { return await ExecuteAsync(args, interactive); }
        catch (Exception ex) { Write($"ERROR: {ex.Message}", ConsoleColor.Red); return 1; }
    }

    private async Task<int> ExecuteAsync(string[] args, bool interactive)
    {
        if (args.Length == 0) return 0;
        var command = args[0].ToLowerInvariant();
        switch (command)
        {
            case "help": case "?": Require(args, 1, "help"); Help(); return 0;
            case "version":
                Require(args, 1, "version");
                Console.WriteLine($"DMS Scheduler Cron console v1 | {typeof(SchedulerCronConsole).Assembly.GetName().Version} | {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}"); return 0;
            case "diag":
                if (args.Length == 2 && args[1].Equals("selftest", StringComparison.OrdinalIgnoreCase))
                    return SchedulerReportDiagnostics.SelfTest();
                Require(args, 1, "diag [selftest]");
                return await SchedulerReportDiagnostics.RunAsync(settings);
            case "probe":
                if (args.Length < 2 || args.Length > 3)
                    throw new ArgumentException("Usage: PROBE <id-or-name> [\"yyyy-MM-dd HH:mm\"]");
                return await SchedulerReportDiagnostics.ProbeAsync(settings, Find(await JobsAsync(), args[1]), args.Length == 3 ? args[2] : null);
            case "status": case "heartbeat":
                Require(args, 1, "status"); return Status();
            case "jobs": case "list":
                Require(args, 1, "jobs");
                foreach (var j in await JobsAsync())
                {
                    Write($"{(j.IsEnabled ? "ON " : "OFF")} | {j.Name} | ID={j.Id} | {j.CronExpression} | {j.TimeZoneId}", j.IsEnabled ? ConsoleColor.Green : ConsoleColor.DarkGray);
                }
                return 0;
            case "job": case "info":
                Require(args, 2, "job <id-or-name>"); await DetailAsync(args[1]); return 0;
            case "next":
                Require(args, 1, "next"); await NextAsync(); return 0;
            case "queue": case "missed":
                Require(args, 1, command);
                var runs = ReadState().Runs.Values;
                PrintRuns(command == "queue" ? runs.Where(r => r.State is "Queued" or "Running").OrderBy(r => r.ScheduledUtc) :
                    runs.Where(r => r.State == "Uncertain" || (r.State == "Queued" && r.ScheduledUtc < DurableSchedulerPlanner.Minute(DateTime.UtcNow))).OrderBy(r => r.ScheduledUtc));
                return 0;
            case "history":
                var count = Limit(args, DefaultLimit, 200);
                PrintRuns(History().OrderByDescending(r => r.ScheduledUtc).Take(count)); return 0;
            case "log":
                var lines = Limit(args, 40, 1000);
                using (var stream = new FileStream(settings.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    var tail = new Queue<string>();
                    while (reader.ReadLine() is { } line) { tail.Enqueue(line); if (tail.Count > lines) tail.Dequeue(); }
                    foreach (var line in tail) Console.WriteLine(line);
                }
                return 0;
            case "settings":
                Require(args, 1, "settings");
                Console.WriteLine($"Environment={settings.EnvironmentName}\nDataRoot={settings.DataRoot}\nServiceName={settings.ServiceName}\nPollingSeconds={settings.PollingSeconds} (local configuration)\nStatus={StatusPath}"); return 0;
            case "delivery":
                Require(args, 1, "delivery");
                foreach (var job in await JobsAsync())
                    foreach (var delivery in job.Deliveries ?? [])
                        Console.WriteLine($"{job.Name} | {delivery.Type} | {(delivery.IsEnabled ? "ON" : "OFF")} | {(delivery.Type.Equals("ServerFolder", StringComparison.OrdinalIgnoreCase) ? SchedulerPathChecks.ResolveTarget(settings, delivery.TargetPath) : "Configured target (details hidden)")}");
                return 0;
            case "paths": case "check":
                Require(args, 1, command); return await CheckAsync(command == "check");
            case "exec": case "run":
                if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--yes")) throw new ArgumentException("Usage: exec <id-or-name> [--yes]");
                var selected = Find(await JobsAsync(), args[1]);
                if (!Confirm(interactive, args.Length == 3, $"Execute '{selected.Name}' locally in {settings.EnvironmentName}? This may deliver real reports{(selected.IsEnabled ? "" : " (job is disabled)")}.")) return 3;
                var runtime = SchedulerRuntimeFactory.Create(settings);
                var result = await SchedulerManualRun.RunAsync(settings, runtime, selected);
                Write(result.Success ? "JOB_OK" : $"JOB_FAIL: {result.Error}", result.Success ? ConsoleColor.Green : ConsoleColor.Red);
                foreach (var destination in result.Destinations) Console.WriteLine(destination);
                return result.Success ? 0 : 5;
            case "service": return await ServiceAsync(args, interactive);
            default: throw new ArgumentException("Unknown command. Type HELP.");
        }
    }

    private static void Help()
    {
        Console.WriteLine("HELP / VERSION        Commands and runtime version\nSTATUS / HEARTBEAT    Shared scheduler snapshot and freshness\nLIST / JOBS           Configured jobs, IDs, cron and timezone\nINFO / JOB <id>       Job detail\nNEXT                  Next planned occurrence per enabled job\nQUEUE                 Waiting and running automatic jobs\nMISSED                Overdue queued and uncertain runs\nHISTORY [n]           Latest runs (including manual and archived)\nLOG [n]               Last shared log lines\nSETTINGS              Local settings (no secrets)\nDELIVERY              Configured delivery types and folders\nPATHS / CHECK         Read-only checks under your account\nDIAG [SELFTEST]       SQL / XLSX diagnostics; no delivery\nPROBE <id> [time]     Generate only, no delivery; time yyyy-MM-dd HH:mm\nEXEC <id> [--yes]     Run locally with existing job lock and history\nSERVICE STATUS        Local Windows service only\nSERVICE START|STOP|RESTART [--yes]  Local service control, requires permissions\nEXIT                  Leave interactive console");
        Console.WriteLine("Quote names containing spaces. One-shot: DMS.Scheduler.exe console status");
    }

    private int Status()
    {
        SchedulerLiveStatus s;
        try { s = SchedulerStateFiles.Read<SchedulerLiveStatus>(StatusPath); }
        catch (FileNotFoundException) { Write("HEARTBEAT_MISSING: start the new scheduler or check the selected environment.", ConsoleColor.Yellow); return 4; }
        if (s.Version != 1) throw new InvalidDataException("Unsupported scheduler status version.");
        var age = DateTime.UtcNow - s.HeartbeatUtc.ToUniversalTime();
        bool fresh = age.TotalSeconds is >= -60 and <= 90;
        var label = !fresh ? "STALE / NOT CONFIRMED" : s.State != "Active" ? s.State.ToUpperInvariant() : s.Mode == "SERVICE" ? "SERVICE ACTIVE" : "USER MODE ONLY";
        Write(label, fresh && s.State == "Active" && s.Mode == "SERVICE" ? ConsoleColor.Green : ConsoleColor.Yellow);
        Console.WriteLine($"Mode={s.Mode} | Host={s.Host} | PID={s.ProcessId} | Account={s.Account}\nHeartbeat={s.HeartbeatUtc.ToUniversalTime():O} | AgeSeconds={age.TotalSeconds:F0}\nJobs={s.Enabled}/{s.Configured} enabled | Queued={s.Queued} | Running={s.Running} | Uncertain={s.Uncertain}");
        if (s.Sql is null) Console.WriteLine("SQL last check: not available");
        else
        {
            Console.WriteLine($"SQL last check: {(s.Sql.Ready ? "OK" : "FAILED")} | CheckedUtc={s.Sql.CheckedUtc:O}");
            if (!string.IsNullOrWhiteSpace(s.Sql.Error)) Write(s.Sql.Error, ConsoleColor.Yellow);
        }
        if (!string.IsNullOrWhiteSpace(s.Error)) Write(s.Error, ConsoleColor.Yellow);
        return fresh && s.State == "Active" ? 0 : 4;
    }

    private DurableSchedulerState ReadState()
    {
        var state = SchedulerStateFiles.Read<DurableSchedulerState>(StatePath);
        if (state.Version != 1 || state.Runs is null || state.Cursors is null) throw new InvalidDataException("Invalid or unsupported scheduler state.");
        return state;
    }

    private async Task<List<ScheduledJobDefinition>> JobsAsync()
    {
        // Read-only, fail on missing file rather than reporting zero jobs.
        var file = SchedulerStateFiles.Read<ScheduledJobFile>(settings.JobsPath);
        DurableSchedulerPlanner.ValidateJobs(file.Jobs);
        return await Task.FromResult(file.Jobs);
    }

    private static ScheduledJobDefinition Find(List<ScheduledJobDefinition> jobs, string id)
    {
        var exact = jobs.FirstOrDefault(j => j.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var names = jobs.Where(j => j.Name.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
        return names.Length == 1 ? names[0] : throw new ArgumentException(names.Length == 0 ? "Job not found." : "Ambiguous name. Use job ID.");
    }

    private async Task DetailAsync(string id)
    {
        var job = Find(await JobsAsync(), id);
        Console.WriteLine($"ID={job.Id}\nName={job.Name}\nEnabled={job.IsEnabled}\nTemplateId={job.TemplateId}\nCron={job.CronExpression}\nTimezone={job.TimeZoneId}\nEnabled deliveries={job.Deliveries?.Count(d => d.IsEnabled) ?? 0}");
        PrintNext(job);
    }

    private async Task NextAsync()
    {
        Console.WriteLine("Calculated from current jobs.json; not proof that the service is active.");
        foreach (var job in await JobsAsync()) PrintNext(job);
    }

    private static void PrintNext(ScheduledJobDefinition job)
    {
        if (!job.IsEnabled) { Console.WriteLine($"{job.Name} | DISABLED"); return; }
        try
        {
            var zone = SchedulerTimeZone.Resolve(job.TimeZoneId);
            var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
            var cron = CronSchedule.Parse(job.CronExpression);
            var next = cron.GetNextOccurrence(now);
            while (next.HasValue && zone.IsInvalidTime(next.Value)) next = cron.GetNextOccurrence(next.Value);
            Console.WriteLine($"{job.Name} | {next:yyyy-MM-dd HH:mm} ({zone.Id})");
        }
        catch (Exception ex) { Write($"{job.Name} | INVALID: {ex.Message}", ConsoleColor.Yellow); }
    }

    private IEnumerable<SchedulerRunRecord> History()
    {
        var all = new Dictionary<string, SchedulerRunRecord>(StringComparer.Ordinal);
        try { foreach (var r in ReadState().Runs.Values) all[r.Key] = r; }
        catch (FileNotFoundException) { Write("Automatic state not yet available; checking history folders.", ConsoleColor.Yellow); }
        var directory = Path.Combine(Root, "SchedulerHistory");
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                try { foreach (var r in SchedulerStateFiles.Read<Dictionary<string, SchedulerRunRecord>>(file).Values) all.TryAdd(r.Key, r); }
                catch (Exception ex) { Write($"HISTORY_READ_WARNING {Path.GetFileName(file)}: {ex.Message}", ConsoleColor.Yellow); }
            }
            var manual = Path.Combine(directory, "Manual");
            if (Directory.Exists(manual))
                foreach (var file in Directory.EnumerateFiles(manual, "*.json"))
                {
                    try { var r = SchedulerStateFiles.Read<SchedulerRunRecord>(file); all.TryAdd(r.Key, r); }
                    catch (Exception ex) { Write($"HISTORY_READ_WARNING {Path.GetFileName(file)}: {ex.Message}", ConsoleColor.Yellow); }
                }
        }
        return all.Values;
    }

    private static void PrintRuns(IEnumerable<SchedulerRunRecord> records)
    {
        int count = 0;
        foreach (var r in records)
        {
            count++;
            var color = r.State switch { "Success" => ConsoleColor.Green, "Failed" => ConsoleColor.Red, "Uncertain" => ConsoleColor.Yellow, "Running" => ConsoleColor.Cyan, _ => ConsoleColor.Gray };
            Write($"{r.ScheduledLocal:yyyy-MM-dd HH:mm} | {r.State,-10} | {r.JobName} | Delivered={r.Delivered} | {r.Error}", color);
        }
        Console.WriteLine($"Records: {count}");
    }

    private async Task<int> CheckAsync(bool comprehensive)
    {
        Console.WriteLine("Read-only diagnostics under the current user, not the service account. No write probe or report execution.");
        int failures = 0;
        void Probe(string label, Action action)
        {
            try { action(); Write($"OK {label}", ConsoleColor.Green); }
            catch (Exception ex) { failures++; Write($"FAIL {label}: {ex.Message}", ConsoleColor.Red); }
        }
        void FileProbe(string path) { using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        void DirProbe(string path) { if (!Path.IsPathFullyQualified(path)) throw new IOException("Path is not absolute."); using var e = Directory.EnumerateFileSystemEntries(path).GetEnumerator(); e.MoveNext(); }
        Probe("DataRoot " + settings.DataRoot, () => DirProbe(settings.DataRoot));
        foreach (var path in new[] { settings.JobsPath, settings.TemplatesPath, settings.MesDatabaseSettingsPath }) Probe(path, () => FileProbe(path));
        Probe("Default output " + settings.OutputPath, () => DirProbe(settings.OutputPath));
        List<ScheduledJobDefinition> jobs;
        try { jobs = await JobsAsync(); }
        catch (Exception ex) { Write($"FAIL jobs.json: {ex.Message}", ConsoleColor.Red); return 1; }
        foreach (var job in jobs.Where(j => j.IsEnabled))
        {
            if (job.Deliveries is null || !job.Deliveries.Any(d => d.IsEnabled)) { failures++; Write($"FAIL {job.Name}: no enabled delivery", ConsoleColor.Red); continue; }
            foreach (var d in job.Deliveries.Where(d => d.IsEnabled && d.Type.Equals("ServerFolder", StringComparison.OrdinalIgnoreCase)))
                Probe(job.Name + " output", () => DirProbe(SchedulerPathChecks.ResolveTarget(settings, d.TargetPath)));
            if (comprehensive) Probe(job.Name + " schedule", () => { CronSchedule.Parse(job.CronExpression); SchedulerTimeZone.Resolve(job.TimeZoneId); });
        }
        if (comprehensive && Status() != 0) failures++;
        Console.WriteLine($"Diagnostic failures: {failures}. SQL, SMTP, SharePoint and write permissions are not tested.");
        return failures == 0 ? 0 : 1;
    }

    private async Task<int> ServiceAsync(string[] args, bool interactive)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows service commands require Windows.");
        if (args.Length is < 2 or > 3 || (args.Length == 3 && args[2] != "--yes")) throw new ArgumentException("Usage: service status|start|stop|restart [--yes]");
        var action = args[1].ToLowerInvariant();
        var controller = new SchedulerServiceController(settings);
        Console.WriteLine($"LOCAL SERVICE ONLY: {Environment.MachineName} / {settings.ServiceName}");
        if (action == "status") { var status = controller.TryGetStatus(); Console.WriteLine(status?.ToString() ?? "Not available (not installed or inaccessible)."); return status.HasValue ? 0 : 4; }
        if (action is not ("start" or "stop" or "restart")) throw new ArgumentException("Unknown service action.");
        if (!Confirm(interactive, args.Length == 3, $"{action} local Windows service {settings.ServiceName}?")) return 3;
        if (action is "stop" or "restart") await controller.StopAsync();
        if (action is "start" or "restart") await controller.StartAsync();
        Console.WriteLine($"Local SCM status: {controller.TryGetStatus()}. Use STATUS to check shared heartbeat."); return 0;
    }

    private static bool Confirm(bool interactive, bool yes, string message)
    {
        if (yes) return true;
        if (!interactive || Console.IsInputRedirected) { Console.WriteLine(message + " Add --yes to confirm."); return false; }
        Console.Write(message + " [y/N] "); return string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
    }
    private static void Require(string[] args, int count, string usage) { if (args.Length != count) throw new ArgumentException("Usage: " + usage); }
    private static int Limit(string[] args, int fallback, int max)
    {
        if (args.Length == 1) return fallback;
        if (args.Length == 2 && int.TryParse(args[1], out int n) && n >= 1 && n <= max) return n;
        throw new ArgumentException($"Usage: {args[0]} [1..{max}]");
    }
    private static void Write(string text, ConsoleColor color)
    {
        if (Console.IsOutputRedirected) { Console.WriteLine(text); return; }
        var previous = Console.ForegroundColor;
        try { Console.ForegroundColor = color; Console.WriteLine(text); }
        finally { Console.ForegroundColor = previous; }
    }
}
