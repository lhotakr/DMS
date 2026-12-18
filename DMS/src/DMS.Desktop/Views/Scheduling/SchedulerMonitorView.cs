using DMS.Core.Scheduling;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace DMS.Desktop.Views.Scheduling;

/// <summary>Read-only dashboard of the shared Scheduler snapshot. No service control or writes.</summary>
public sealed class SchedulerMonitorView : UserControl
{
    private readonly string _statusPath;
    private readonly Func<string, string> _translate;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _condition = new() { FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _details = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 14 };
    private readonly TextBlock _sql = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _issue = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _readAt = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
    private readonly DataGrid _jobs = new()
    {
        IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
        CanUserDeleteRows = false, HeadersVisibility = DataGridHeadersVisibility.Column,
        SelectionUnit = DataGridSelectionUnit.FullRow, MaxHeight = 440, MinHeight = 100,
        Margin = new Thickness(0, 8, 0, 0)
    };
    private readonly Button _refresh = new() { Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(10, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
    private bool _reading;

    public SchedulerMonitorView(string statusPath, Func<string, string> translate)
    {
        _statusPath = statusPath ?? throw new ArgumentNullException(nameof(statusPath));
        _translate = translate ?? throw new ArgumentNullException(nameof(translate));
        SetResourceReference(BackgroundProperty, "DmsPanelBrush");

        var layout = new StackPanel { Margin = new Thickness(16) };
        var header = new DockPanel { LastChildFill = true };
        _refresh.Content = L("SCH00.Refresh", "Refresh");
        DockPanel.SetDock(_refresh, Dock.Right);
        header.Children.Add(_refresh);
        var title = Text(L("SCH00.Title", "SCH00 - Scheduler monitor"), 24);
        title.FontWeight = FontWeights.SemiBold;
        header.Children.Add(title);
        layout.Children.Add(header);

        var subtitle = Text(L("SCH00.Subtitle", "Read-only shared status. A stale snapshot cannot confirm that a service has stopped."), 13, muted: true);
        subtitle.Margin = new Thickness(0, 4, 0, 12);
        layout.Children.Add(subtitle);

        var summary = new StackPanel();
        foreach (var block in new[] { _condition, _details, _sql, _issue, _readAt })
        {
            block.SetResourceReference(TextBlock.ForegroundProperty, block == _readAt ? "DmsMutedForegroundBrush" : "DmsForegroundBrush");
            summary.Children.Add(block);
        }
        var card = new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(14), Child = summary
        };
        card.SetResourceReference(Border.BackgroundProperty, "DmsBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "DmsBorderBrush");
        layout.Children.Add(card);

        var queueTitle = Text(L("SCH00.Jobs", "Scheduled jobs"), 16);
        queueTitle.Margin = new Thickness(0, 16, 0, 0);
        queueTitle.FontWeight = FontWeights.SemiBold;
        layout.Children.Add(queueTitle);
        _jobs.SetResourceReference(DataGrid.BackgroundProperty, "DmsBackgroundBrush");
        _jobs.SetResourceReference(DataGrid.ForegroundProperty, "DmsForegroundBrush");
        _jobs.SetResourceReference(DataGrid.BorderBrushProperty, "DmsBorderBrush");
        AddColumn(L("JOB10.Runtime.Job", "Job"), "Name", 1, 120);
        AddColumn(L("JOB10.Runtime.Next", "Next scheduled (local)"), "Next", 1, 180);
        AddColumn(L("JOB10.Runtime.Last", "Last occurrence"), "Last", 1, 140);
        AddColumn(L("JOB10.Runtime.State", "State"), "State", 1, 100);
        AddColumn(L("JOB10.Runtime.Error", "Issue"), "Error", 2, 140);
        layout.Children.Add(_jobs);
        var path = Text($"{L("SCH00.Source", "Status file")}: {_statusPath}", 12, muted: true);
        path.Margin = new Thickness(0, 8, 0, 0);
        layout.Children.Add(path);
        Content = layout;

        _condition.Text = L("SCH00.Reading", "Reading shared scheduler status...");
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _refresh.Click += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { _timer.Start(); await RefreshAsync(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    private string L(string key, string fallback)
    {
        var translated = _translate(key);
        return string.IsNullOrWhiteSpace(translated) || string.Equals(translated, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(translated, $"[[{key}]]", StringComparison.OrdinalIgnoreCase)
            ? fallback : translated;
    }

    private static TextBlock Text(string value, double size, bool muted = false)
    {
        var text = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, muted ? "DmsMutedForegroundBrush" : "DmsForegroundBrush");
        return text;
    }

    private void AddColumn(string header, string binding, double stars, double minWidth) =>
        _jobs.Columns.Add(new DataGridTextColumn
        {
            Header = header, Binding = new Binding(binding),
            Width = new DataGridLength(stars, DataGridLengthUnitType.Star), MinWidth = minWidth
        });

    private async Task RefreshAsync()
    {
        if (_reading || !IsLoaded) return;
        _reading = true;
        _refresh.IsEnabled = false;
        try
        {
            var status = await Task.Run(() => SchedulerStateFiles.Read<SchedulerLiveStatus>(_statusPath));
            if (!IsLoaded) return;
            if (status.Version != 1 || status.Jobs is null)
                throw new InvalidDataException("Unsupported or incomplete scheduler status.");
            var age = DateTime.UtcNow - status.HeartbeatUtc.ToUniversalTime();
            var fresh = age >= TimeSpan.FromSeconds(-60) && age <= TimeSpan.FromSeconds(90);
            _condition.Text = !fresh ? L("JOB10.Runtime.Stale", "STALE / NOT CONFIRMED") :
                status.State == "Handover" ? L("JOB10.Runtime.Handover", "HANDOVER TO SERVICE") :
                status.State == "Paused" ? L("JOB10.Runtime.Paused", "PAUSED") :
                status.State == "Failed" ? L("JOB10.Runtime.Failed", "FAILED") :
                status.State != "Active" ? L("JOB10.Runtime.Stopped", "STOPPED") :
                status.Mode == "SERVICE" ? L("JOB10.Runtime.Service", "SERVICE ACTIVE") :
                L("JOB10.Runtime.UserMode", "USER MODE ONLY");

            _details.Text =
                $"{L("SCH00.ReportedOwner", "Reported owner")}: {status.Host} | {status.Mode} | PID {status.ProcessId}\n" +
                $"{L("SCH00.Account", "Account")}: {status.Account}\n" +
                $"{L("JOB10.Runtime.Heartbeat", "Last heartbeat")}: {status.HeartbeatUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss} ({age.TotalSeconds:F0} s)\n" +
                $"{L("JOB10.Runtime.Enabled", "Enabled")}: {status.Enabled}/{status.Configured}    " +
                $"{L("JOB10.Runtime.Queue", "Queued")}: {status.Queued}    " +
                $"{L("JOB10.Runtime.Running", "Running")}: {status.Running}    " +
                $"{L("JOB10.Runtime.Uncertain", "Uncertain")}: {status.Uncertain}";
            _sql.Text = status.Sql is null ? L("JOB10.Runtime.SqlUnknown", "SQL: not checked") :
                $"{L("JOB10.Runtime.SqlLast", "SQL last check")}: {(status.Sql.Ready ? L("JOB10.Runtime.SqlOk", "OK") : L("JOB10.Runtime.SqlFailed", "FAILED"))} ({status.Sql.CheckedUtc.ToLocalTime():dd.MM.yyyy HH:mm:ss})";
            _issue.Text = string.Join("\n", new[] { status.Error, status.Sql?.Error }.Where(x => !string.IsNullOrWhiteSpace(x)));
            _jobs.ItemsSource = status.Jobs.OrderBy(j => j.Name).Select(j => new
            {
                j.Name,
                Next = !j.Enabled ? L("JOB10.Runtime.Disabled", "Disabled") : j.NextLocal.HasValue ? $"{j.NextLocal:dd.MM.yyyy HH:mm} ({j.TimeZone})" : "-",
                Last = j.LastScheduledLocal?.ToString("dd.MM.yyyy HH:mm") ?? "-",
                State = j.LastState is null ? "-" : L("JOB10.Runtime.State." + j.LastState, j.LastState),
                Error = j.Error ?? ""
            }).ToArray();
            _readAt.Text = $"{L("SCH00.LastRead", "Snapshot read")}: {DateTime.Now:dd.MM.yyyy HH:mm:ss}";
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            _condition.Text = L("JOB10.Runtime.Unavailable", "Scheduler heartbeat not available");
            _details.Text = L("SCH00.Unknown", "Service state is unknown.");
            _sql.Text = L("JOB10.Runtime.SqlUnknown", "SQL: not checked");
            _issue.Text = ex.Message;
            _readAt.Text = "";
            _jobs.ItemsSource = null;
        }
        finally { _reading = false; _refresh.IsEnabled = true; }
    }
}
