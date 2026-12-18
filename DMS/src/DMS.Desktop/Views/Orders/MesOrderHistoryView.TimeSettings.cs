using DMS.Integration.Mes.Reporting;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace DMS.Desktop.Views.Orders;

public sealed partial class MesOrderHistoryView
{
    private readonly bool _canEditTimeRules;
    private MesOrderTimeSummarySettings? _mesordTimeRules;

    private string MesordTimeRulesPath => MesOrderTimeSummarySettings.GetSharedPath(_mesordDataRoot);

    private void LoadMesordTimeRules()
    {
        try { _mesordTimeRules = MesOrderTimeSummarySettings.Load(MesordTimeRulesPath).Rules; }
        catch (Exception ex)
        {
            _mesordTimeRules = null;
            _logger.Error("MESORD shared time summary settings load failed.", ex);
        }
    }

    private void OpenMesordTimeRules()
    {
        (MesOrderTimeSummarySettings Rules, string? Revision) current;
        var title = MesordText("Nastavení sestavy");
        try { current = MesOrderTimeSummarySettings.Load(MesordTimeRulesPath); }
        catch (Exception ex)
        {
            _mesordTimeRules = null;
            _logger.Error("MESORD shared time summary settings load failed.", ex);
            RenderAnalytics();
            MessageBox.Show(MesordText("Časový souhrn: společné nastavení nelze načíst.") + "\n" + ex.Message,
                title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _mesordTimeRules = current.Rules;
        var dialog = new Window
        {
            Title = title + " – MESORD",
            Width = 620, Height = 640, MinWidth = 460, MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var owner = Window.GetWindow(this);
        if (owner != null) dialog.Owner = owner;
        dialog.SetResourceReference(Control.BackgroundProperty, "DmsBackgroundBrush");
        dialog.SetResourceReference(Control.ForegroundProperty, "DmsForegroundBrush");
        var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        var body = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = root;

        void Caption(string label, bool bold = false)
        {
            body.Children.Add(new TextBlock { Text = MesordText(label), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 6), FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal });
        }

        Caption("Společné nastavení pro všechny uživatele.", true);
        if (!_canEditTimeRules) Caption("Úpravy vyžadují oprávnění k MESSET.");
        Caption("Skupiny dostupnosti", true);
        Caption("Každou skupinu lze zahrnout do produkce, prostojů nebo vynechat.");
        var groups = new[] { "1 – Utilization", "2 – Failure", "3 – Planned shutdown" };
        var options = new[] { MesordText("Nezahrnovat"), MesordText("Doba produkce"), MesordText("Doba prostoje") };
        var selectors = new ComboBox[3];
        for (int i = 0; i < groups.Length; i++)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
            var label = new TextBlock { Text = groups[i], VerticalAlignment = VerticalAlignment.Center };
            var selector = new ComboBox { ItemsSource = options, IsEnabled = _canEditTimeRules };
            selectors[i] = selector;
            Grid.SetColumn(selector, 1);
            row.Children.Add(label);
            row.Children.Add(selector);
            body.Children.Add(row);
        }
        Caption("Vyloučené stavy člověkohodin", true);
        Caption("Přihlášení operátorů se počítá ve všech stavech kromě zde uvedených. Jeden přesný název FASTEC na řádek.");
        var excluded = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, IsReadOnly = !_canEditTimeRules };
        body.Children.Add(excluded);
        Caption("Stavy z této zakázky");
        var stateRow = new DockPanel { LastChildFill = true };
        var add = new Button { Content = MesordText("Přidat stav"), Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(8, 3, 8, 3), IsEnabled = _canEditTimeRules };
        DockPanel.SetDock(add, Dock.Right);
        stateRow.Children.Add(add);
        var states = new ComboBox { ItemsSource = _mesordTimeSnapshot?.StateNames ?? Array.Empty<string>(), IsEnabled = _canEditTimeRules };
        stateRow.Children.Add(states);
        body.Children.Add(stateRow);

        string[] ParseNames() => excluded.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        add.Click += (_, _) =>
        {
            if (states.SelectedItem is not string name) return;
            excluded.Text = string.Join(Environment.NewLine, ParseNames().Append(name).Distinct(StringComparer.OrdinalIgnoreCase));
        };
        void Fill(MesOrderTimeSummarySettings rules)
        {
            for (int i = 0; i < selectors.Length; i++)
                selectors[i].SelectedIndex = rules.ProductionAvailabilityCodes.Contains(i + 1) ? 1 :
                    rules.DowntimeAvailabilityCodes.Contains(i + 1) ? 2 : 0;
            excluded.Text = string.Join(Environment.NewLine, rules.ExcludedPersonStateNames);
        }
        Fill(current.Rules);

        Button Action(string label) => new() { Content = MesordText(label), MinWidth = 90,
            Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 0, 0, 0) };
        if (_canEditTimeRules)
        {
            var reset = Action("Výchozí pravidla");
            reset.Click += (_, _) => Fill(new MesOrderTimeSummarySettings());
            buttons.Children.Add(reset);
            var save = Action("Uložit pravidla");
            save.IsDefault = true;
            save.Click += (_, _) =>
            {
                try
                {
                    var requested = new MesOrderTimeSummarySettings
                    {
                        ProductionAvailabilityCodes = Enumerable.Range(1, 3).Where(c => selectors[c - 1].SelectedIndex == 1).ToArray(),
                        DowntimeAvailabilityCodes = Enumerable.Range(1, 3).Where(c => selectors[c - 1].SelectedIndex == 2).ToArray(),
                        ExcludedPersonStateNames = ParseNames()
                    };
                    var changed = MesOrderTimeSummarySettings.Save(MesordTimeRulesPath, current.Revision, requested);
                    if (current.Revision == null)
                        _logger.AuditCreated("MESORD", "ReportSettings", "Shared", _mesordUserDisplayName,
                            $"Production={string.Join(",", changed.Saved.ProductionAvailabilityCodes)}; " +
                            $"Downtime={string.Join(",", changed.Saved.DowntimeAvailabilityCodes)}; " +
                            $"ExcludedPersonStates={string.Join(" | ", changed.Saved.ExcludedPersonStateNames)}");
                    AuditTimeRules(changed.Previous, changed.Saved);
                    _mesordTimeRules = changed.Saved;
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    _logger.Error("MESORD shared time summary settings save failed.", ex);
                    MessageBox.Show(dialog, MesordText("Nastavení se nepodařilo uložit.") + "\n" + ex.Message,
                        title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            buttons.Children.Add(save);
        }
        var close = Action("Zavřít nastavení");
        close.IsCancel = true;
        buttons.Children.Add(close);
        dialog.ShowDialog();
        RenderAnalytics();
    }

    private void AuditTimeRules(MesOrderTimeSummarySettings before, MesOrderTimeSummarySettings after)
    {
        void Changed(string field, string oldValue, string newValue)
        {
            if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                _logger.AuditChange("MESORD", "ReportSettings", "Shared", field, oldValue, newValue, _mesordUserDisplayName);
        }
        Changed(nameof(before.ProductionAvailabilityCodes), string.Join(",", before.ProductionAvailabilityCodes), string.Join(",", after.ProductionAvailabilityCodes));
        Changed(nameof(before.DowntimeAvailabilityCodes), string.Join(",", before.DowntimeAvailabilityCodes), string.Join(",", after.DowntimeAvailabilityCodes));
        Changed(nameof(before.ExcludedPersonStateNames), string.Join(" | ", before.ExcludedPersonStateNames), string.Join(" | ", after.ExcludedPersonStateNames));
    }
}
