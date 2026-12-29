using System.IO;
using System.Windows;
using JBZUniversalTester.Models;
using JBZUniversalTester.Services;

namespace JBZUniversalTester.Views;

public partial class ProductionSettingsPage
{
    public event Func<ProductionSettingsPage, string, Task>? ConfigurationModelRequested;
    public SettingsAccessSession AccessSession => _accessSession;
    private int _configurationSwitchInProgress;
    private ProductModel? _requestedPart;
    public Task<ViewModels.ProductionSettingsViewModel> PrepareConfigurationModelAsync(string path)
    {
        var selected = _requestedPart;
        return Task.Run(() => selected is null ? _vm.CreateForConfigurationModel(path) : _vm.CreateForSelectedPart(selected));
    }

    private async void SelectConfigurationModel_Click(object sender, RoutedEventArgs e)
    {
        if (IsReleased || _modelEditor is not null || _saveInProgress != 0 || _batchPrintInProgress != 0 ||
            _vm.IsManualOperationRunning || Volatile.Read(ref _configurationSwitchInProgress) != 0) return;
        string root = _main?.Home.CatalogDirectory ??
            (Directory.Exists(Path.GetDirectoryName(_vm.DiscardModelPath)) ? Path.GetDirectoryName(_vm.DiscardModelPath)! : RuntimePaths.ItemDirectory);
        var picker = new ProductPickerWindow(root) { Owner = Window.GetWindow(this) };
        if (picker.ShowDialog() == true && picker.SelectedFilePath is string path)
        {
            try
            {
                var models = await Task.Run(() => new ThtModelParser().LoadAll(path));
                if (IsReleased) return;
                if (models.Count > 1)
                {
                    var parts = new PartSelectionWindow(models, _vm.ProfileModel?.SelectionKey ?? "")
                        { Owner = Window.GetWindow(this) };
                    if (parts.ShowDialog() != true || parts.SelectedModel is null) return;
                    _requestedPart = parts.SelectedModel;
                }
                else _requestedPart = models[0];
                await SelectConfigurationModelAsync(path);
            }
            catch (Exception ex)
            {
                AsyncFileLogService.Current.Error($"Settings Part selection: {ex}");
                if (!IsReleased) ShowMessage(ex.Message, "CHỌN PART", MessageBoxImage.Warning);
            }
            finally { _requestedPart = null; }
        }
    }

    public async Task<bool> SelectConfigurationModelAsync(string path, Func<bool?>? confirmUnsaved = null)
    {
        if (IsReleased || _modelEditor is not null || _saveInProgress != 0 || _batchPrintInProgress != 0 ||
            _vm.IsManualOperationRunning || Interlocked.CompareExchange(ref _configurationSwitchInProgress, 1, 0) != 0) return false;
        try
        {
            if ((_requestedPart is null || _requestedPart.SelectionKey == _vm.ProfileModel?.SelectionKey) &&
                !string.IsNullOrWhiteSpace(_vm.DiscardModelPath) &&
                string.Equals(Path.GetFullPath(path), Path.GetFullPath(_vm.DiscardModelPath), StringComparison.OrdinalIgnoreCase)) return true;
            if (!File.Exists(path)) throw new FileNotFoundException("Không tìm thấy file THT đã chọn.", path);
            CommitPendingEditorValues(); SyncCompatibilityFields();
            if (!string.Equals(_savedSettingsSnapshot, CaptureEditableSettingsSnapshot(), StringComparison.Ordinal))
            {
                bool? save = confirmUnsaved?.Invoke();
                if (confirmUnsaved is null) save = ConfirmSaveBeforeLeaving();
                if (save is null || save == true && !await PersistSettingsAsync()) return false;
            }
            var handlers = ConfigurationModelRequested;
            if (handlers is null) return false;
            SelectConfigurationModelButton.IsEnabled = false;
            IsEnabled = false;
            foreach (Func<ProductionSettingsPage, string, Task> handler in handlers.GetInvocationList())
                await handler(this, Path.GetFullPath(path));
            return true;
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Settings model selection failed: {ex}");
            if (!IsReleased) ShowMessage("Chưa mở được cấu hình mã hàng đã chọn. Kiểm tra file THT và thử lại.", "CHỌN MÃ CÀI ĐẶT", MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _configurationSwitchInProgress, 0);
            if (!IsReleased) { IsEnabled = true; SelectConfigurationModelButton.IsEnabled = true; }
        }
    }
}
