using DMS.Scheduler.ConsoleUi;
using DMS.Scheduler.Configuration;
using DMS.Scheduler.Runtime;

namespace DMS.Scheduler.CommandLine;

public static class SchedulerCli
{
    public static async Task<int> ExecuteAsync(
        string[] args,
        SchedulerSettingsRepository settingsRepository)
    {
        if (args.Length == 0)
            return -1;

        var settings = await settingsRepository.LoadAsync();
        var command = args[0].Trim().ToLowerInvariant();

        if (command == "background")
        {
            SchedulerProcessManager.LaunchDetachedBackground();
            return 0;
        }

        if (command == "run")
        {
            var processManager = new SchedulerProcessManager();
            using var localRun = processManager.TryAcquireLocalRun();
            if (localRun is null || processManager.IsRunning())
            {
                Console.WriteLine("Local scheduler already running.");
                return 0;
            }
            using var signal = SchedulerProcessManager.CreateCurrentStopSignal();
            processManager.RegisterCurrentProcess();

            try
            {
                return await RunLoopAsync(
                    settings,
                    args.Skip(1).Any(
                        x => string.Equals(
                            x,
                            "--background",
                            StringComparison.OrdinalIgnoreCase)), signal);
            }
            finally
            {
                processManager.UnregisterCurrentProcess();
            }
        }

        if (command == "scheduler" && args.Length >= 2)
        {
            var action = args[1].Trim().ToLowerInvariant();
            var manager = new SchedulerProcessManager();

            switch (action)
            {
                case "start":
                    manager.StartBackground();
                    Console.WriteLine("Local scheduler watcher started; server retains priority.");
                    return 0;
                case "stop":
                    manager.Stop();
                    Console.WriteLine("Scheduler stopped.");
                    return 0;
                case "restart":
                    manager.Restart();
                    Console.WriteLine("Local scheduler watcher restarted; server retains priority.");
                    return 0;
                case "status":
                    Console.WriteLine(
                        manager.IsRunning()
                            ? $"Local watcher running (PID {manager.GetRunningProcessId()})"
                            : "Local watcher stopped");
                    return await SchedulerCronConsole.EntryAsync(["status"], settingsRepository);
                case "autostart-on":
                    manager.EnableAutostart();
                    Console.WriteLine("Autostart enabled.");
                    return 0;
                case "autostart-off":
                    manager.DisableAutostart();
                    Console.WriteLine("Autostart disabled.");
                    return 0;
            }
        }

        if (command == "jobs")
        {
            var runtime = SchedulerRuntimeFactory.Create(settings);
            var file = await runtime.JobRepository.LoadAsync();

            foreach (var job in file.Jobs)
            {
                Console.WriteLine(
                    $"{(job.IsEnabled ? "[ON] " : "[OFF]")} " +
                    $"{job.Id} | {job.Name} | {job.CronExpression}");
            }

            return 0;
        }

        if (command == "job" &&
            args.Length >= 3 &&
            string.Equals(
                args[1],
                "run",
                StringComparison.OrdinalIgnoreCase))
        {
            // JOB10 supplies its own data root; do not silently use a different user profile.
            if (args.Length != 3)
            {
                if (args.Length != 5 || !string.Equals(args[3], "--data-root", StringComparison.OrdinalIgnoreCase)
                    || !Path.IsPathFullyQualified(args[4]))
                {
                    Console.Error.WriteLine("Usage: job run <id> [--data-root <absolute-path>]");
                    return 2;
                }
                settings.DataRoot = Path.GetFullPath(args[4]);
                settings.EnvironmentName = Path.GetFileName(settings.DataRoot.TrimEnd('\\', '/'));
                settings.Normalize();
            }
            var runtime = SchedulerRuntimeFactory.Create(settings);
            var file = await runtime.JobRepository.LoadAsync();
            var token = args[2];

            var job = file.Jobs.FirstOrDefault(
                x =>
                    string.Equals(
                        x.Id,
                        token,
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        x.Name,
                        token,
                        StringComparison.OrdinalIgnoreCase));

            if (job is null)
            {
                Console.Error.WriteLine($"Job '{token}' was not found.");
                return 4;
            }

            var result = await SchedulerManualRun.RunAsync(settings, runtime, job);

            if (!result.Success)
            {
                Console.Error.WriteLine(result.Error);
                return 5;
            }

            foreach (var destination in result.Destinations)
                Console.WriteLine(destination);

            return 0;
        }

        Console.Error.WriteLine("Unknown command.");
        return 2;
    }

    private static async Task<int> RunLoopAsync(
        SchedulerSettings settings,
        bool background, EventWaitHandle stopSignal)
    {
        // SCHEDULER_STORAGE_FALLBACK_V101: foreground/background share recovery.
        using var cts = new CancellationTokenSource();
        var registration = ThreadPool.RegisterWaitForSingleObject(stopSignal, (_, _) =>
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }, null, Timeout.Infinite, executeOnlyOnce: true);

        ConsoleCancelEventHandler? handler = null;

        if (!background)
        {
            handler = (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            Console.CancelKeyPress += handler;
        }

        try
        {
            await SchedulerStorageRecovery.RunAsync(
                settings, background ? "USER_BACKGROUND" : "USER_FOREGROUND", cts.Token);
        }
        catch (OperationCanceledException)
            when (cts.IsCancellationRequested)
        {
        }
        finally
        {
            registration.Unregister(null);
            if (handler is not null)
                Console.CancelKeyPress -= handler;
        }

        return 0;
    }
}
