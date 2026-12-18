using DMS.Scheduler.Configuration;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace DMS.Scheduler.Runtime;

/// <summary>
/// Controls the scheduler as a normal per-user process.
/// No Windows Service and no administrator rights are required.
/// </summary>
public sealed class SchedulerProcessManager
{
    private const string RunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Run";

    private const string RunValueName =
        "DMS.Scheduler";

    private readonly string _pidFile;

    public SchedulerProcessManager()
    {
        var runtimeDirectory =
            SchedulerSettingsRepository.GetRuntimeDirectory();

        Directory.CreateDirectory(
            runtimeDirectory);

        _pidFile =
            Path.Combine(
                runtimeDirectory,
                "scheduler.pid");
    }

    public bool IsRunning()
    {
        using var process = TryGetRunningProcess();
        return process is not null;
    }

    public int? GetRunningProcessId()
    {
        using var process =
            TryGetRunningProcess();

        return process?.Id;
    }

    public void StartBackground()
    {
        if (IsRunning())
            return;

        var executable =
            GetSchedulerExecutable();

        var psi =
            new ProcessStartInfo
            {
                FileName =
                    executable,
                Arguments =
                    "run --background",
                UseShellExecute =
                    false,
                CreateNoWindow =
                    true,
                WorkingDirectory =
                    AppContext.BaseDirectory
            };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start DMS Scheduler.");

        // Only the child which owns the local lock may publish its PID.
        // Wait briefly so a Stop immediately after Start can find the signal.
        if (!SpinWait.SpinUntil(() => IsRunning() || process.HasExited, TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("Scheduler process has not registered yet; verify local status before restarting.");
        if (process.HasExited && !IsRunning())
            throw new InvalidOperationException("Scheduler exited before registering; see startup-errors.log.");
    }

    public void Stop()
    {
        using var process =
            TryGetRunningProcess();

        if (process is null)
        {
            return;
        }

        try
        {
            using var signal = EventWaitHandle.OpenExisting(StopSignalName(process.Id));
            signal.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            if (process.HasExited) return;
            throw new InvalidOperationException(
                "The running process is an older build or is in another Windows session. Stop that instance before upgrading.");
        }

        // Do not kill or remove its PID while it is still stopping: in-flight
        // delivery may have happened. The process owns cleanup and releases the SMB handle.
        if (!process.WaitForExit(30_000))
            throw new TimeoutException("Scheduler stop requested; still draining/cancelling. Check the log before restarting.");
    }

    public void Restart()
    {
        Stop();
        StartBackground();
    }

    public bool IsAutostartEnabled()
    {
        using var key =
            Registry.CurrentUser.OpenSubKey(
                RunKeyPath,
                writable: false);

        var value =
            key?.GetValue(
                RunValueName)
            as string;

        return !string.IsNullOrWhiteSpace(
            value);
    }

    public void EnableAutostart()
    {
        var executable =
            GetSchedulerExecutable();

        // "background" immediately starts the hidden "run --background"
        // process and exits, so no persistent console window is left open.
        var command =
            $"\"{executable}\" background";

        using var key =
            Registry.CurrentUser.CreateSubKey(
                RunKeyPath,
                writable: true);

        key.SetValue(
            RunValueName,
            command,
            RegistryValueKind.String);
    }

    public void DisableAutostart()
    {
        using var key =
            Registry.CurrentUser.OpenSubKey(
                RunKeyPath,
                writable: true);

        key?.DeleteValue(
            RunValueName,
            throwOnMissingValue: false);
    }

    public static void LaunchDetachedBackground() => new SchedulerProcessManager().StartBackground();

    public FileStream? TryAcquireLocalRun()
    {
        try
        {
            return new FileStream(Path.Combine(Path.GetDirectoryName(_pidFile)!, "scheduler-user-v2.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 or 11) { return null; }
    }

    private static string StopSignalName(int pid) => $@"Local\DMS.Scheduler.Stop.{pid}";

    public static EventWaitHandle CreateCurrentStopSignal() =>
        new(false, EventResetMode.ManualReset, StopSignalName(Environment.ProcessId));

    public void RegisterCurrentProcess()
    {
        var temp = _pidFile + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, Environment.ProcessId.ToString());
        File.Move(temp, _pidFile, overwrite: true);
    }

    public void UnregisterCurrentProcess()
    {
        if (!File.Exists(_pidFile))
            return;

        var text =
            File.ReadAllText(
                _pidFile);

        if (int.TryParse(
                text,
                out var pid)
            && pid == Environment.ProcessId)
        {
            DeletePidFile();
        }
    }

    private Process? TryGetRunningProcess()
    {
        string text;
        try { text = File.ReadAllText(_pidFile); }
        catch (IOException) { return null; }

        if (!int.TryParse(text, out var pid)) return null;

        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            var expectedName = Path.GetFileNameWithoutExtension(GetSchedulerExecutable());
            if (!process.HasExited && string.Equals(process.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
                return process;
            process.Dispose();
            return null;
        }
        catch
        {
            process?.Dispose();
            // The PID may have been replaced by a newly registered process.
            // Only the running child removes its own PID file.
            return null;
        }
    }

    private static string GetSchedulerExecutable()
    {
        var path =
            Environment.ProcessPath;

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException(
                "Could not determine DMS Scheduler executable path.");
        }

        if (string.Equals(
                Path.GetFileName(path),
                "dotnet.exe",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Background/autostart mode requires DMS.Scheduler.exe. " +
                "Build the project and launch the generated EXE instead of dotnet run.");
        }

        return Path.GetFullPath(
            path);
    }

    private void DeletePidFile()
    {
        try
        {
            if (File.Exists(_pidFile))
                File.Delete(_pidFile);
        }
        catch
        {
            // A stale pid file is harmless and will be repaired on next status check.
        }
    }
}
