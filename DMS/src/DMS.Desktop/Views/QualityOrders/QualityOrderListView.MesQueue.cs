using DMS.Core.Quality;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;
using DMS.Integration.Mes.Database;
using DMS.Integration.Mes.Orders;

namespace DMS.Desktop.Views.QualityOrders;

public partial class QualityOrderListView
{
    private Button? _mesQueueButton;
    private string _mesQueueRoot = string.Empty;
    private DataGridTextColumn? _mesOrderColumn;
    private DispatcherTimer? _mesQueueTimer;
    private Task? _mesQueueSyncTask;
    private TextBlock? _mesQueueStatus;

    private void InitializeMesQaQueue(string rootPath)
    {
        _mesQueueRoot = rootPath;
        _mesOrderColumn = new DataGridTextColumn
        {
            Header = "Zakázka 2000", Binding = new Binding(nameof(QualityOrderListRow.MesOrderNumber2000)), Width = new DataGridLength(110)
        };
        GridOrders.Columns.Insert(3, _mesOrderColumn);
        if (BtnRefresh.Parent is WrapPanel panel)
        {
            _mesQueueButton = new Button { Content = "Převzít z MES", Margin = new Thickness(10, 18, 0, 8),
                Height = 32, MinWidth = 130 };
            _mesQueueButton.Click += async (_, _) =>
            {
                await SyncMesQueueAsync();
                if (!IsLoaded) return;
                var window = new MesQaRegistrationWindow(_mesQueueRoot, _logger, _currentUserName, _translate)
                { Owner = Window.GetWindow(this) };
                window.ShowDialog();
                ReloadData();
            };
            panel.Children.Add(_mesQueueButton);
            _mesQueueStatus = new TextBlock { Margin = new Thickness(8, 18, 0, 8),
                TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
            _mesQueueStatus.SetResourceReference(TextBlock.ForegroundProperty, "DmsMutedForegroundBrush");
            panel.Children.Add(_mesQueueStatus);
        }
    }

    private void ConfigureMesQueueSync()
    {
        _mesQueueTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _mesQueueTimer.Tick += async (_, _) => await SyncMesQueueAsync();
        Loaded += async (_, _) => { _mesQueueTimer.Start(); await SyncMesQueueAsync(); };
        Unloaded += (_, _) => _mesQueueTimer.Stop();
        BtnRefresh.Click += async (_, _) => await SyncMesQueueAsync();
    }

    private Task SyncMesQueueAsync()
    {
        if (_mesQueueSyncTask is { IsCompleted: false }) return _mesQueueSyncTask;
        return _mesQueueSyncTask = SyncMesQueueCoreAsync();
    }

    private async Task SyncMesQueueCoreAsync()
    {
        if (string.IsNullOrWhiteSpace(_mesLiveConfigRoot) || _logger is null) return;
        if (_mesQueueStatus is not null) _mesQueueStatus.Text = MesQueueText("QO.MES.SyncLoading", "Načítám nové zakázky MES…");
        try
        {
            var settingsPath = new[] { "mes-database-settings.json", "mes-reporting-settings.json",
                "mes-sql-settings.json", "mes-database.json", "mes-reporting.json" }
                .Select(name => Path.Combine(_mesLiveConfigRoot, name)).FirstOrDefault(File.Exists);
            if (settingsPath is null) throw new InvalidOperationException("MESSET configuration not found.");
            var settings = new MesDatabaseSettingsService().Load(settingsPath);
            if (!settings.IsEnabled) throw new InvalidOperationException("MES SQL connection disabled.");
            var source = new MesOrderOverviewDataService(settings);
            const int limit = 10000;
            var fetched = await source.GetOrdersAsync(new MesOrderOverviewFilter { ArchiveStatus = 0, MaxRows = limit });
            if (!IsLoaded) return;
            var user = _currentUserName;
            var outcome = await Task.Run(() =>
            {
                var repository = new JsonQualityRepository(new QualityStoragePaths(_mesQueueRoot));
                var linked = new HashSet<string>(repository.LoadOrders().Where(x => !string.IsNullOrWhiteSpace(x.MesOrderNumber2000))
                    .Select(x => x.MesOrderNumber2000.Trim()), StringComparer.OrdinalIgnoreCase);
                var queue = new MesQaRegistrationStore(_mesQueueRoot);
                var existing = queue.Load().GroupBy(x => x.Order2000.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                // Only open, non-archived orders; no auto-acceptance or SAP/MES writes.
                var eligible = fetched.Where(x => x.ArchiveStatus == 0 && (x.GeneralStatus is 0 or 1 or 2 or 5))
                    .Where(x => !string.IsNullOrWhiteSpace(x.OrderCode) && !linked.Contains(x.OrderCode.Trim()))
                    .ToList();
                var invalid = eligible.Count(x => x.TargetQuantity <= 0 || x.TargetQuantity > int.MaxValue ||
                    decimal.Truncate(x.TargetQuantity) != x.TargetQuantity);
                var conflicts = fetched.Where(x => !string.IsNullOrWhiteSpace(x.OrderCode) && existing.TryGetValue(x.OrderCode.Trim(), out var saved) &&
                    (saved.TargetQuantity != x.TargetQuantity ||
                     !string.Equals(saved.SapMaterialNumber?.Trim(), x.SapArticleNumber?.Trim(), StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(saved.MesProductCode?.Trim(), x.ProductCode?.Trim(), StringComparison.OrdinalIgnoreCase)))
                    .Select(x => x.OrderCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var candidates = eligible.Where(x => !existing.ContainsKey(x.OrderCode.Trim()))
                    .GroupBy(x => x.OrderCode.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() == 1).Select(g => g.First())
                    .Select(x => new MesQaRegistration { Order2000 = x.OrderCode, SapMaterialNumber = x.SapArticleNumber,
                        MesProductCode = x.ProductCode, TargetQuantity = x.TargetQuantity, RegisteredBy = user });
                var created = queue.RegisterMissing(candidates);
                return (Created: created, Pending: queue.Load().Count(x => x.Status == "Pending"), Invalid: invalid, Conflicts: conflicts);
            });
            foreach (var row in outcome.Created)
                _logger.AuditCreated("QO05", "MesQaRegistration", row.Order2000, user,
                    $"Source=MES_AUTO; Sap={row.SapMaterialNumber}; MesProduct={row.MesProductCode}; TargetQuantity={row.TargetQuantity}; Status=Pending");
            foreach (var code in outcome.Conflicts)
                _logger.Warning($"QO05 MES queue source data changed; registration unchanged. Order2000={code}");
            _logger.AdminAction("QO05", "MES_QA_SYNC", user,
                $"Read={fetched.Count}; Added={outcome.Created.Count}; Pending={outcome.Pending}; InvalidQuantity={outcome.Invalid}; Conflicts={outcome.Conflicts.Length}; LimitReached={fetched.Count >= limit}");
            if (_mesQueueStatus is not null)
                _mesQueueStatus.Text = $"{MesQueueText("QO.MES.PendingCount", "Čeká")}: {outcome.Pending:N0}; " +
                    $"{MesQueueText("QO.MES.SyncAdded", "Nové")}: {outcome.Created.Count:N0}; " +
                    $"{MesQueueText("QO.MES.SyncConflicts", "Neshody")}: {outcome.Conflicts.Length:N0}; " +
                    $"{MesQueueText("QO.MES.SyncInvalid", "Neplatná množství")}: {outcome.Invalid:N0}" +
                    (fetched.Count >= limit ? " · LIMIT 10000" : "");
        }
        catch (Exception ex)
        {
            _logger.Error("QO05 MES QA queue synchronization failed.", ex);
            if (_mesQueueStatus is not null) _mesQueueStatus.Text = MesQueueText("QO.MES.SyncFailed", "Synchronizace MES selhala; stávající fronta zachována.");
        }
    }

    private void LocalizeMesQaQueue()
    {
        if (_mesQueueButton is not null) _mesQueueButton.Content = MesQueueText("QO.MES.Queue", "Převzít z MES");
        if (_mesOrderColumn is not null) _mesOrderColumn.Header = MesQueueText("QO.MES.Order2000", "Zakázka 2000");
    }
    private string MesQueueText(string key, string fallback)
    {
        var s = _translate?.Invoke(key);
        return string.IsNullOrWhiteSpace(s) || s == key || s == "[[" + key + "]]" ? fallback : s;
    }
}
