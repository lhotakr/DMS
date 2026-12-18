using DMS.Core.Scheduling;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace DMS.Desktop.Views.Scheduling;

public partial class Job10SchedulerView
{
    private DispatcherTimer? _schedulerStatusTimer;
    private bool _readingSchedulerStatus;

    private void InitializeSchedulerStatus()
    {
        RuntimeStatusExpander.Header = T("JOB10.Runtime.Title", "Scheduler service status");
        RuntimeJobColumn.Header = T("JOB10.Runtime.Job", "Job");
        RuntimeNextColumn.Header = T("JOB10.Runtime.Next", "Next scheduled (local)");
        RuntimeLastColumn.Header = T("JOB10.Runtime.Last", "Last occurrence");
        RuntimeStateColumn.Header = T("JOB10.Runtime.State", "State");
        RuntimeErrorColumn.Header = T("JOB10.Runtime.Error", "Issue");
        Loaded += SchedulerStatusLoaded;
        Unloaded += SchedulerStatusUnloaded;
    }

    private async void SchedulerStatusLoaded(object sender, RoutedEventArgs e)
    {
        if (_schedulerStatusTimer is null)
        {
            _schedulerStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            _schedulerStatusTimer.Tick += SchedulerStatusTick;
        }
        _schedulerStatusTimer.Start();
        await RefreshSchedulerStatusAsync();
    }

    private void SchedulerStatusUnloaded(object sender, RoutedEventArgs e) => _schedulerStatusTimer?.Stop();
    private async void SchedulerStatusTick(object? sender, EventArgs e) => await RefreshSchedulerStatusAsync();

    private async Task RefreshSchedulerStatusAsync()
    {
        if (_readingSchedulerStatus) return;
        _readingSchedulerStatus = true;
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(_jobsPath) ?? "", SchedulerStateFiles.StatusFileName);
            var status = await Task.Run(() => SchedulerStateFiles.Read<SchedulerLiveStatus>(path));
            if (!IsLoaded) return;
            if (status.Version != 1) throw new InvalidDataException("Unsupported scheduler status version.");
            var age = DateTime.UtcNow - status.HeartbeatUtc.ToUniversalTime();
            var fresh = age >= TimeSpan.FromSeconds(-60) && age <= TimeSpan.FromSeconds(90);
            var condition = !fresh ? T("JOB10.Runtime.Stale", "STALE / NOT CONFIRMED") :
                status.State == "Handover" ? T("JOB10.Runtime.Handover", "HANDOVER TO SERVICE") :
                status.State == "Paused" ? T("JOB10.Runtime.Paused", "PAUSED") :
                status.State == "Failed" ? T("JOB10.Runtime.Failed", "FAILED") :
                status.State != "Active" ? T("JOB10.Runtime.Stopped", "STOPPED") :
                status.Mode == "SERVICE" ? T("JOB10.Runtime.Service", "SERVICE ACTIVE") :
                T("JOB10.Runtime.UserMode", "USER MODE ONLY");
            var sql = status.Sql is null ? T("JOB10.Runtime.SqlUnknown", "SQL: not checked") :
                $"{T("JOB10.Runtime.SqlLast", "SQL last check")}: {(status.Sql.Ready ? T("JOB10.Runtime.SqlOk", "OK") : T("JOB10.Runtime.SqlFailed", "FAILED"))} ({status.Sql.CheckedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss})";
            TxtSchedulerRuntimeStatus.Text = $"{condition} | {status.Mode} | {status.Host} (PID {status.ProcessId}) | " +
                $"{T("JOB10.Runtime.Heartbeat", "Last heartbeat")}: {status.HeartbeatUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss} | " +
                $"{T("JOB10.Runtime.Enabled", "Enabled")}: {status.Enabled}/{status.Configured} | " +
                $"{T("JOB10.Runtime.Queue", "Queued")}: {status.Queued} | {T("JOB10.Runtime.Running", "Running")}: {status.Running} | " +
                $"{T("JOB10.Runtime.Uncertain", "Uncertain")}: {status.Uncertain} | {sql}" +
                (string.IsNullOrWhiteSpace(status.Error) ? "" : " | " + status.Error) +
                (string.IsNullOrWhiteSpace(status.Sql?.Error) ? "" : " | " + status.Sql.Error);
            GridSchedulerRuntimeJobs.ItemsSource = status.Jobs.OrderBy(j => j.Name).Select(j => new
            {
                j.Name,
                Next = !j.Enabled ? T("JOB10.Runtime.Disabled", "Disabled") : j.NextLocal.HasValue ? $"{j.NextLocal:dd.MM.yyyy HH:mm} ({j.TimeZone})" : "-",
                Last = j.LastScheduledLocal?.ToString("dd.MM.yyyy HH:mm") ?? "-",
                State = j.LastState is null ? "-" : T("JOB10.Runtime.State." + j.LastState, j.LastState),
                Error = j.Error ?? ""
            }).ToArray();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                TxtSchedulerRuntimeStatus.Text = T("JOB10.Runtime.Unavailable", "Scheduler heartbeat not available") + ": " + ex.Message;
                GridSchedulerRuntimeJobs.ItemsSource = null;
            }
        }
        finally { _readingSchedulerStatus = false; }
    }
}
