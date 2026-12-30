using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using JBZUniversalTester.ModelEditor.Models;
using JBZUniversalTester.ModelEditor.Pages;
using JBZUniversalTester.ModelEditor.Services;
using JBZUniversalTester.Views;
using ProductModel = JBZUniversalTester.Models.ProductModel;

namespace JBZUniversalTester.ModelEditor;

public partial class ThtEditorPage : UserControl
{
    private ModelDocument _document = new() { SourceFormat = "tht", Base = new() };
    private readonly DocumentChangeTracker _changes = new();
    private readonly BasePage _base = new();
    private ConnectorPage _connectors = null!;
    private PinPage _pins = null!;
    private LinePage _lines = null!;
    private ColorPage _colors = null!;
    private int _page;
    private long _tabGeneration;
    private bool _loading, _busy, _rebuild;
    private string? _hash;
    private Task _diskWork = Task.CompletedTask;
    public HashSet<string> SavedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasCatalogChanges { get; private set; }
    public event Func<Task>? RequestClose;
    public bool IsBusy => _busy;
    public string? ProtectedModelPath { get; set; }
    internal Func<string, bool>? ConfirmBlankThtOpen { get; set; }
    internal Func<SaveFileDialog, bool?>? ShowCopyDialog { get; set; }
    internal Func<PartSelectionWindow, bool?> ShowPartDialog { get; set; } = dialog => dialog.ShowDialog();
    public bool HasUnsavedChanges
    {
        get { Commit(); return _changes.HasChanges(_document); }
    }

