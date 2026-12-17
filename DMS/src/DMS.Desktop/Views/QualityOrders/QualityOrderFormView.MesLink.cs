using DMS.Desktop.UI;
using System.Windows;
using System.Windows.Controls;

namespace DMS.Desktop.Views.QualityOrders;

public partial class QualityOrderFormView
{
    private TextBlock? _mesSourceNumberLabel;
    private Button? _mesAssignButton;
    private string _mesAssignConfigRoot = string.Empty;
    private string _mesAssignCulture = "cs-CZ";

    public void ConfigureMesAssignment(string configurationRoot, string culture)
    {
        _mesAssignConfigRoot = configurationRoot ?? string.Empty;
        _mesAssignCulture = culture ?? "cs-CZ";
        if (_mesAssignButton is not null)
            _mesAssignButton.Content = FormMesText("QO.MES.Queue", MesAssignmentText("Převzít z MES", "Accept from MES"));
    }

    private string MesAssignmentText(string cs, string en) =>
        _mesAssignCulture.StartsWith("cs", StringComparison.OrdinalIgnoreCase) ? cs : en;

    private void InitializeMesSourceField()
    {
        if (TxtOrderNumber.Parent is StackPanel panel)
        {
            _mesSourceNumberLabel = new TextBlock
            {
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("DmsForegroundBrush")
            };
            panel.Children.Add(_mesSourceNumberLabel);
            _mesAssignButton = new Button
            {
                Content = FormMesText("QO.MES.Queue", MesAssignmentText("Převzít z MES", "Accept from MES")),
                Margin = new Thickness(0, 5, 0, 0),
                MinHeight = 30,
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            _mesAssignButton.Click += (_, _) => AssignMesOrderFromForm();
            panel.Children.Add(_mesAssignButton);
        }
    }
    private void UpdateMesSourceField()
    {
        if (_mesSourceNumberLabel is not null)
            _mesSourceNumberLabel.Text = FormMesText("QO.MES.Order2000", "Zakázka 2000") + ": " +
                (string.IsNullOrWhiteSpace(_model.MesOrderNumber2000) ? "—" : _model.MesOrderNumber2000);
        if (_mesAssignButton is not null)
            _mesAssignButton.IsEnabled = string.IsNullOrWhiteSpace(_model.MesOrderNumber2000);
    }

    private void AssignMesOrderFromForm()
    {
        var number = TxtOrderNumber.Text.Trim();
        var owner = Window.GetWindow(this);
        if (string.IsNullOrWhiteSpace(number))
        {
            DmsConfirmDialog.ShowInfo(owner, "QA", FormMesText("QO.MES.Required",
                MesAssignmentText("Vyplň číslo zakázky 9200.", "Enter the plant 9200 order number.")));
            return;
        }
        if (!string.IsNullOrWhiteSpace(_model.MesOrderNumber2000)) return;
        try
        {
            var existing = _service.FindOrder(number);
            if (_createMode && existing is not null)
            {
                ShowWarning(MesAssignmentText("Zakázka již existuje. Otevři ji v QO02.", "The order already exists. Open it in QO02."));
                return;
            }
            if (!_createMode && (existing is null || !string.IsNullOrWhiteSpace(existing.MesOrderNumber2000)))
            {
                ShowWarning(MesAssignmentText("Zakázka neexistuje nebo je již propojena s MES.", "The order is missing or already linked to MES."));
                return;
            }
            // This is an alternative create/link action, not an edit of the unsaved draft.
            // The common acceptance window commits only after its own confirmation.
            var message = _createMode
                ? MesAssignmentText("Po potvrzení v dialogu se zakázka založí z dat MES a tiskové verze. Neuložené údaje tohoto formuláře se nepřenesou. Další údaje doplň v QO02. Pokračovat?",
                    "Confirmation in the dialog creates the order from MES and print-version data. Unsaved fields in this form will not be carried over. Complete further information in QO02. Continue?")
                : MesAssignmentText("Převzetí použije již uloženou zakázku. Neuložené změny formuláře se nepřenesou; ulož je nejprve, pokud je chceš zachovat. Pokračovat?",
                    "Acceptance uses the saved QA order. Unsaved form changes will not be carried over; save them first if needed. Continue?");
            if (DmsConfirmDialog.Show(owner, "QA", message, DmsDialogButtons.YesNo) != MessageBoxResult.Yes)
                return;
            var window = new MesQaRegistrationWindow(_dmsRootPath, _logger, _currentUserName, _translate,
                fixedOrder9200: number, requireNewOrder: _createMode,
                mesConfigRoot: _mesAssignConfigRoot, uiCulture: _mesAssignCulture)
            { Owner = owner };
            if (window.ShowDialog() == true && !string.IsNullOrWhiteSpace(window.AcceptedOrder9200))
                TransactionRequested?.Invoke($"QO02 {window.AcceptedOrder9200}");
        }
        catch (Exception ex)
        {
            _logger?.Error($"QA MES assignment from form failed. Order9200={number}", ex);
            ShowWarning(ex.Message);
        }
    }
    private string FormMesText(string key, string fallback)
    {
        var t = _translate?.Invoke(key);
        return string.IsNullOrWhiteSpace(t) || t == key || t == "[[" + key + "]]" ? fallback : t;
    }
}
