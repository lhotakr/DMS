using DMS.Desktop.Views.Scheduling;
using System.IO;

namespace DMS.Desktop.Views;

public partial class MainWindow
{
    private void RenderSchedulerMonitor()
    {
        WorkspacePanel.Children.Clear();
        var statusPath = Path.Combine(GetDmsDataRootPath(), "Scheduler", DMS.Core.Scheduling.SchedulerStateFiles.StatusFileName);
        // No Directory.CreateDirectory here: SCH00 must be entirely read-only.
        WorkspacePanel.Children.Add(new SchedulerMonitorView(statusPath, key => T(key)));
        ResetWorkspaceScroll();
    }

    private void RenderJobScheduler()

    {
        WorkspacePanel.Children.Clear();

        var schedulerRoot =
            Path.Combine(
                GetDmsDataRootPath(),
                "Scheduler");

        Directory.CreateDirectory(
            schedulerRoot);

        var jobsPath =
            Path.Combine(
                schedulerRoot,
                "jobs.json");

        var templatesPath =
            Path.Combine(
                schedulerRoot,
                "report-templates.json");

        var mesSettingsPath =
            GetMesDatabaseSettingsFilePath();

        WorkspacePanel.Children.Add(
        new Job10SchedulerView(
            jobsPath,
            templatesPath,
            mesSettingsPath,
            _logger,
            _currentUser.DisplayName,
            translate: key => T(key)));

        ResetWorkspaceScroll();
    }
}