    public ThtEditorPage()
    {
        InitializeComponent();
        // The editor owns its bindings; closing Settings must not rebind its entire tree.
        DataContext = this;
        // Keep the active filename visible even with a long directory path.
        PathText.Loaded += (_, _) => PathText.ScrollToHorizontalOffset(double.PositiveInfinity);
        PathText.TextChanged += (_, _) => PathText.ScrollToHorizontalOffset(double.PositiveInfinity);
        _base.Changed += DocumentChanged;
        _changes.Reset(_document); ShowPage(0);
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Save, async (_, _) => await SaveAsync()));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Save, Key.S, ModifierKeys.Control));
    }

    private void RefreshParts()
    {
        _loading = true;
        try
        {
            var rows = ThtFileService.ProductRowsForSave(_document);
            CopyButton.IsEnabled = _document.SourcePath is not null;
            PartPanel.Visibility = rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            var duplicates = rows.GroupBy(row => row[1], StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            PartCombo.ItemsSource = rows.Select((row, index) => new PartItem(index, row[1],
                duplicates.Contains(row[1]) ? $"{row[1]}  ·  {OptionLabel(row[5])}" : row[1])).ToArray();
            PartCombo.SelectedIndex = _document.SelectedPartIndex;
        }
        finally { _loading = false; }
    }

    // Keep equal part numbers independently selectable. Only the open list needs a disambiguator.
    private sealed record PartItem(int Index, string Number, string ListLabel)
    {
        public override string ToString() => Number;
    }

    private static string OptionLabel(string option) => string.IsNullOrWhiteSpace(option) ? "—" : option;

    private int? ChoosePart(ModelDocument document, string preferredPartKey = "")
    {
        // Use the editor's native rows, including pending edits and incomplete wiring.
        // Keep their exact order even when multiple rows have the same part number.
        var models = ThtFileService.ProductRowsForSave(document).Select(row => new ProductModel
        {
            PartNumber = row[1], Eco = row[2], Alc = row[3], ProductName = row[4], Option = row[5]
        }).ToArray();
        var dialog = new PartSelectionWindow(models, preferredPartKey)
        {
            Title = $"Chọn Part — {Path.GetFileName(document.SourcePath)}"
        };
        dialog.PartHeading.Text = "Chọn mã hàng cần chỉnh sửa";
        if (ReferenceEquals(document, _document)) dialog.PartList.SelectedIndex = document.SelectedPartIndex;
        if (Window.GetWindow(this) is { IsVisible: true } owner) dialog.Owner = owner;
        return ShowPartDialog(dialog) == true && dialog.PartList.SelectedIndex >= 0
            ? dialog.PartList.SelectedIndex : null;
    }

    private void ChoosePart_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _loading) return;
        try
        {
            if (_page == 0) Commit(); // Include pending Part metadata in the picker.
            if (ChoosePart(_document) is int index) PartCombo.SelectedIndex = index;
        }
        catch (Exception ex) { ShowError("Chưa chọn được Part", ex); }
    }

    private void Part_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _busy || PartCombo.SelectedIndex < 0 || PartCombo.SelectedIndex == _document.SelectedPartIndex) return;
        int previous = _document.SelectedPartIndex;
        try
        {
            Commit();
            ThtFileService.SelectPart(_document, PartCombo.SelectedIndex);
            ShowPage(_page);
            RefreshParts();
        }
        catch (Exception ex)
        {
            _loading = true; PartCombo.SelectedIndex = previous; _loading = false;
            ShowError("Chưa đổi được part", ex);
        }
    }

    private void DocumentChanged(object? sender, EventArgs e)
    {
        if (!_loading) { SaveButton.Tag = null; StatusText.Text = "Đã thay đổi — bấm LƯU THT để lưu."; }
    }

    private void EnsurePage(int page)
    {
        if (page == 1 && _connectors is null)
        {
            _connectors = new(); _connectors.Changed += DocumentChanged;
        }
        if (page == 2 && _pins is null)
        {
            _pins = new(); _pins.Changed += DocumentChanged;
            _pins.ConnectionsChanged += (_, _) => _rebuild = false;
            _pins.IoChanged += (_, _) => _rebuild = true;
        }
        if (page == 3 && _lines is null)
        {
            _lines = new(); _lines.Changed += DocumentChanged;
            _lines.ConnectionsChanged += (_, _) => _rebuild = true;
        }
        if (page == 4 && _colors is null)
        {
            _colors = new();
            _colors.ColorsChanged += (_, _) => _lines?.SetColors(_colors.CurrentColors);
        }
    }

    private void Commit()
    {
        switch (_page)
        {
            case 0: _document.Base = _base.ReadData(); break;
            case 1:
                var connectors = _connectors.ReadData(); ModelLogic.ValidateConnectors(connectors);
                bool changed = System.Text.Json.JsonSerializer.Serialize(connectors) != System.Text.Json.JsonSerializer.Serialize(_document.Connectors);
                _document.Connectors = connectors;
                if (changed) _document.Pins = ModelLogic.RegeneratePins(connectors, _document.Pins, _connectors.OriginalNames);
                break;
            case 2: _document.Pins = _pins.ReadData(); break;
            case 3:
                _document.Pins = _lines.ReadData();
                if (_lines.HasStructuralChanges) ModelLogic.UpdateConnectorLayout(_document.Connectors, _document.Pins);
                break;
        }
    }

    private void ShowPage(int page)
    {
        long started = Stopwatch.GetTimestamp();
        long generation = ++_tabGeneration;
        _loading = true;
        try
        {
            EnsurePage(page);
            _page = page;
            foreach (var nav in new[] { BaseNav, ConnectorNav, PinNav, LineNav, ColorNav })
                nav.IsChecked = int.Parse((string)nav.Tag) == page;
            switch (page)
            {
                case 0: _base.LoadData(_document.Base, showHints: _document.SourcePath is null); ContentHost.Content = _base; break;
                case 1: _connectors.LoadData(_document); ContentHost.Content = _connectors; break;
                case 2: _pins.LoadData(_document.Pins, _document.ThtState?.PinRows); ContentHost.Content = _pins; break;
                case 3: _lines.SetColors(_colors?.CurrentColors ?? new ColorStore().Load()); _lines.LoadPart(_document); ContentHost.Content = _lines; break;
                case 4: _colors.Reload(); ContentHost.Content = _colors; break;
            }
        }
        finally
        {
            _loading = false;
            JBZUniversalTester.Services.AsyncFileLogService.Current.Performance(
                $"THT_PERF phase=TAB_DATA tab={page} pins={_document.Pins.Count} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
            if (IsLoaded)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
                {
                    if (IsLoaded && generation == _tabGeneration)
                        JBZUniversalTester.Services.AsyncFileLogService.Current.Performance(
                            $"THT_PERF phase=TAB_READY tab={page} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
                }));
        }
    }

    public async Task OpenPathAsync(string path, string preferredPartKey = "")
    {
        if (_busy) return;
        long started = Stopwatch.GetTimestamp();
        _busy = true; IsEnabled = false; StatusText.Text = "Đang đọc THT...";
        try
        {
            var loading = Task.Run(() =>
            {
                var doc = ThtFileService.Load(path);
                ModelLogic.ValidateConnectors(doc.Connectors);
                ModelLogic.NormalizeHarnProgClip(doc.Pins);
                ModelLogic.ValidatePinsForEditing(doc.Connectors, doc.Pins);
                return (Doc: doc, Hash: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(doc.ThtState!.OriginalFileBytes)));
            });
            _diskWork = loading;
            var loaded = await loading;
            if (loaded.Doc.Pins.Count == 0 && !ConfirmOpenWithoutIo(path))
            {
                StatusText.Text = "Đã hủy mở THT chưa có I/O.";
                return;
            }
            if (loaded.Doc.ThtState!.ProductRows.Count > 1)
            {
                if (ChoosePart(loaded.Doc, preferredPartKey) is not int index)
                {
                    StatusText.Text = "Đã hủy chọn Part. Tài liệu đang sửa được giữ nguyên.";
                    return;
                }
                ThtFileService.SelectPart(loaded.Doc, index);
            }
            _document = loaded.Doc; _hash = loaded.Hash; _rebuild = false;
            SaveButton.Tag = null;
            _changes.MarkSaved(_document); PathText.Text = Path.GetFullPath(path); RefreshParts(); ShowPage(0);
            StatusText.Text = $"Đã mở {_document.Connectors.Count} connector, {_document.Pins.Count} chân. THT gốc được giữ nguyên đến khi Lưu.";
        }
        catch (Exception ex) { ShowError("Chưa mở được THT", ex); }
        finally
        {
            _busy = false; IsEnabled = true;
            JBZUniversalTester.Services.AsyncFileLogService.Current.Performance(
                $"THT_PERF phase=OPEN elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        }
    }

    private bool ConfirmOpenWithoutIo(string path)
    {
        string message = $"File {Path.GetFileName(path)} chưa có I/O được cấu hình. Bạn vẫn muốn mở để chỉnh sửa?";
        if (ConfirmBlankThtOpen is not null) return ConfirmBlankThtOpen(message);
        const string title = "THT CHƯA CÓ I/O";
        Window? owner = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        var answer = owner is { IsVisible: true }
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return answer == MessageBoxResult.Yes;
    }

    public Task<bool> SaveAsync() => SaveCoreAsync(copy: false);

    private string? ChooseCopyPath(string source)
    {
        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = "Đặt tên mới cho bản sao THT",
            InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(source))!,
            FileName = Path.GetFileNameWithoutExtension(source) + " - Copy.tht",
            Filter = "HarnProg THT (*.tht)|*.tht", DefaultExt = ".tht", AddExtension = true,
            OverwritePrompt = false
        };
        dialog.FileOk += (_, args) =>
        {
            try { IntegratedThtStore.ValidateCopyTarget(source, dialog.FileName); }
            catch (ValidationException ex)
            {
                args.Cancel = true;
                MessageBox.Show(ex.Message, "ĐẶT TÊN BẢN SAO", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        bool? accepted = ShowCopyDialog is null ? dialog.ShowDialog(owner) : ShowCopyDialog(dialog);
        return accepted == true ? dialog.FileName : null;
    }

    private async Task<bool> SaveCoreAsync(bool copy)
    {
        if (_busy) return false;
        try
        {
            string? target = _document.SourcePath;
            if (copy)
            {
                if (target is null) return false;
                target = ChooseCopyPath(target);
                if (target is null) return false;
            }
            Commit();
            _busy = true; IsEnabled = false; StatusText.Text = "Đang kiểm tra cấu hình THT...";
            var preparingDocument = _document.Clone();
            bool rebuild = _rebuild;
            var preparing = Task.Run(() =>
            {
                ModelLogic.ValidatePinsForEditing(preparingDocument.Connectors, preparingDocument.Pins);
                if (rebuild) ModelLogic.RebuildConnections(preparingDocument.Pins);
                ModelLogic.NormalizeHarnProgClip(preparingDocument.Pins);
                ModelLogic.ValidatePinsForSave(preparingDocument.Connectors, preparingDocument.Pins);
                return preparingDocument;
            });
            _diskWork = preparing;
            var prepared = await preparing;
            if (!copy)
            {
                _document = prepared;
                _rebuild = false;
            }
            if (target is null)
            {
                var dialog = new SaveFileDialog { Filter = "HarnProg THT (*.tht)|*.tht", DefaultExt = ".tht", FileName = _document.Base.Model, InitialDirectory = Directory.Exists(@"C:\ITEM") ? @"C:\ITEM" : null };
                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return false;
                target = dialog.FileName;
            }
            if (copy || _changes.HasUnsavedChanges(_document) || _document.SourcePath is null)
            {
                StatusText.Text = copy ? "Đang tạo bản sao THT..." : "Đang kiểm tra và lưu THT...";
                var snapshot = copy ? prepared : _document.Clone();
                string? expected = _hash;
                var saving = Task.Run(() =>
                {
                    var doc = copy ? IntegratedThtStore.SaveCopy(snapshot, target, expected)
                                   : IntegratedThtStore.Save(snapshot, target, expected);
                    return (Doc: doc, Hash: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(doc.ThtState!.OriginalFileBytes)));
                });
                _diskWork = saving;
                var saved = await saving;
                int selectedPart = _document.SelectedPartIndex;
                _document = saved.Doc;
                _rebuild = false;
                ThtFileService.SelectPart(_document, selectedPart);
                _hash = saved.Hash; _changes.MarkSaved(_document); RefreshParts();
                SavedPaths.Add(Path.GetFullPath(target)); HasCatalogChanges = true;
                PathText.Text = target; ShowPage(_page);
            }
            StatusText.Text = copy ? $"Đang sửa bản sao {Path.GetFileName(target)}. File gốc được giữ nguyên."
                                   : "ĐÃ LƯU THT — Bản sao trong ThtBackups được giữ sau khi thoát.";
            SaveButton.Tag = "Saved";
            return true;
        }
        catch (Exception ex) { ShowError(copy ? "Chưa sao chép được THT" : "Chưa lưu được THT", ex); return false; }
        finally { _busy = false; IsEnabled = true; }
    }

    public async Task<bool> ConfirmCloseAsync()
    {
        if (_busy) return false;
        try { if (!HasUnsavedChanges) return true; }
        catch (Exception ex) { ShowError("Dữ liệu chưa hợp lệ", ex); return false; }
        var choice = MessageBox.Show(Window.GetWindow(this), "Lưu các thay đổi THT trước khi rời trang?", "Cấu hình THT chưa lưu", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return choice == MessageBoxResult.No || choice == MessageBoxResult.Yes && await SaveAsync();
    }

    public async Task DrainDiskWorkAsync()
    {
        try { await _diskWork; }
        catch (Exception ex) { JBZUniversalTester.Services.AsyncFileLogService.Current.Error($"THT EDIT disk operation finished with error: {ex}"); }
    }

    private void ShowError(string title, Exception ex)
    {
        JBZUniversalTester.Services.AsyncFileLogService.Current.Error($"THT EDIT: {ex}");
        string message = ex is ValidationException or ThtFormatException or ThtExportException
            ? ex.Message : "Không thể đọc/ghi THT. Kiểm tra quyền truy cập, file đang bị khóa hoặc đã thay đổi, rồi mở lại đúng cặp THT và cấu hình Leak.";
        StatusText.Text = message;
        MessageBox.Show(Window.GetWindow(this), message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try { Commit(); ShowPage(int.Parse((string)((ToggleButton)sender).Tag)); }
        catch (Exception ex) { ShowPage(_page); ShowError("Dữ liệu chưa hợp lệ", ex); }
    }
    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string? currentDirectory = Path.GetDirectoryName(_document.SourcePath);
        string root = Directory.Exists(JBZUniversalTester.Services.RuntimePaths.ItemDirectory)
            ? JBZUniversalTester.Services.RuntimePaths.ItemDirectory
            : currentDirectory is not null && Directory.Exists(currentDirectory) ? currentDirectory : AppContext.BaseDirectory;
        var owner = Window.GetWindow(this);
        var picker = new JBZUniversalTester.Views.ProductPickerWindow(root) { Title = "Chọn mã hàng để sửa cấu hình THT" };
        if (owner is not null) picker.Owner = owner;
        string? selectedPath = null;
        if (picker.ShowDialog() == true) selectedPath = picker.SelectedFilePath;
        else if (picker.BrowseFileRequested)
        {
            var dialog = new OpenFileDialog { Filter = "HarnProg THT (*.tht)|*.tht", InitialDirectory = root };
            if (dialog.ShowDialog(owner) == true) selectedPath = dialog.FileName;
        }
        if (selectedPath is not null && await ConfirmCloseAsync()) await OpenPathAsync(selectedPath);
    }
    private async void New_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmCloseAsync()) return;
        _document = new() { SourceFormat = "tht", Base = new() };
        _hash = null; _rebuild = false; _changes.Reset(_document); RefreshParts(); ShowPage(0); PathText.Text = "THT mới";
    }
    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();
    private async void Copy_Click(object sender, RoutedEventArgs e) => await SaveCoreAsync(copy: true);
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _document.SourcePath is not string path) return;
        if (ProtectedModelPath is string active && string.Equals(Path.GetFullPath(active), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(Window.GetWindow(this), "Mã hàng này đang được nạp trên máy test. Hãy chọn mã hàng khác trước khi xóa.", "MÃ HÀNG ĐANG SỬ DỤNG", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(Window.GetWindow(this), $"Xóa mã hàng {Path.GetFileName(path)} khỏi thư mục hiện tại?\nBản gốc được giữ trong ThtBackups.", "XÁC NHẬN XÓA THT", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _busy = true; IsEnabled = false;
        try
        {
            string? hash = _hash;
            var deleting = Task.Run(() => IntegratedThtStore.Archive(path, hash));
            _diskWork = deleting; await deleting;
            SavedPaths.Remove(path);
            HasCatalogChanges = true;
            _document = new() { SourceFormat = "tht", Base = new() };
            _hash = null; _rebuild = false; _changes.Reset(_document); RefreshParts(); ShowPage(0); PathText.Text = "THT mới";
            StatusText.Text = "Đã chuyển file vào ThtBackups.";
        }
        catch (Exception ex) { ShowError("Chưa xóa được THT", ex); }
        finally { _busy = false; IsEnabled = true; }
    }
    private async void Back_Click(object sender, RoutedEventArgs e) { if (RequestClose is { } close) await close(); }
}
