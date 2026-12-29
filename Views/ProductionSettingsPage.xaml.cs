using System.IO;
using System.IO.Ports;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using JBZUniversalTester.Models;
using JBZUniversalTester.Services;
using JBZUniversalTester.ViewModels;

namespace JBZUniversalTester.Views;

/// <summary>
/// Trang Cài đặt được nhúng vào MainWindow, dùng chung host với Lịch sử.
/// </summary>
public partial class ProductionSettingsPage : UserControl
{
    // Keep the original 540-DIP column width readable without scaling text.
    private const double MinimumSettingsColumnWidth = 540;
    private int _settingsColumnCount = 3; // Matches the initial XAML grid; avoid a redundant full relayout.
    private readonly MainViewModel? _main;
    private readonly ProductionSettingsViewModel _vm;
    private string _savedSettingsSnapshot;
    private int _released;
    private int _portRefreshGeneration;
    private int _printerConnectionGeneration;
    private int _saveInProgress;
    private TaskCompletionSource? _saveCompletion;
    private Task? _manualCleanupTask;
    private readonly CancellationTokenSource _pageLifetime = new();
    private CancellationTokenSource? _printerSelectionCts;
    private int _batchPrintInProgress;
    private CancellationTokenSource? _batchPrintCts;
    private string? _labelPrintModelPath;
    private int _labelModelLoadGeneration;
    private int _bcwSummaryGeneration;
    internal Action<string, string, MessageBoxImage>? MessagePresenter { get; set; }
    private bool _printerPortSelectionInitialized;
    private bool _suppressPrinterPortSelection;
    private System.Windows.Threading.DispatcherTimer? _savedConfirmationTimer;
    private Task? _displayPreparationTask;
    private readonly bool _deferInitialLayout;
    private JBZUniversalTester.ModelEditor.ThtEditorPage? _modelEditor;

    public event Func<object?, EventArgs, Task>? SettingsSaved;
    public event EventHandler? RequestClose;
    public bool LastSaveChanged { get; private set; }
    private SettingsAccessSession _accessSession = SettingsAccessSession.Administrator;

    public void SetAccessSession(SettingsAccessSession access)
    {
        _accessSession = access;
        _vm.SetAccessSession(access);
        IoMasterConfiguration.IsEnabled = IoGeneralConfiguration.IsEnabled = access.Allows(SettingsPermission.Io);
        TestLanguageComboBox.IsEnabled = access.Allows(SettingsPermission.Io);
        RelaySettingsPanel.IsEnabled = ManualRelayControlsGrid.IsEnabled = access.Allows(SettingsPermission.Relay);
        WaterProofSettingsPanel.IsEnabled = access.Allows(SettingsPermission.Leak);
        WaterProofConfigurationBody.IsEnabled = !_vm.HasWaterProofConfigurationError;
        ResistanceSettingsPanel.IsEnabled = access.Allows(SettingsPermission.Resistance);
        LabelSettingsPanel.IsEnabled = access.Allows(SettingsPermission.Label);
        SettingsAccessRoleText.Text = access.IsAdmin ? "QUẢN TRỊ • Toàn quyền"
            : $"NGƯỜI VẬN HÀNH • {SettingsSecurityDialogs.Groups.Count(group => access.Allows(group.Permission))}/5 nhóm";
        ChangeAdminPasswordButton.Visibility = ManageSettingsPermissionsButton.Visibility =
            access.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        SaveSettingsButton.IsEnabled = access.IsAdmin || access.Permissions != SettingsPermission.None;
        EditThtButton.IsEnabled = access.IsAdmin;
    }

    private void ChangeAdminPassword_Click(object sender, RoutedEventArgs e)
    {
        if (!_accessSession.IsAdmin || IsReleased) return;
        SettingsSecurityDialogs.ChangePassword(Window.GetWindow(this), SettingsAccessService.Current, _accessSession);
    }

    private void ManageSettingsPermissions_Click(object sender, RoutedEventArgs e)
    {
        if (!_accessSession.IsAdmin || IsReleased) return;
        SettingsSecurityDialogs.Permissions(Window.GetWindow(this), SettingsAccessService.Current, _accessSession);
    }

    public ProductionSettingsPage()
        : this(null)
    {
    }

    public ProductionSettingsPage(MainViewModel? main)
        : this(main, new ProductionSettingsViewModel(main?.Test))
    {
    }

    public ProductionSettingsPage(
        MainViewModel? main,
        ProductionSettingsViewModel viewModel,
        bool deferInitialLayout = false,
        Func<string[]>? installedPrinters = null)
    {
        _main = main;
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _vm.ResetManualLabel();
        _deferInitialLayout = deferInitialLayout;
        _installedPrinters = installedPrinters ?? (() => System.Drawing.Printing.PrinterSettings.InstalledPrinters.Cast<string>().ToArray());
        long bamlStarted = Stopwatch.GetTimestamp();
        InitializeComponent();
        WaterProofConfigurationBody.IsEnabled = !_vm.HasWaterProofConfigurationError;
        AsyncFileLogService.Current.Performance(
            $"SETTINGS_PERF phase=VIEW_BAML elapsed_ms={Stopwatch.GetElapsedTime(bamlStarted).TotalMilliseconds:0.###}");
        if (_deferInitialLayout)
        {
            foreach (Border panel in SettingsPanels()) panel.Visibility = Visibility.Collapsed;
            SettingsScrollViewer.IsEnabled = false;
            SaveSettingsButton.IsEnabled = false;
        }
        SinglePrintLotTextBox.Text = _vm.Settings.LotNo.ToString(CultureInfo.InvariantCulture);
        _labelPrintModelPath = _vm.DiscardModelPath;
        if (!string.IsNullOrWhiteSpace(_labelPrintModelPath))
        {
            var current = new ProductFileEntry(System.IO.Path.GetFileNameWithoutExtension(_labelPrintModelPath),
                System.IO.Path.GetDirectoryName(_labelPrintModelPath) ?? string.Empty, _labelPrintModelPath);
            LabelPrintModelComboBox.ItemsSource = new[] { current };
            LabelPrintModelComboBox.SelectedItem = current;
        }
        BatchPrintDatePicker.SelectedDate = DateTime.Today;
        BatchPrintDatePicker.SelectedDateChanged += (_, _) => UpdateBcwPanel();
        BatchPrintStartLotTextBox.Text = "1";
        BatchPrintEndLotTextBox.Text = "1";
        DataContext = _vm;
        InitializePrinterTransport();
        InitializeComboBoxItems();
        ApplyLabelTemplatePhysicalSize(_vm.ManualLabel.TemplateType);
        SyncCompatibilityFields();
        _savedSettingsSnapshot = CaptureEditableSettingsSnapshot();
        Loaded += ProductionSettingsPage_Loaded;
    }

    private void SettingsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) ||
            e.ViewportWidthChange == 0 || e.ViewportWidth <= 0 || UnifiedSettingsGrid is null)
            return;

        int columns = Math.Clamp((int)(e.ViewportWidth / MinimumSettingsColumnWidth), 1, 3);
        if (columns == _settingsColumnCount)
            return;

        _settingsColumnCount = columns;
        UnifiedSettingsGrid.ColumnDefinitions.Clear();
        for (int column = 0; column < columns; column++)
            UnifiedSettingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        UnifiedSettingsGrid.RowDefinitions.Clear();
        for (int row = 0; row < (columns == 1 ? 4 : 2); row++)
            UnifiedSettingsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Border[] panels = [IoSettingsPanel, RelayLeakMainPanel, LabelSettingsPanel, ResistanceSettingsPanel];
        for (int index = 0; index < panels.Length; index++)
        {
            int column = columns == 3 ? Math.Min(index, 2) : index % columns;
            int row = columns == 3 ? (index == 3 ? 1 : 0) : index / columns;
            Grid.SetColumn(panels[index], column);
            Grid.SetRow(panels[index], row);
            Grid.SetRowSpan(panels[index], columns == 3 && index < 2 ? 2 : 1);
        }
    }

    private async void ProductionSettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= ProductionSettingsPage_Loaded;
        await System.Windows.Threading.Dispatcher.Yield(
            System.Windows.Threading.DispatcherPriority.ContextIdle);
        if (IsReleased || _modelEditor is not null)
            return;

        await PrepareForDisplayAsync();
        if (IsReleased)
            return;
        await Task.WhenAll(RefreshPortsAsync(), LoadLabelPrintModelsAsync());
        if (IsReleased)
            return;
        _printerPortSelectionInitialized = true;
    }

    private Border[] SettingsPanels() =>
        [IoSettingsPanel, RelayLeakMainPanel, LabelSettingsPanel, ResistanceSettingsPanel];

    public Task PrepareForDisplayAsync() =>
        _displayPreparationTask ??= PrepareForDisplayCoreAsync();

    private async Task PrepareForDisplayCoreAsync()
    {
        if (!_deferInitialLayout || IsReleased) return;
        long started = Stopwatch.GetTimestamp();
        foreach (Border panel in SettingsPanels())
        {
            // MainWindow prepares this disconnected page before attaching it.
            // Input/render work can run between batches without showing reflow.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (IsReleased || _modelEditor is not null) return;
            long panelStarted = Stopwatch.GetTimestamp();
            panel.Visibility = Visibility.Visible;
            UpdateLayout();
            AsyncFileLogService.Current.Performance(
                $"SETTINGS_PERF phase=OPEN_PANEL panel={panel.Name} elapsed_ms={Stopwatch.GetElapsedTime(panelStarted).TotalMilliseconds:0.###}");
        }
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        if (IsReleased) return;
        SettingsScrollViewer.IsEnabled = true;
        SaveSettingsButton.IsEnabled = _accessSession.IsAdmin || _accessSession.Permissions != SettingsPermission.None;
        UpdateLayout();
        AsyncFileLogService.Current.Performance(
            $"SETTINGS_PERF phase=OPEN_READY elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
    }

    public void ReleasePageResources()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;

        _batchPrintCts?.Cancel();
        _pageLifetime.Cancel();
        _printerSelectionCts?.Cancel();
        _printerSelectionCts?.Dispose();
        _pageLifetime.Dispose();
        _vm.RequestStopManualOperations(closing: true);
        if (_savedConfirmationTimer is not null)
        {
            _savedConfirmationTimer.Stop();
            _savedConfirmationTimer.Tick -= SavedConfirmationTimer_Tick;
            _savedConfirmationTimer = null;
        }
        Interlocked.Increment(ref _portRefreshGeneration);
        Interlocked.Increment(ref _printerConnectionGeneration);
        Interlocked.Increment(ref _labelModelLoadGeneration);
        Loaded -= ProductionSettingsPage_Loaded;
        // Detach the self-bound editor before clearing inherited Settings bindings.
        ModelEditorHost.Content = null;
        _modelEditor = null;
        DataContext = null;
        ConfigurationModelRequested = null;
        SettingsSaved = null;
        RequestClose = null;
    }

    private bool IsReleased => Volatile.Read(ref _released) != 0;

    private Window? HostWindow => Window.GetWindow(this) ?? Application.Current?.MainWindow;

    private void LearnDiscardIo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _accessSession.Demand(SettingsPermission.Io);
            _vm.ValidateDiscardModel();
            if (_main?.Test is not { } test || !test.IsBoardConnected || test.IsDeviceFault)
            {
                MessageBox.Show(HostWindow, TesterConnectionNotice.Message, "THÙNG HÀNG LỖI", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dialog = new DiscardContactLearningWindow(test, Math.Max(_vm.Settings.IoConfirm1, _vm.Settings.IoConfirmN));
            if (HostWindow is { } owner) dialog.Owner = owner;
            if (dialog.ShowDialog() == true && !IsReleased)
            {
                _vm.DiscardContactIo1Text = dialog.FirstIo.ToString(CultureInfo.InvariantCulture);
                _vm.DiscardContactIo2Text = dialog.SecondIo.ToString(CultureInfo.InvariantCulture);
                DiscardLearningResultText.Text = $"ĐÃ HỌC IO {dialog.FirstIo} / {dialog.SecondIo} cho {_vm.DiscardModelDisplay}. Bấm Lưu để ghi vào THT của mã này.";
            }
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"DISCARD LEARN: {ex}");
            MessageBox.Show(HostWindow, ex.Message, "CHƯA HỌC ĐƯỢC IO THÙNG LỖI", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ClearDiscardIo_Click(object sender, RoutedEventArgs e)
    {
        _accessSession.Demand(SettingsPermission.Io);
        _vm.DiscardContactIo1Text = _vm.DiscardContactIo2Text = string.Empty;
        DiscardLearningResultText.Text = $"Bấm Lưu để xóa cặp IO thùng lỗi khỏi {_vm.DiscardModelDisplay}.";
    }

    private void LabelTemplateTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        string templateType =
            (LabelTemplateTypeComboBox.SelectedValue as string) ??
            _vm.ManualLabel.TemplateType;
        ApplyLabelTemplatePhysicalSize(templateType);
        UpdateBcwPanel();
    }

    private void ApplyLabelTemplatePhysicalSize(string? templateType)
    {
        string normalized = LabelProfileResolver.NormalizeTemplateType(templateType);
        (int widthMm, int heightMm) = normalized switch
        {
            LabelSettings.SmallTemplate => (60, 25),
            LabelSettings.SmallQrTemplate => (60, 15),
            LabelSettings.BcwTemplate => (60, 15),
            _ => (90, 15)
        };

        _vm.ManualLabel.TemplateType = normalized;
        _vm.ManualLabel.WidthMm = widthMm;
        _vm.ManualLabel.HeightMm = heightMm;
    }

    private void InitializeComboBoxItems()
    {
        CardIoComboBox.ItemsSource = Enumerable
            .Range(1, BoardCapacity.MaxExpansionCardCount)
            .Select(n => new CardIoOption(
                n,
                n.ToString()))
            .ToArray();
        StartCardComboBox.ItemsSource = Enumerable
            .Range(1, BoardCapacity.MaxExpansionCardCount)
            .ToArray();

        if (_vm.Settings.ExpansionCardCount <= 0)
        {
            _vm.Settings.ExpansionCardCount =
                BoardIoDecoder.ExpansionCardCountFromScanCards(_vm.Settings.CardCount);
        }

        _vm.Settings.ExpansionCardCount = Math.Clamp(
            _vm.Settings.ExpansionCardCount,
            1,
            BoardCapacity.MaxExpansionCardCount);
        _vm.Settings.StartCardNumber = Math.Clamp(
            _vm.Settings.StartCardNumber,
            1,
            BoardCapacity.MaxExpansionCardCount);

        BoardCapacity capacity = BoardCapacity.FromSettings(_vm.Settings);
        _vm.Settings.CardCount = capacity.ScanCardCount;
        RefreshTotalIoCapacity();

        IoConfirm1ComboBox.ItemsSource = Enumerable.Range(0, 128).ToArray();
        IoConfirmNComboBox.ItemsSource = Enumerable.Range(0, 32).ToArray();
        RelayWiringModeComboBox.ItemsSource = new[]
        {
            new RelayWiringOption(0, "R2 MARK → R1 JIG • FAIL R1"),
            new RelayWiringOption(1, "R1 MARK → R2 JIG • FAIL R2")
        };
    }

    private void CardIoComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RefreshTotalIoCapacity();

    private void RefreshTotalIoCapacity()
    {
        if (TotalIoCapacityText is null)
            return;

        int count = CardIoComboBox?.SelectedValue is int selected
            ? selected
            : _vm.Settings.ExpansionCardCount;
        count = Math.Clamp(count, 1, BoardCapacity.MaxExpansionCardCount);
        int start = StartCardComboBox?.SelectedItem is int selectedStart
            ? selectedStart
            : _vm.Settings.StartCardNumber;
        start = Math.Clamp(start, 1, BoardCapacity.MaxExpansionCardCount);
        int end = start + count - 1;
        TotalIoCapacityText.Text = end <= BoardCapacity.MaxExpansionCardCount
            ? $"{count * BoardCapacity.IoPerExpansionCard} IO • card {start}-{end}"
            : $"VƯỢT GIỚI HẠN CARD {BoardCapacity.MaxExpansionCardCount}";
    }

    private async void RefreshPrinterPorts_Click(object sender, RoutedEventArgs e) =>
        await RefreshPortsAsync();

    private async void PrinterComComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_printerPortSelectionInitialized || _suppressPrinterPortSelection || IsReleased ||
            PrinterComComboBox.SelectedItem is null)
            return;

        int generation = Interlocked.Increment(ref _printerConnectionGeneration);
        _printerSelectionCts?.Cancel();
        _printerSelectionCts?.Dispose();
        _printerSelectionCts = CancellationTokenSource.CreateLinkedTokenSource(_pageLifetime.Token);
        CancellationToken selectionToken = _printerSelectionCts.Token;
        try
        {
            string portName = PrinterComComboBox.SelectedValue as string ?? string.Empty;
            if (_useWindowsLabelPrinter)
            {
                _vm.ManualLabel.PrinterName = _lastWindowsPrinter = portName;
                _vm.ManualLabel.PrinterCom = string.Empty;
            }
            else
            {
                _vm.ManualLabel.PrinterCom = _lastPrinterCom = portName;
                _vm.ManualLabel.PrinterName = string.Empty;
            }
            _vm.ManualLabel.RawDestination = string.Empty;
            // Kết nối thử là side effect tức thời; file cấu hình chỉ được
            // ghi qua pipeline chung khi người dùng rời trang Cài đặt.

            if (_main is null)
                return;

            if (string.IsNullOrWhiteSpace(portName))
            {
                await _main.Test.DisconnectLabelPrinterAsync(selectionToken);
                return;
            }

            LabelPrinterConnectionResult result =
                await _main.Test.ConnectLabelPrinterAsync(_vm.ManualLabel, selectionToken);
            if (!result.Connected &&
                !IsReleased &&
                generation == Volatile.Read(ref _printerConnectionGeneration))
            {
                AsyncFileLogService.Current.Error(
                    $"Automatic label printer selection failed on {portName}: {result.Message}");
            }
        }
        catch (OperationCanceledException) when (selectionToken.IsCancellationRequested)
        {
            // A newer selection or closing the page superseded this connection.
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Automatic label printer selection failed: {ex}");
        }
    }

    private async void EditLabelTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Control button) button.IsEnabled = false;
        try
        {
            if (_vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate)
            {
                await EditBuiltInLabelTemplateAsync();
                return;
            }
            string configured = _vm.ManualLabel.TemplatePath?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                string path = ResolveConfiguredLabelTemplatePath();
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return;
            }

            await EditBuiltInLabelTemplateAsync();
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Open label template editor failed: {ex}");
            if (IsReleased) return;
            ShowMessage("Chưa mở được mẫu tem. Vui lòng thử lại.", "CHỈNH TEM", MessageBoxImage.Warning);
        }
        finally
        {
            if (!IsReleased && sender is Control buttonToEnable) buttonToEnable.IsEnabled = true;
        }
    }

    private async Task EditBuiltInLabelTemplateAsync()
    {
        string templateType = LabelProfileResolver.NormalizeTemplateType(_vm.ManualLabel.TemplateType);
        string reference = BuiltInLabelTemplateStore.ReferenceFor(templateType);
        LabelSettings labelSettings = JsonSerializer.Deserialize<LabelSettings>(JsonSerializer.Serialize(_vm.ManualLabel))!;
        var templates = await Task.Run(() => (
            Default: BuiltInLabelTemplateStore.Load(reference),
            Saved: BuiltInLabelTemplateStore.LoadOverride(labelSettings, templateType)), _pageLifetime.Token);
        if (IsReleased) return;
        string defaultTemplate = templates.Default;
        string savedOverride = templates.Saved;

        var editor = new Window
        {
            Title = $"CHỈNH TEM {templateType}",
            Owner = HostWindow,
            Width = 900,
            Height = 680,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Manual,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        DialogViewport.Attach(editor);
        ThemePalette.Apply(editor);
        var layout = new Grid { Margin = new Thickness(12) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var note = new TextBlock
        {
            Text = "Mẫu chỉnh sửa dùng chung cho mọi mã hàng sử dụng loại tem này. Bấm ÁP DỤNG rồi LƯU CÀI ĐẶT để lưu thay đổi. Dùng KHÔI PHỤC MẶC ĐỊNH để bỏ bản tùy chỉnh." +
                (templateType == LabelSettings.BcwTemplate ?
                    "\nBCW: chỉnh vị trí, font và kích thước bằng EPL. Giữ {PART_NUMBER}, {BCW_POSITION}, {BCW_QR}; không dùng lệnh lưu/xóa form." : ""),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(note, 0);
        layout.Children.Add(note);

        var textBox = new TextBox
        {
            Text = string.IsNullOrEmpty(savedOverride) ? defaultTemplate : savedOverride,
            AcceptsReturn = true,
            AcceptsTab = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 14
        };
        Grid.SetRow(textBox, 1);
        layout.Children.Add(textBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var resetButton = new Button { Content = "KHÔI PHỤC MẶC ĐỊNH", MinWidth = 170, Margin = new Thickness(4) };
        var cancelButton = new Button { Content = "HỦY", MinWidth = 90, Margin = new Thickness(4), IsCancel = true };
        var saveButton = new Button { Content = "ÁP DỤNG", MinWidth = 110, Margin = new Thickness(4), IsDefault = true };
        resetButton.Click += (_, _) => textBox.Text = defaultTemplate;
        cancelButton.Click += (_, _) => editor.DialogResult = false;
        saveButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(textBox.Text))
            {
                MessageBox.Show(editor, "Mẫu tem không được để trống.", "CHỈNH TEM", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (templateType == LabelSettings.BcwTemplate)
            {
                try { BcwLabelService.ValidateTemplate(textBox.Text); }
                catch (InvalidDataException ex)
                {
                    MessageBox.Show(editor, ex.Message, "CHỈNH TEM BCW", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            editor.DialogResult = true;
        };
        buttons.Children.Add(resetButton);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(saveButton);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        editor.Content = layout;

        if (editor.ShowDialog() != true)
            return;

        bool isDefault = string.Equals(textBox.Text.ReplaceLineEndings("\n"),
            defaultTemplate.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        _vm.ApplySharedLabelTemplate(templateType, isDefault ? null : textBox.Text);
        SetSaveStatus("Đã áp dụng mẫu tem. Bấm LƯU CÀI ĐẶT để giữ tọa độ.", error: false);
    }

    private async void PreviewLabel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Control button) button.IsEnabled = false;
        try
        {
            long? lotNo = TryReadSinglePrintLot();
            if (lotNo is null)
                return;

            // Preview và Print cùng đi qua LabelPrintRequest.Capture(). Vì vậy dữ liệu,
            // template và payload ở đây chính là payload mà pipeline in thật sử dụng.
            if (BatchPrintDatePicker.SelectedDate is not DateTime previewDate)
            {
                ShowMessage("Chọn ngày in lô hợp lệ để xem trước.", "XEM TRƯỚC", MessageBoxImage.Warning);
                return;
            }
            LabelPrintRequest request = await BuildSettingsLabelRequestAsync("PREVIEW", lotNo, batchDate: previewDate);
            if (IsReleased) return;
            ShowLabelPreviewWindow(request);
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Label preview failed: {ex}");
            if (IsReleased) return;
            ShowMessage(
                "Chưa tạo được lệnh in tem. Vui lòng kiểm tra mẫu tem/THT.",
                "XEM TRƯỚC TEM",
                MessageBoxImage.Warning);
        }
        finally
        {
            if (!IsReleased && sender is Control buttonToEnable) buttonToEnable.IsEnabled = true;
        }
    }

    private void ShowLabelPreviewWindow(LabelPrintRequest request)
    {
        var previewWindow = new Window
        {
            Title = $"XEM TRƯỚC TEM • {request.Profile.Id}",
            Owner = HostWindow,
            Width = 1120,
            Height = 720,
            MinWidth = 760,
            MinHeight = 500,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White
        };

        DialogViewport.Attach(previewWindow);
        ThemePalette.Apply(previewWindow);
        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel();
        title.Children.Add(new TextBlock
        {
            Text = $"{request.Profile.Id}  •  LOT {request.Data.LotNo}",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = ThemePalette.Brush("BrandBlue")
        });
        title.Children.Add(new TextBlock
        {
            Text = $"Kích thước tem thật: {request.WidthMm} × {request.HeightMm} mm  •  " +
                   $"Payload: {LabelProfileResolver.DetectLanguage(request.Payload)}  •  " +
                   $"Máy in: {(string.IsNullOrWhiteSpace(request.Printer) ? "CHƯA CHỌN" : request.Printer)}",
            Margin = new Thickness(0, 3, 0, 0),
            Foreground = ThemePalette.Brush("TextMuted"),
            FontSize = 12
        });
        header.Children.Add(title);

        var fidelity = new Border
        {
            Background = ThemePalette.Brush("AccentTint"),
            BorderBrush = ThemePalette.Brush("AccentTintBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 6, 10, 6),
            Child = new TextBlock
            {
                Text = "CÙNG PAYLOAD VỚI ĐƯỜNG IN",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = ThemePalette.Brush("BrandBlue")
            }
        };
        Grid.SetColumn(fidelity, 1);
        header.Children.Add(fidelity);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var tabs = new TabControl();
        var visualTab = new TabItem { Header = "TEM THỰC TẾ" };
        var commandTab = new TabItem { Header = "LỆNH IN GỐC" };

        var visualHost = new Grid
        {
            Background = ThemePalette.Brush("ButtonNeutralBackground"),
            Margin = new Thickness(2)
        };
        visualHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        visualHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        FrameworkElement labelVisual = BuildLabelPreviewVisual(request);
        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.Both,
            Margin = new Thickness(24),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = labelVisual
        };
        visualHost.Children.Add(viewbox);

        var note = new TextBlock
        {
            Margin = new Thickness(14, 0, 14, 12),
            Text = (request.Profile.Id == LabelSettings.BcwTemplate ? "BCW dùng ngày in lô đã chọn. Serial được cấp khi gửi và giữ nguyên khi in lại. " : "") +
                   "Preview dựng từ chính payload EPL/ZPL đã render và đúng tỷ lệ kích thước tem vật lý. " +
                   "TEM_BE_QRCODE được hiển thị dưới dạng QR Code (3 finder ở ba góc), không phải Data Matrix. " +
                   "Font raster/module cuối cùng có thể chênh nhẹ vì do firmware máy in tạo; dùng ‘IN THỬ ĐÚNG BẢN NÀY’ để kiểm chứng vật lý.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemePalette.Brush("TextMuted"),
            FontSize = 11.5
        };
        Grid.SetRow(note, 1);
        visualHost.Children.Add(note);
        visualTab.Content = visualHost;

        commandTab.Content = new TextBox
        {
            Text = request.Payload,
            IsReadOnly = true,
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            Margin = new Thickness(6)
        };

        tabs.Items.Add(visualTab);
        tabs.Items.Add(commandTab);
        Grid.SetRow(tabs, 1);
        root.Children.Add(tabs);

        var footer = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var snapshotText = new TextBlock
        {
            Text = $"Part: {request.Data.PartNumber}   •   Barcode: {request.Data.Barcode}",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemePalette.Brush("TextMuted"),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        footer.Children.Add(snapshotText);

        var printButton = new Button
        {
            Content = request.Profile.Id == LabelSettings.BcwTemplate ? "IN BCW (CẤP SERIAL)" : "IN THỬ ĐÚNG BẢN NÀY",
            MinWidth = 190,
            Height = 34,
            Margin = new Thickness(8, 0, 8, 0),
            FontWeight = FontWeights.Bold
        };
        Grid.SetColumn(printButton, 1);
        printButton.Click += async (_, _) =>
        {
            if (_main is null)
            {
                MessageBox.Show(
                    previewWindow,
                    "Trang Cài đặt chưa được nối với chương trình chính.",
                    "IN THỬ TEM",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            printButton.IsEnabled = false;
            try
            {
                LabelPrintTransportResult result = await _main.Test.PrintSettingsLabelAsync(request);
                if (!IsReleased && request.Profile.Id == LabelSettings.BcwTemplate) UpdateBcwPanel();
                MessageBox.Show(
                    previewWindow,
                    result.Printed
                    ? result.EffectiveRequest is { } bcw ? $"Đã gửi BCW: {bcw.Data.Barcode}. Serial BCW được ghi nhận; LOT/sản lượng không đổi."
                        : "Đã in đúng snapshot đang xem. Không tăng LOT hoặc sản lượng."
                        : "Chưa in được tem. Hãy kiểm tra cổng COM/cáp máy in.",
                    "IN THỬ TEM",
                    MessageBoxButton.OK,
                    result.Printed ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                AsyncFileLogService.Current.Error($"Preview snapshot test print failed: {ex}");
                MessageBox.Show(
                    previewWindow,
                    "Chưa in được snapshot đang xem. Hãy kiểm tra kết nối máy in.",
                    "IN THỬ TEM",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                printButton.IsEnabled = true;
            }
        };
        footer.Children.Add(printButton);

        var closeButton = new Button
        {
            Content = "ĐÓNG",
            MinWidth = 100,
            Height = 34,
            IsCancel = true
        };
        Grid.SetColumn(closeButton, 2);
        closeButton.Click += (_, _) => previewWindow.Close();
        footer.Children.Add(closeButton);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        previewWindow.Content = root;
        previewWindow.ShowDialog();
    }

    private static FrameworkElement BuildLabelPreviewVisual(LabelPrintRequest request)
    {
        const double dotsPerMm = 8.0; // máy in tem 203 dpi ≈ 8 dots/mm
        double logicalWidth = Math.Max(160, request.WidthMm * dotsPerMm);
        double logicalHeight = Math.Max(80, request.HeightMm * dotsPerMm);

        var canvas = new Canvas
        {
            Width = logicalWidth,
            Height = logicalHeight,
            Background = Brushes.White,
            ClipToBounds = true
        };

        LabelPrintMode language = LabelProfileResolver.DetectLanguage(request.Payload);
        bool rendered = language switch
        {
            LabelPrintMode.RawZpl => RenderZplPreview(canvas, request.Payload),
            LabelPrintMode.RawEpl => RenderEplPreview(canvas, request),
            _ => RenderEplPreview(canvas, request) || RenderZplPreview(canvas, request.Payload)
        };

        if (!rendered)
        {
            canvas.Children.Add(new TextBlock
            {
                Text = "Không nhận diện được lệnh đồ họa của template này.\nXem tab LỆNH IN GỐC để đối chiếu payload.",
                Margin = new Thickness(18),
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold
            });
        }

        return new Border
        {
            Background = Brushes.White,
            BorderBrush = Brushes.Black,
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(2),
            Child = canvas,
            SnapsToDevicePixels = true
        };
    }

    private static bool RenderEplPreview(Canvas canvas, LabelPrintRequest request)
    {
        string payload = request.Payload;
        string[] lines = payload.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        // Built-in TEM_BE_SQDZ/TEM_BE_QRCODE were authored against the full printer-head
        // coordinate space. Their physical 60 mm label starts about 180 dots
        // from the head origin (the verified QR form even carries the legacy
        // X180..620 layout reference). Preview must translate that printer-head
        // X coordinate back to the physical label's left edge. The print payload
        // itself is NOT modified.
        string templateType = LabelProfileResolver.NormalizeTemplateType(
            string.IsNullOrWhiteSpace(request.Profile.Id) ? request.FormatName : request.Profile.Id);
        double labelOriginX = templateType is LabelSettings.SmallTemplate or LabelSettings.SmallQrTemplate
            ? 180d
            : 0d;

        // EPL R command offsets the reference point. Respect it in the preview.
        double referenceX = 0d;
        double referenceY = 0d;
        foreach (string rawReference in lines)
        {
            Match reference = Regex.Match(
                rawReference.Trim(),
                @"^(?:N)?R(?<x>-?\d+),(?<y>-?\d+)$",
                RegexOptions.CultureInvariant);
            if (!reference.Success)
                continue;

            referenceX = ParseDouble(reference.Groups["x"].Value);
            referenceY = ParseDouble(reference.Groups["y"].Value);
            break;
        }

        double PhysicalX(double printerX) => printerX + referenceX - labelOriginX;
        double PhysicalY(double printerY) => printerY + referenceY;
        var variableOrder = new List<string>();
        foreach (string raw in lines)
        {
            Match variable = Regex.Match(raw.Trim(), @"^V(?<id>\d{2}),", RegexOptions.CultureInvariant);
            if (variable.Success)
            {
                string id = "V" + variable.Groups["id"].Value;
                if (!variableOrder.Contains(id, StringComparer.Ordinal))
                    variableOrder.Add(id);
            }
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        int dataMarker = Array.FindIndex(lines, line => line.Trim() == "?");
        if (dataMarker >= 0)
        {
            int valueIndex = 0;
            for (int index = dataMarker + 1; index < lines.Length && valueIndex < variableOrder.Count; index++)
            {
                string value = lines[index].TrimEnd('\r');
                if (value.StartsWith("P", StringComparison.OrdinalIgnoreCase) &&
                    value.Length <= 4)
                {
                    break;
                }

                values[variableOrder[valueIndex++]] = value;
            }
        }

        bool rendered = false;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("'", StringComparison.Ordinal))
                continue;

            Match text = Regex.Match(
                line,
                @"^A(?<x>-?\d+),(?<y>-?\d+),(?<rot>\d+),(?<font>\d+),(?<hm>\d+),(?<vm>\d+),(?<rev>[NR]),(?<data>.+)$",
                RegexOptions.CultureInvariant);
            if (text.Success)
            {
                double x = PhysicalX(ParseDouble(text.Groups["x"].Value));
                double y = PhysicalY(ParseDouble(text.Groups["y"].Value));
                int font = ParseInt(text.Groups["font"].Value, 1);
                int hm = Math.Max(1, ParseInt(text.Groups["hm"].Value, 1));
                int vm = Math.Max(1, ParseInt(text.Groups["vm"].Value, 1));
                int rotation = ParseInt(text.Groups["rot"].Value, 0) * 90;
                string value = ResolveEplExpression(text.Groups["data"].Value, values);

                var block = new TextBlock
                {
                    Text = value,
                    FontFamily = new FontFamily("Arial"),
                    FontSize = (font <= 1 ? 11 : 15) * vm,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = text.Groups["rev"].Value == "R" ? Brushes.White : Brushes.Black,
                    Background = text.Groups["rev"].Value == "R" ? Brushes.Black : Brushes.Transparent,
                    Padding = new Thickness(0),
                    RenderTransformOrigin = new Point(0, 0)
                };
                if (hm > 1)
                    block.LayoutTransform = new ScaleTransform(hm, 1);
                if (rotation != 0)
                    block.RenderTransform = new RotateTransform(rotation);
                Canvas.SetLeft(block, x);
                Canvas.SetTop(block, y);
                canvas.Children.Add(block);
                rendered = true;
                continue;
            }

            Match matrix = Regex.Match(
                line,
                @"^b(?<x>-?\d+),(?<y>-?\d+),(?<kind>[A-Za-z0-9]+),(?<size>[^,]+),(?<data>.+)$",
                RegexOptions.CultureInvariant);
            if (matrix.Success)
            {
                double x = PhysicalX(ParseDouble(matrix.Groups["x"].Value));
                double y = PhysicalY(ParseDouble(matrix.Groups["y"].Value));
                string kind = matrix.Groups["kind"].Value.ToUpperInvariant();
                string value = ResolveEplExpression(matrix.Groups["data"].Value, values);
                int module = ExtractFirstInteger(matrix.Groups["size"].Value, 3);
                double size = kind == "Q"
                    ? Math.Clamp(30 + module * 22, 78, 126)
                    : Math.Clamp(34 + module * 14, 68, 112);
                if (kind == "Q")
                    DrawQrPlaceholder(canvas, x, y, size, value);
                else
                    DrawDataMatrixPlaceholder(canvas, x, y, size, value);
                rendered = true;
                continue;
            }

            Match box = Regex.Match(
                line,
                @"^X(?<x1>\d+),(?<y1>\d+),(?<t>\d+),(?<x2>\d+),(?<y2>\d+)$",
                RegexOptions.CultureInvariant);
            if (box.Success)
            {
                double x1 = PhysicalX(ParseDouble(box.Groups["x1"].Value));
                double y1 = PhysicalY(ParseDouble(box.Groups["y1"].Value));
                double x2 = PhysicalX(ParseDouble(box.Groups["x2"].Value));
                double y2 = PhysicalY(ParseDouble(box.Groups["y2"].Value));
                var rect = new Rectangle
                {
                    Width = Math.Max(1, x2 - x1),
                    Height = Math.Max(1, y2 - y1),
                    Stroke = Brushes.Black,
                    StrokeThickness = Math.Max(1, ParseDouble(box.Groups["t"].Value))
                };
                Canvas.SetLeft(rect, x1);
                Canvas.SetTop(rect, y1);
                canvas.Children.Add(rect);
                rendered = true;
            }
        }

        return rendered;
    }

    private static bool RenderZplPreview(Canvas canvas, string payload)
    {
        if (!payload.Contains("^XA", StringComparison.OrdinalIgnoreCase))
            return false;

        bool rendered = false;
        MatchCollection fields = Regex.Matches(
            payload,
            @"\^(?:FO|FT)(?<x>\d+),(?<y>\d+)(?<body>.*?)(?=\^(?:FO|FT)|\^XZ)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        foreach (Match field in fields)
        {
            double x = ParseDouble(field.Groups["x"].Value);
            double y = ParseDouble(field.Groups["y"].Value);
            string body = field.Groups["body"].Value;
            Match data = Regex.Match(body, @"\^FD(?<data>.*?)\^FS", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            string value = data.Success ? data.Groups["data"].Value.Replace("\\&", "\n", StringComparison.Ordinal) : string.Empty;

            bool isQr = body.Contains("^BQ", StringComparison.OrdinalIgnoreCase);
            bool isDataMatrix = body.Contains("^BX", StringComparison.OrdinalIgnoreCase);
            bool isLinearBarcode = body.Contains("^BC", StringComparison.OrdinalIgnoreCase);
            if (isQr)
            {
                DrawQrPlaceholder(canvas, x, y, 104, value);
                rendered = true;
                continue;
            }
            if (isDataMatrix)
            {
                DrawDataMatrixPlaceholder(canvas, x, y, 100, value);
                rendered = true;
                continue;
            }
            if (isLinearBarcode)
            {
                DrawLinearBarcodePlaceholder(canvas, x, y, 120, 58, value);
                rendered = true;
                continue;
            }

            Match graphicBox = Regex.Match(body, @"\^GB(?<w>\d+),(?<h>\d+),(?<t>\d+)", RegexOptions.IgnoreCase);
            if (graphicBox.Success)
            {
                var rect = new Rectangle
                {
                    Width = ParseDouble(graphicBox.Groups["w"].Value),
                    Height = ParseDouble(graphicBox.Groups["h"].Value),
                    Stroke = Brushes.Black,
                    StrokeThickness = Math.Max(1, ParseDouble(graphicBox.Groups["t"].Value))
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                canvas.Children.Add(rect);
                rendered = true;
            }

            if (value.Length > 0)
            {
                Match font = Regex.Match(body, @"\^A[^,]*,(?<h>\d+),(?<w>\d+)", RegexOptions.IgnoreCase);
                double fontSize = font.Success ? Math.Clamp(ParseDouble(font.Groups["h"].Value) * 0.78, 9, 42) : 15;
                var block = new TextBlock
                {
                    Text = value,
                    FontFamily = new FontFamily("Arial"),
                    FontSize = fontSize,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.Black
                };
                Canvas.SetLeft(block, x);
                Canvas.SetTop(block, y);
                canvas.Children.Add(block);
                rendered = true;
            }
        }

        return rendered;
    }

    private static string ResolveEplExpression(
        string expression,
        IReadOnlyDictionary<string, string> variables)
    {
        string resolved = Regex.Replace(
            expression,
            @"V\d{2}",
            match => variables.TryGetValue(match.Value, out string? value) ? value : match.Value,
            RegexOptions.CultureInvariant);
        return resolved.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static void DrawQrPlaceholder(
        Canvas canvas,
        double x,
        double y,
        double size,
        string value)
    {
        // Preview QR rõ ràng: quiet zone 4 module + 3 finder chuẩn ở ba góc.
        // Payload in thật vẫn là lệnh EPL kind=Q; đây chỉ là raster mô phỏng UI.
        const int dataModules = 29;
        const int quiet = 4;
        const int modules = dataModules + quiet * 2;
        double moduleSize = size / modules;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty));

        var background = new Rectangle
        {
            Width = size,
            Height = size,
            Fill = Brushes.White,
            Stroke = Brushes.Black,
            StrokeThickness = 0.8
        };
        Canvas.SetLeft(background, x);
        Canvas.SetTop(background, y);
        canvas.Children.Add(background);

        bool InFinder(int row, int col, int r0, int c0)
        {
            int r = row - r0;
            int c = col - c0;
            if (r < 0 || r >= 7 || c < 0 || c >= 7)
                return false;
            return r == 0 || r == 6 || c == 0 || c == 6 ||
                   (r >= 2 && r <= 4 && c >= 2 && c <= 4);
        }

        bool IsFinderOrSeparator(int row, int col)
        {
            int[] starts = [quiet, quiet + dataModules - 7];
            if (InFinder(row, col, starts[0], starts[0]) ||
                InFinder(row, col, starts[0], starts[1]) ||
                InFinder(row, col, starts[1], starts[0]))
                return true;

            bool Around(int r0, int c0) =>
                row >= r0 - 1 && row <= r0 + 7 &&
                col >= c0 - 1 && col <= c0 + 7;
            return Around(starts[0], starts[0]) ||
                   Around(starts[0], starts[1]) ||
                   Around(starts[1], starts[0]);
        }

        bool IsBlack(int row, int col)
        {
            if (row < quiet || col < quiet || row >= modules - quiet || col >= modules - quiet)
                return false;

            int top = quiet;
            int right = quiet + dataModules - 7;
            if (InFinder(row, col, top, top) ||
                InFinder(row, col, top, right) ||
                InFinder(row, col, right, top))
                return true;

            if (IsFinderOrSeparator(row, col))
                return false;

            // Timing pattern làm hình nhận diện là QR thay vì Data Matrix.
            if (row == quiet + 6 && col >= quiet + 8 && col < right - 1)
                return col % 2 == 0;
            if (col == quiet + 6 && row >= quiet + 8 && row < right - 1)
                return row % 2 == 0;

            int bitIndex = (row - quiet) * dataModules + (col - quiet);
            return (hash[(bitIndex / 8) % hash.Length] & (1 << (bitIndex % 8))) != 0;
        }

        for (int row = 0; row < modules; row++)
        {
            for (int col = 0; col < modules; col++)
            {
                if (!IsBlack(row, col))
                    continue;

                var pixel = new Rectangle
                {
                    Width = moduleSize + 0.12,
                    Height = moduleSize + 0.12,
                    Fill = Brushes.Black,
                    StrokeThickness = 0
                };
                Canvas.SetLeft(pixel, x + col * moduleSize);
                Canvas.SetTop(pixel, y + row * moduleSize);
                canvas.Children.Add(pixel);
            }
        }
    }

    private static void DrawDataMatrixPlaceholder(
        Canvas canvas,
        double x,
        double y,
        double size,
        string value)
    {
        const int modules = 20;
        double moduleSize = size / modules;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty));

        var background = new Rectangle
        {
            Width = size,
            Height = size,
            Fill = Brushes.White,
            Stroke = Brushes.Black,
            StrokeThickness = 1
        };
        Canvas.SetLeft(background, x);
        Canvas.SetTop(background, y);
        canvas.Children.Add(background);

        for (int row = 0; row < modules; row++)
        {
            for (int col = 0; col < modules; col++)
            {
                bool border = col == 0 || row == modules - 1 ||
                              (row == 0 && col % 2 == 0) ||
                              (col == modules - 1 && row % 2 == 0);
                int bitIndex = row * modules + col;
                bool hashBit = (hash[(bitIndex / 8) % hash.Length] & (1 << (bitIndex % 8))) != 0;
                if (!border && !hashBit)
                    continue;

                var pixel = new Rectangle
                {
                    Width = moduleSize + 0.12,
                    Height = moduleSize + 0.12,
                    Fill = Brushes.Black,
                    StrokeThickness = 0
                };
                Canvas.SetLeft(pixel, x + col * moduleSize);
                Canvas.SetTop(pixel, y + row * moduleSize);
                canvas.Children.Add(pixel);
            }
        }
    }

    private static void DrawLinearBarcodePlaceholder(
        Canvas canvas,
        double x,
        double y,
        double width,
        double height,
        string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty));
        double cursor = x;
        for (int index = 0; index < 80 && cursor < x + width; index++)
        {
            bool black = (hash[index % hash.Length] & (1 << (index % 8))) != 0;
            double barWidth = index % 3 == 0 ? 2.4 : 1.2;
            if (black)
            {
                var bar = new Rectangle
                {
                    Width = barWidth,
                    Height = height,
                    Fill = Brushes.Black,
                    StrokeThickness = 0
                };
                Canvas.SetLeft(bar, cursor);
                Canvas.SetTop(bar, y);
                canvas.Children.Add(bar);
            }
            cursor += barWidth + 0.8;
        }
    }

    private static int ExtractFirstInteger(string value, int fallback)
    {
        Match match = Regex.Match(value ?? string.Empty, @"\d+", RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : fallback;
    }

    private static int ParseInt(string value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : fallback;

    private static double ParseDouble(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : 0d;

    private async void RefreshLabelPrintModels_Click(object sender, RoutedEventArgs e) =>
        await LoadLabelPrintModelsAsync();

    private async Task LoadLabelPrintModelsAsync()
    {
        if (Volatile.Read(ref _batchPrintInProgress) != 0 || IsReleased) return;
        int generation = Interlocked.Increment(ref _labelModelLoadGeneration);
        LabelPrintModelButton.IsEnabled = false;
        try
        {
            string? currentDirectory = System.IO.Path.GetDirectoryName(_labelPrintModelPath ?? string.Empty);
            string root = Directory.Exists(@"C:\Item") ? @"C:\Item" :
                !string.IsNullOrWhiteSpace(currentDirectory) && Directory.Exists(currentDirectory)
                    ? currentDirectory : AppContext.BaseDirectory;
            ProductFileCatalogResult catalog = await Task.Run(() => ProductFileCatalog.Read(root));
            if (IsReleased || generation != Volatile.Read(ref _labelModelLoadGeneration) ||
                Volatile.Read(ref _batchPrintInProgress) != 0) return;
            foreach (string error in catalog.Errors)
                AsyncFileLogService.Current.Error($"LABEL PRODUCT CATALOG: {error}");
            var files = catalog.Files.ToList();
            if (!string.IsNullOrWhiteSpace(_labelPrintModelPath) && File.Exists(_labelPrintModelPath) &&
                !files.Any(file => string.Equals(file.FullPath, _labelPrintModelPath, StringComparison.OrdinalIgnoreCase)))
                files.Add(new ProductFileEntry(System.IO.Path.GetFileNameWithoutExtension(_labelPrintModelPath),
                    System.IO.Path.GetDirectoryName(_labelPrintModelPath) ?? string.Empty, _labelPrintModelPath));
            var selected = files.FirstOrDefault(file => string.Equals(
                file.FullPath, _labelPrintModelPath, StringComparison.OrdinalIgnoreCase));
            LabelPrintModelComboBox.ItemsSource = files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(file => file.FullPath, StringComparer.OrdinalIgnoreCase).ToArray();
            LabelPrintModelComboBox.SelectedItem = selected;
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Load label print model list failed: {ex}");
            if (!IsReleased)
                ShowMessage("Không đọc được danh sách mã hàng: " + ex.Message, "MÃ HÀNG IN TEM", MessageBoxImage.Warning);
        }
        finally
        {
            if (!IsReleased && generation == Volatile.Read(ref _labelModelLoadGeneration))
                LabelPrintModelButton.IsEnabled = Volatile.Read(ref _batchPrintInProgress) == 0;
        }
    }

    private void LabelPrintModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Volatile.Read(ref _batchPrintInProgress) != 0 ||
            LabelPrintModelComboBox.SelectedItem is not ProductFileEntry file) return;
        _labelPrintModelPath = file.FullPath;
        LabelPrintModelComboBox.ToolTip = file.FullPath;
        _labelPartsLoadTask = LoadLabelPrintPartsAsync(file.FullPath);
        UpdateBcwPanel();
    }

    private string ResolveLabelPrintModelPath() =>
        _labelPrintModelPath?.Trim() ?? _vm.DiscardModelPath?.Trim() ?? string.Empty;

    private void UpdateBcwPanel()
    {
        if (BcwSettingsPanel is null) return;
        bool bcw = _vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate;
        BcwSettingsPanel.Visibility = BcwDetailsPanel.Visibility = bcw ? Visibility.Visible : Visibility.Hidden;
        SingleLotPanel.Visibility = BatchLotPanel.Visibility = bcw ? Visibility.Hidden : Visibility.Visible;
        if (bcw) _bcwSummaryTask = UpdateBcwInfoAsync();
    }

    private void BcwInput_Changed(object sender, TextChangedEventArgs e) =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(UpdateBcwPanel));
    private void BcwPosition_Changed(object sender, SelectionChangedEventArgs e) =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(UpdateBcwPanel));

    private async Task UpdateBcwInfoAsync()
    {
        int generation = ++_bcwSummaryGeneration;
        try
        {
            await _labelPartsLoadTask;
            if (IsReleased || generation != _bcwSummaryGeneration) return;
            string path = ResolveLabelPrintModelPath();
            var choice = LabelPrintPartComboBox.SelectedItem as LabelPartChoice;
            var settings = new LabelSettings { TemplateType = LabelSettings.BcwTemplate,
                BcwVehicleCode = _vm.ManualLabel.BcwVehicleCode, BcwPosition = _vm.ManualLabel.BcwPosition };
            if (BatchPrintDatePicker.SelectedDate is not DateTime selectedDate)
            {
                BcwInfoText.Text = "Chọn ngày in lô hợp lệ.";
                return;
            }
            string summary = await Task.Run(() =>
            {
                ProductModel model = LoadSelectedLabelModel(path, choice);
                DateTime now = selectedDate.Date;
                var request = LabelPrintRequest.Capture(new TestHistoryRecord { Finished = now }, model, settings);
                long serial = new BcwSerialStore().Peek(now, request.Data);
                string qr = BcwLabelService.Qr(now, request.Data, serial);
                return $"{selectedDate:dd/MM/yyyy} | Serial: {serial:D5} | QR: {qr} | Part: {model.PartNumber} | ECO: {model.Eco} | ALC: {model.Alc}";
            }, _pageLifetime.Token);
            if (!IsReleased && generation == _bcwSummaryGeneration) BcwInfoText.Text = summary;
        }
        catch (OperationCanceledException) when (_pageLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsReleased && generation == _bcwSummaryGeneration) BcwInfoText.Text = ex.Message;
        }
    }

    private async void BcwReprint_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Control button) button.IsEnabled = false;
        try
        {
            if (_main is null) return;
            var store = new BcwSerialStore();
            if (BatchPrintDatePicker.SelectedDate is not DateTime selectedDate)
                throw new InvalidOperationException("Chọn ngày in lô để tìm tem đã lưu.");
            var selected = await BuildSettingsLabelRequestAsync("REPRINT", batchDate: selectedDate);
            var saved = await Task.Run(() => store.LatestFor(selectedDate, selected.Data), _pageLifetime.Token);
            if (IsReleased) return;
            if (saved is null)
            {
                ShowMessage("Không có tem BCW đã lưu cho Part, vị trí và ngày đã chọn.", "IN LẠI BCW", MessageBoxImage.Warning);
                return;
            }
            if (MessageBox.Show(HostWindow, $"BCW: {saved.Data.PartNumber}\nQR: {saved.Data.Barcode}\nGửi lại đúng tem này? Hãy kiểm tra tem tại máy in trước để tránh in trùng.",
                "IN LẠI BCW", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var settings = _vm.ManualLabel;
            var request = saved with { PrinterCom = settings.PrinterCom, PrinterName = settings.PrinterName,
                RawDestination = settings.RawDestination, BaudRate = settings.BaudRate, WriteTimeoutMs = settings.WriteTimeoutMs };
            var result = await _main.Test.PrintSettingsLabelAsync(request, explicitBcwReprint: true);
            ShowMessage(result.Message, "IN LẠI BCW", result.Printed ? MessageBoxImage.Information : MessageBoxImage.Warning);
            await UpdateBcwInfoAsync();
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"BCW reprint: {ex}");
            if (IsReleased) return;
            ShowMessage("Không thể đọc hoặc gửi lại tem BCW đã lưu. Hãy kiểm tra dữ liệu tem, cổng COM và kết nối máy in rồi thử lại.",
                "IN LẠI BCW", MessageBoxImage.Warning);
        }
        finally
        {
            if (!IsReleased && sender is Control buttonToEnable) buttonToEnable.IsEnabled = true;
        }
    }

    private static long MinimumBatchPrintLot(string templateType) =>
        LabelProfileResolver.NormalizeTemplateType(templateType) == LabelSettings.SmallQrTemplate ? 1 : 0;

    private static bool IsValidBatchPrintRange(long firstLot, long lastLot, string templateType) =>
        firstLot >= MinimumBatchPrintLot(templateType) && lastLot >= firstLot &&
        lastLot - firstLot < int.MaxValue &&
        (LabelProfileResolver.NormalizeTemplateType(templateType) != LabelSettings.SmallQrTemplate ||
         lastLot < 2000 || firstLot > 2000); // 2000 prints 0000, crossing it can repeat 0001–0999.

    private async void TestPrintLabel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Control button) button.IsEnabled = false;
        try
        {
            long? lotNo = TryReadSinglePrintLot();
            if (lotNo is null)
                return;

            if (BatchPrintDatePicker.SelectedDate is not DateTime printDate)
            {
                ShowMessage("Chọn ngày in lô hợp lệ để in thử.", "IN THỬ TEM", MessageBoxImage.Warning);
                return;
            }
            LabelPrintRequest request = await BuildSettingsLabelRequestAsync("TEST-PRINT", lotNo, batchDate: printDate);
            if (IsReleased) return;

            if (_main is null)
                throw new InvalidOperationException("Trang Cài đặt chưa được nối với chương trình chính.");

            LabelPrintTransportResult result = await _main.Test.PrintSettingsLabelAsync(request);
            ShowMessage(
                result.Printed
                    ? result.EffectiveRequest is { } bcw ? $"Đã gửi BCW: {bcw.Data.Barcode}. Không tăng LOT Production hoặc sản lượng."
                        : $"Đã gửi tem LOTNO {request.Data.LotNo}. Không tăng LOT Production hoặc sản lượng."
                    : "Chưa in thử được tem. Hãy rút/cắm lại cáp và chọn lại cổng COM.",
                "IN THỬ TEM",
                result.Printed ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (request.Profile.Id == LabelSettings.BcwTemplate) await UpdateBcwInfoAsync();
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Test label print failed: {ex}");
            if (IsReleased) return;
            ShowMessage(
                _vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate ? ex.Message :
                "Chưa in thử được tem. Hãy rút/cắm lại cáp và chọn lại cổng COM.",
                "IN THỬ TEM",
                MessageBoxImage.Warning);
        }
        finally
        {
            if (!IsReleased && sender is Control buttonToEnable) buttonToEnable.IsEnabled = true;
        }
    }

    private long? TryReadSinglePrintLot()
    {
        if (_vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate) return 1;
        if (!long.TryParse(SinglePrintLotTextBox.Text, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out long lot) || lot < 0)
        {
            ShowMessage("LOT in thử phải là số nguyên từ 0 trở lên.",
                "LOT IN TEM", MessageBoxImage.Warning);
            return null;
        }

        if (_vm.ManualLabel.TemplateType == LabelSettings.SmallQrTemplate && lot is 0 or 2000)
        {
            ShowMessage("Tem bé QR không dùng số 0000. Chọn LOT khác.", "LOT IN TEM", MessageBoxImage.Warning);
            return null;
        }
        return lot;
    }

    private void BatchDate_Invalid(object sender, DatePickerDateValidationErrorEventArgs e)
    {
        BatchPrintDatePicker.SelectedDate = null;
    }

    private async void BatchPrintLabel_Click(object sender, RoutedEventArgs e)
    {
        if (Interlocked.Exchange(ref _batchPrintInProgress, 1) != 0)
            return;

        CancellationTokenSource? batchCts = null;
        bool stopped = false;
        bool disconnectSucceeded = true;
        int printed = 0;
        try
        {
            if (BatchPrintDatePicker.SelectedDate is not DateTime batchDate)
            {
                ShowMessage("Vui lòng chọn ngày in lô hợp lệ.", "IN HÀNG LOẠT", MessageBoxImage.Warning);
                return;
            }
            if ((_vm.ManualLabel.TemplateType is LabelSettings.SmallTemplate or LabelSettings.LargeSqdzTemplate)
                && batchDate.Year is < 2010 or > 2035)
            {
                ShowMessage("Tem SQDZ chỉ hỗ trợ năm 2010 đến 2035.", "IN HÀNG LOẠT", MessageBoxImage.Warning);
                return;
            }
            bool bcwBatch = _vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate;
            string startInput = bcwBatch ? "1" : BatchPrintStartLotTextBox.Text;
            string endInput = bcwBatch ? BcwQuantityTextBox.Text : BatchPrintEndLotTextBox.Text;
            if (!long.TryParse(
                    startInput,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long firstLot) || firstLot < MinimumBatchPrintLot(_vm.ManualLabel.TemplateType) ||
                !long.TryParse(
                    endInput,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long lastLot) || !IsValidBatchPrintRange(firstLot, lastLot, _vm.ManualLabel.TemplateType))
            {
                ShowMessage(
                    _vm.ManualLabel.TemplateType == LabelSettings.SmallQrTemplate &&
                    firstLot is >= 1 and <= 999 && long.TryParse(endInput, out long end) && end >= firstLot + 2000
                        ? $"Trùng mã QR của LOT {firstLot} và {firstLot + 2000}. Hãy chọn lại dải LOT." :
                    _vm.ManualLabel.TemplateType == LabelSettings.SmallQrTemplate &&
                    firstLot is >= 1 and <= 2000 && long.TryParse(endInput, out long upper) && upper >= 2000
                        ? "LOT 2000 tạo số QR 0000. Chọn dải kết thúc trước 2000 hoặc bắt đầu từ 2001." :
                    bcwBatch ? "Nhập số lượng tem BCW là số nguyên từ 1 trở lên." :
                        $"Nhập LOT bắt đầu và kết thúc hợp lệ (từ {MinimumBatchPrintLot(_vm.ManualLabel.TemplateType)} trở lên, LOT kết thúc không nhỏ hơn LOT bắt đầu).",
                    "IN HÀNG LOẠT",
                    MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(
                    BatchPrintDelayMsComboBox.SelectedValue as string,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int delayMs))
            {
                ShowMessage(
                    "Chọn Delay giữa hai tem từ 500 đến 2000 ms.",
                    "IN HÀNG LOẠT",
                    MessageBoxImage.Warning);
                return;
            }

            if (_main is null)
                throw new InvalidOperationException("Trang Cài đặt chưa được nối với chương trình chính.");

            CommitPendingEditorValues();
            string thtPath = ResolveLabelPrintModelPath();
            int quantity = checked((int)(lastLot - firstLot + 1L));
            long? completedLot = null;
            LabelPrintTransportResult? lastResult = null;
            batchCts = CancellationTokenSource.CreateLinkedTokenSource(_pageLifetime.Token);
            _batchPrintCts = batchCts;
            LabelPrintModelComboBox.IsEnabled = false;
            LabelPrintModelButton.IsEnabled = false;
            BatchPrintDatePicker.IsEnabled = false;
            BatchPrintLabelButton.IsEnabled = false;
            BatchStopPrintButton.IsEnabled = true;
            await _labelPartsLoadTask;
            var partChoice = LabelPrintPartComboBox.SelectedItem as LabelPartChoice;
            LabelPrintPartComboBox.IsEnabled = false;
            LabelSettings batchLabelSettings = JsonSerializer.Deserialize<LabelSettings>(JsonSerializer.Serialize(_vm.ManualLabel))!;
            ProductModel model = await Task.Run(() => LoadSelectedLabelModel(thtPath, partChoice), batchCts.Token);
            batchCts.Token.ThrowIfCancellationRequested();

            for (int index = 0; index < quantity; index++)
            {
                if (IsReleased)
                    return;
                batchCts.Token.ThrowIfCancellationRequested();

                long lot = firstLot + index;
                LabelPrintRequest request = await BuildSettingsLabelRequestAsync(
                    "BATCH-PRINT",
                    lot,
                    model, batchCts.Token, batchLabelSettings, batchDate);
                batchCts.Token.ThrowIfCancellationRequested();
                lastResult = await _main.Test.PrintSettingsLabelAsync(request, batchCts.Token);
                if (!lastResult.Printed)
                    break;

                printed++;
                completedLot = lot;
                if (index + 1 < quantity)
                    await Task.Delay(delayMs, batchCts.Token);
            }

            if (batchCts.IsCancellationRequested)
                stopped = true;
            else
            {
                bool allPrinted = printed == quantity;
                ShowMessage(
                    allPrinted
                        ? bcwBatch ? $"Đã gửi {quantity} tem BCW. QR cuối: {lastResult?.EffectiveRequest?.Data.Barcode}. LOT Production và sản lượng không đổi."
                            : $"Đã gửi {quantity} tem, LOTNO từ {firstLot} đến {lastLot}. LOT Production, Tổng/PASS/FAIL và lịch sử test không thay đổi."
                        : $"Đã gửi {printed}/{quantity} tem. LOTNO cuối đã gửi: {(completedLot?.ToString(CultureInfo.InvariantCulture) ?? "chưa có")}. " +
                          (lastResult?.Message ?? "Hãy kiểm tra kết nối và cổng máy in."),
                    "IN HÀNG LOẠT",
                    allPrinted ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
        }
        catch (Exception ex) when (batchCts?.IsCancellationRequested == true)
        {
            AsyncFileLogService.Current.Application($"Batch label print stopped: {ex}");
            stopped = true;
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Batch label print failed: {ex}");
            ShowMessage(
                _vm.ManualLabel.TemplateType == LabelSettings.BcwTemplate ? ex.Message :
                "Chưa in hàng loạt được. Hãy kiểm tra kết nối và cổng máy in.",
                "IN HÀNG LOẠT",
                MessageBoxImage.Warning);
        }
        finally
        {
            if (batchCts?.IsCancellationRequested == true && _main is not null)
            {
                try
                {
                    await _main.Test.DisconnectLabelPrinterAsync();
                }
                catch (Exception ex)
                {
                    disconnectSucceeded = false;
                    AsyncFileLogService.Current.Error($"Close label printer after batch stop failed: {ex}");
                }
            }

            _batchPrintCts = null;
            batchCts?.Dispose();
            if (LabelPrintModelComboBox is not null)
                LabelPrintModelComboBox.IsEnabled = true;
            if (LabelPrintPartComboBox is not null)
                LabelPrintPartComboBox.IsEnabled = true;
            if (LabelPrintModelButton is not null)
                LabelPrintModelButton.IsEnabled = true;
            BatchPrintDatePicker.IsEnabled = true;
            if (BatchPrintLabelButton is not null)
                BatchPrintLabelButton.IsEnabled = true;
            if (BatchStopPrintButton is not null)
                BatchStopPrintButton.IsEnabled = false;
            Volatile.Write(ref _batchPrintInProgress, 0);
            if (!IsReleased && batchCts is not null) UpdateBcwPanel();
        }

        if (stopped && !IsReleased)
            ShowMessage(
                disconnectSucceeded
                    ? $"Đã dừng in sau {printed} tem và đóng kết nối COM máy in."
                    : $"Đã dừng gửi lệnh sau {printed} tem nhưng chưa đóng được COM máy in; kiểm tra cổng in.",
                "DỪNG IN HÀNG LOẠT",
                disconnectSucceeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BatchStopPrint_Click(object sender, RoutedEventArgs e)
    {
        BatchStopPrintButton.IsEnabled = false;
        _batchPrintCts?.Cancel();
    }

    private async Task<LabelPrintRequest> BuildSettingsLabelRequestAsync(
        string purpose, long? lotNo = null, ProductModel? loadedModel = null,
        CancellationToken? cancellationToken = null, LabelSettings? frozenLabelSettings = null, DateTime? batchDate = null)
    {
        await _labelPartsLoadTask;
        var partChoice = LabelPrintPartComboBox.SelectedItem as LabelPartChoice;
        // Snapshot editor values before leaving Dispatcher; workers never read live controls/settings.
        ApplyLabelTemplatePhysicalSize(_vm.ManualLabel.TemplateType);
        string thtPath = ResolveLabelPrintModelPath();
        long lot = Math.Max(0, lotNo ?? _vm.Settings.LotNo);
        LabelSettings labelSettings = JsonSerializer.Deserialize<LabelSettings>(
            JsonSerializer.Serialize(frozenLabelSettings ?? _vm.ManualLabel))!;
        labelSettings.PreferSelectedTemplate = true;
        CancellationToken token = cancellationToken ?? _pageLifetime.Token;
        return await Task.Run(() => BuildSettingsLabelRequest(purpose, lot,
            loadedModel ?? LoadSelectedLabelModel(thtPath, partChoice), thtPath, labelSettings, batchDate), token);
    }

    private LabelPrintRequest BuildSettingsLabelRequest(
        string purpose,
        long lotNo,
        ProductModel? loadedModel,
        string thtPath,
        LabelSettings labelSettings, DateTime? batchDate)
    {
        if (string.IsNullOrWhiteSpace(thtPath) || !File.Exists(thtPath))
            throw new FileNotFoundException("Chưa có file THT hiện tại để dựng dữ liệu tem.", thtPath);

        ProductModel model = loadedModel ?? LoadSelectedLabelModel(thtPath, null);
        DateTime now = DateTime.Now;
        DateTime labelTime = batchDate?.Date.Add(now.TimeOfDay) ?? now;
        var history = new TestHistoryRecord
        {
            Finished = labelTime,
            PartName = model.ProductName,
            PartNumber = model.PartNumber,
            Eco = model.Eco,
            Nco = model.Nco,
            Alc = model.Alc,
            LotNo = Math.Max(0, lotNo),
            ModelName = model.ModelName,
            ModelFile = model.SourcePath,
            CycleId = purpose + "-" + Math.Max(0, lotNo) + "-" +
                      now.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")
        };
        LabelPrintRequest request = LabelPrintRequest.Capture(history, model, labelSettings);
        if (request.Profile.Id == LabelSettings.BcwTemplate)
        {
            // The print gate allocates the serial transactionally. Only a preview
            // needs an additional SQLite lookup before submitting a job.
            if (purpose != "PREVIEW") return request with { BatchPrintDate = batchDate };
            long sequence = new BcwSerialStore().Peek(labelTime, request.Data);
            request = BcwLabelService.Bind(request, labelTime, sequence) with { BatchPrintDate = batchDate };
        }
        return request;
    }

    private string ResolveConfiguredLabelTemplatePath()
    {
        string configured = _vm.ManualLabel.TemplatePath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException("Template tích hợp phải được chỉnh bằng trình soạn thảo trong ứng dụng.");

        string path = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(configured)
            ? configured
            : System.IO.Path.Combine(AppContext.BaseDirectory, configured));
        if (!File.Exists(path))
            throw new FileNotFoundException("Không tìm thấy file template label.", path);
        return path;
    }

    private async Task RefreshPortsAsync()
    {
        int generation = Interlocked.Increment(ref _portRefreshGeneration);
        try
        {
            string[] ports = await Task.Run(() => SerialPort.GetPortNames()
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(GetComPortNumber)
                .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToArray());

            if (IsReleased || generation != Volatile.Read(ref _portRefreshGeneration))
                return;

            string savedPort = (_useWindowsLabelPrinter ? _vm.ManualLabel.PrinterName : _vm.ManualLabel.PrinterCom)?.Trim() ?? string.Empty;
            string[] printerTargets = ports;
            if (_useWindowsLabelPrinter)
            {
                try { printerTargets = (await Task.Run(_installedPrinters)).Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray(); }
                catch (Exception ex)
                {
                    printerTargets = [];
                    AsyncFileLogService.Current.Error($"Windows printer enumeration failed: {ex}");
                }
                if (IsReleased || generation != Volatile.Read(ref _portRefreshGeneration)) return;
            }
            List<ComPortOption> options = printerTargets
                .Select(x => new ComPortOption(x, x))
                .ToList();
            if (!string.IsNullOrWhiteSpace(savedPort) &&
                !options.Any(option => string.Equals(option.PortName, savedPort, StringComparison.OrdinalIgnoreCase)))
                options.Add(new ComPortOption(savedPort, savedPort));

            _suppressPrinterPortSelection = true;
            try
            {
                PrinterComComboBox.ItemsSource = options;
                PrinterComComboBox.SelectedItem = options.FirstOrDefault(option =>
                    string.Equals(option.PortName, savedPort, StringComparison.OrdinalIgnoreCase));
                // A missing port must not silently erase the saved configuration.
                PrinterComComboBox.ToolTip = !string.IsNullOrWhiteSpace(savedPort) &&
                    !printerTargets.Contains(savedPort, StringComparer.OrdinalIgnoreCase)
                    ? $"Máy in/cổng {savedPort} đã lưu hiện chưa được phát hiện. Kiểm tra kết nối/driver rồi bấm QUÉT."
                    : _useWindowsLabelPrinter ? "Máy in Windows USB: chọn đúng tên hàng đợi đã cài trong Windows. Máy phải nhận EPL/ESim tương ứng mẫu tem."
                    : "Chọn cổng COM của máy in tem.";
            }
            finally
            {
                _suppressPrinterPortSelection = false;
            }

            string savedWaterProofPort = _vm.Settings.WaterProofMachine.PortName?.Trim() ?? string.Empty;
            WaterProofComComboBox.ItemsSource = ports;
            WaterProofComComboBox.Text = savedWaterProofPort;
        }
        catch (Exception ex)
        {
            if (IsReleased || generation != Volatile.Read(ref _portRefreshGeneration))
                return;

            _suppressPrinterPortSelection = true;
            try
            {
                string savedPort = (_useWindowsLabelPrinter ? _vm.ManualLabel.PrinterName : _vm.ManualLabel.PrinterCom) ?? string.Empty;
                PrinterComComboBox.ItemsSource = string.IsNullOrWhiteSpace(savedPort)
                    ? Array.Empty<ComPortOption>() : new[] { new ComPortOption(savedPort, savedPort) };
                PrinterComComboBox.SelectedValue = savedPort;
                PrinterComComboBox.ToolTip = "Chưa quét được máy in/cổng COM. Hãy bấm QUÉT để thử lại.";
            }
            finally
            {
                _suppressPrinterPortSelection = false;
            }
            WaterProofComComboBox.ItemsSource = Array.Empty<string>();
            AsyncFileLogService.Current.Error($"COM port enumeration failed: {ex}");
            ShowMessage(
                "Chưa đọc được danh sách cổng kết nối. Vui lòng thử lại.",
                "Cổng COM",
                MessageBoxImage.Warning);
        }
    }

    private async void RefreshWaterProofPorts_Click(object sender, RoutedEventArgs e) =>
        await RefreshPortsAsync();

    private static int GetComPortNumber(string portName)
    {
        Match m = Regex.Match(portName, @"^COM(\d+)$", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out int number)
            ? number
            : int.MaxValue;
    }

    private void CommitPendingEditorValues()
    {
        CommitPendingEditorValues(this);
    }

    private static void CommitPendingEditorValues(DependencyObject parent)
    {
        switch (parent)
        {
            case TextBox textBox:
                textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                break;
            case ComboBox comboBox:
                if (comboBox.Name == nameof(PrinterComComboBox) && comboBox.SelectedItem is null)
                    break;
                comboBox.GetBindingExpression(Selector.SelectedValueProperty)?.UpdateSource();
                comboBox.GetBindingExpression(Selector.SelectedItemProperty)?.UpdateSource();
                comboBox.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
                break;
            case ToggleButton toggleButton:
                toggleButton.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateSource();
                break;
        }

        int childCount = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < childCount; index++)
            CommitPendingEditorValues(System.Windows.Media.VisualTreeHelper.GetChild(parent, index));
    }

    private static bool HasEditorValidationErrors(DependencyObject parent)
    {
        if (Validation.GetHasError(parent))
            return true;

        int childCount = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < childCount; index++)
        {
            if (HasEditorValidationErrors(System.Windows.Media.VisualTreeHelper.GetChild(parent, index)))
                return true;
        }

        return false;
    }

    private async Task RefreshSavedEditorValuesAsync()
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(this);
        int visited = 0;
        while (pending.Count > 0)
        {
            DependencyObject parent = pending.Pop();
            // Settings normalization can change plain DTO properties without a
            // PropertyChanged notification. Reflect saved values back into editors
            // so the next UpdateSource cannot restore their pre-save text.
            switch (parent)
            {
                case TextBox textBox:
                    textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                    break;
                case ComboBox comboBox:
                    if (comboBox.Name == nameof(PrinterComComboBox) && comboBox.SelectedItem is null)
                        break;
                    comboBox.GetBindingExpression(Selector.SelectedValueProperty)?.UpdateTarget();
                    comboBox.GetBindingExpression(Selector.SelectedItemProperty)?.UpdateTarget();
                    comboBox.GetBindingExpression(ComboBox.TextProperty)?.UpdateTarget();
                    break;
                case ToggleButton toggleButton:
                    toggleButton.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
                    break;
            }

            int childCount = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int index = 0; index < childCount; index++)
                pending.Push(System.Windows.Media.VisualTreeHelper.GetChild(parent, index));
            if (++visited % 32 == 0)
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (IsReleased) return;
            }
        }
    }

    private void SyncCompatibilityFields()
    {
        BoardCapacity capacity = BoardCapacity.FromSettings(_vm.Settings);
        _vm.Settings.CardCount = capacity.ScanCardCount;
        _vm.Settings.StampDelay =
            $"{_vm.Settings.Relay1JigPulseMs},{_vm.Settings.Relay2MarkingPulseMs}";
    }

    private async Task NotifySettingsSavedAsync()
    {
        Func<object?, EventArgs, Task>? handlers = SettingsSaved;
        if (handlers is null)
            return;

        foreach (Delegate subscriber in handlers.GetInvocationList())
            await ((Func<object?, EventArgs, Task>)subscriber)(this, EventArgs.Empty);
    }

    public void ShowSavedConfirmation()
    {
        if (IsReleased)
            return;

        if (_savedConfirmationTimer is null)
        {
            _savedConfirmationTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _savedConfirmationTimer.Tick += SavedConfirmationTimer_Tick;
        }

        _savedConfirmationTimer.Stop();
        SetSaveStatus("Đã lưu cài đặt", error: false);
        SettingsSavedStatusText.Visibility = Visibility.Visible;
        _savedConfirmationTimer.Start();
    }

    private void SavedConfirmationTimer_Tick(object? sender, EventArgs e)
    {
        _savedConfirmationTimer?.Stop();
        if (!IsReleased)
            SettingsSavedStatusText.Visibility = Visibility.Hidden;
    }

    private void SetSaveStatus(string text, bool error)
    {
        _savedConfirmationTimer?.Stop();
        SettingsSavedStatusText.Text = text;
        SettingsSavedStatusText.ToolTip = text;
        SettingsSavedStatusText.Foreground = (Brush)FindResource(error ? "FailText" : "PassText");
        SettingsSavedStatusText.Visibility = Visibility.Visible;
    }

    private bool IsSaveScrollInput(object source)
    {
        for (DependencyObject? item = source as DependencyObject; item is not null && !ReferenceEquals(item, this);)
        {
            if (item is ScrollBar) return true;
            item = item is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item);
        }
        return false;
    }

    private void Settings_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_saveInProgress != 0 && !IsSaveScrollInput(e.OriginalSource)) e.Handled = true;
    }

    private void Settings_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_saveInProgress != 0 && !IsSaveScrollInput(e.OriginalSource) &&
            e.Key is not (Key.Tab or Key.PageUp or Key.PageDown)) e.Handled = true;
    }

    private void Settings_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_saveInProgress != 0) e.Handled = true;
    }

    private string CaptureEditableSettingsSnapshot() => JsonSerializer.Serialize(new
    {
        _vm.Settings,
        _vm.PrintLabelForCurrentProduct,
        _vm.MasterFaultRequiredCount,
        _vm.MasterSelectedFaultSamples,
        _vm.MasterOpenFaultRequiredCount,
        _vm.DiscardContactIo1Text,
        _vm.DiscardContactIo2Text,
        ResistanceChannels = _vm.ResistanceChannels.Select(editor => editor.ToSetting()).ToArray(),
        _vm.WaterProof
    });

    private async Task<bool> PersistSettingsAsync()
    {
        if (IsReleased) return false;
        if (Interlocked.CompareExchange(ref _saveInProgress, 1, 0) != 0)
            return false;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _saveCompletion = completion;
        bool saveHadError = false;
        _vm.SetSettingsSaveInProgress(true);
        SaveSettingsButton.IsEnabled = false;

        try
        {
            CommitPendingEditorValues();
            _vm.ValidateAccessForSave();
            if (HasEditorValidationErrors(this))
            {
                saveHadError = true;
                SetSaveStatus("Hãy sửa các ô nhập chưa hợp lệ trước khi lưu.", error: true);
                return false;
            }
            if (!ValidateSettings(out string error))
            {
                saveHadError = true;
                SetSaveStatus(error, error: true);
                return false;
            }

            SyncCompatibilityFields();
            bool firstResistanceSetup = _accessSession.Allows(SettingsPermission.Resistance) &&
                _vm.ProfileModel is { } product && ProductionConfigService.NeedsResistanceSetup(_vm.Settings, product);
            if (firstResistanceSetup && !_vm.ResistanceChannels.Any(c => c.Enabled && c.ChannelSelection > 0) &&
                MessageBox.Show(HostWindow, $"Xác nhận {_vm.ProfileDisplay} không cần đo điện trở?",
                    "XÁC NHẬN CẤU HÌNH", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return false;
            LastSaveChanged = firstResistanceSetup || !string.Equals(
                _savedSettingsSnapshot,
                CaptureEditableSettingsSnapshot(),
                StringComparison.Ordinal);
            if (!LastSaveChanged)
                return true;

            SetSaveStatus("ĐANG LƯU CÀI ĐẶT...", error: false);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
            long saveStarted = Stopwatch.GetTimestamp();
            await ReleaseManualOutputsAsync(closing: false);
            if (IsReleased) return false;
            _printerSelectionCts?.Cancel();
            await _vm.SaveAsync();
            AsyncFileLogService.Current.Performance(
                $"SETTINGS_PERF phase=SAVE_FILE elapsed_ms={Stopwatch.GetElapsedTime(saveStarted).TotalMilliseconds:0.###}");
            if (IsReleased) return false;
            _suppressPrinterPortSelection = true;
            try { await RefreshSavedEditorValuesAsync(); }
            finally { _suppressPrinterPortSelection = false; }
            string savedSnapshot = CaptureEditableSettingsSnapshot();
            await NotifySettingsSavedAsync();
            _savedSettingsSnapshot = savedSnapshot;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            saveHadError = true;
            SetSaveStatus("Bạn chưa được cấp quyền để lưu thay đổi này.", error: true);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            AsyncFileLogService.Current.Error($"Save production settings rejected: model={_vm.DiscardModelPath}; {ex}");
            saveHadError = true;
            SetSaveStatus(ex.Message, error: true);
            return false;
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Save production settings failed: {ex}");
            saveHadError = true;
            SetSaveStatus("Chưa lưu/áp dụng được. Dữ liệu đang nhập vẫn được giữ nguyên.", error: true);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _saveInProgress, 0);
            _vm.SetSettingsSaveInProgress(false);
            completion.TrySetResult();
            if (!IsReleased)
            {
                SaveSettingsButton.IsEnabled = _accessSession.IsAdmin || _accessSession.Permissions != SettingsPermission.None;
                if (!saveHadError) SettingsSavedStatusText.Visibility = Visibility.Hidden;
            }
        }
    }

    public void SetManualRuntimeActive(bool active) =>
        _vm.SetManualRuntimeActive(active);

    public async Task ReleaseManualOutputsAsync(bool closing = true)
    {
        if (closing)
        {
            IsEnabled = false;
            _vm.RequestStopManualOperations(closing: true);
            // Shutdown must not terminate an in-flight durable config write.
            if (_saveCompletion is { } save) await save.Task;
            if (_modelEditor is not null) await _modelEditor.DrainDiskWorkAsync();
        }
        Task cleanup = _manualCleanupTask is { IsCompleted: false } pending
            ? pending
            : _manualCleanupTask = ReleaseManualOutputsCoreAsync(closing);
        await cleanup;
    }

    private async Task ReleaseManualOutputsCoreAsync(bool closing)
    {
        long started = Stopwatch.GetTimestamp();
        if (closing) IsEnabled = false;
        await _vm.StopManualOperationsAsync(closing);
        if (_main?.Test.IsManualModeActive == true)
            await _main.Test.ResetManualOutputsAsync();
        _vm.SetManualRuntimeActive(false);
        AsyncFileLogService.Current.Performance(
            $"SETTINGS_PERF phase=MANUAL_CLEANUP closing={closing} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
    }

    private bool ValidateSettings(out string error)
    {
        if (!_vm.IsProbeReplacementThresholdValid)
        {
            error = "Chu kỳ thay PIN phải là số nguyên lớn hơn 0, ví dụ 200.000.";
            return false;
        }
        if (_vm.Settings.MissingConnectionConfirmationSeconds is < 1 or > 120)
        {
            error = "Thời gian xác nhận đứt dây / tuột tuýt phải từ 1 đến 120 giây.";
            return false;
        }
        if (_vm.Settings.LotNo < 0)
        {
            error = "LOTNO phải là số nguyên từ 0 trở lên.";
            return false;
        }

        if (_vm.MasterFaultRequiredCount is < 0 or > 99)
        {
            error = "Số lỗi Master phải từ 0 đến 99. 0 = bỏ kiểm tra Master.";
            return false;
        }

        if (_vm.MasterEnabled && _vm.MasterSelectedFaultSamples == MasterSampleSelection.None)
        {
            error = "Hãy chọn ít nhất một mẫu NG cần kiểm tra: sai dây, chập mạch hoặc tuột tuýt/đứt dây.";
            return false;
        }

        if (_vm.MasterEnabled && _vm.MasterOpenCircuitRequired && _vm.MasterExpectedConnectionCount > 0 &&
            _vm.MasterOpenFaultRequiredCount >= _vm.MasterExpectedConnectionCount)
        {
            error = $"Mẫu đứt dây phải còn ít nhất một kết nối đúng. Model có {_vm.MasterExpectedConnectionCount} kết nối; " +
                $"số điểm đứt dây phải từ 1 đến {_vm.MasterExpectedConnectionCount - 1}.";
            return false;
        }

        if (_vm.Settings.ExpansionCardCount is < 1 or > BoardCapacity.MaxExpansionCardCount)
        {
            error = $"Card mở rộng phải từ 1 đến {BoardCapacity.MaxExpansionCardCount}.";
            return false;
        }

        if (_vm.Settings.StartCardNumber is < 1 or > BoardCapacity.MaxExpansionCardCount ||
            _vm.Settings.StartCardNumber + _vm.Settings.ExpansionCardCount - 1 > BoardCapacity.MaxExpansionCardCount)
        {
            error = $"Card bắt đầu + số card mở rộng không được vượt card {BoardCapacity.MaxExpansionCardCount}.";
            return false;
        }

        BoardCapacity capacity = BoardCapacity.FromSettings(_vm.Settings);
        if (!capacity.IsRangeWithinSystem)
        {
            error =
                "Cấu hình card vượt phạm vi phần cứng hiện tại.\n\n" +
                $"Card mở rộng: {capacity.ExpansionCardCount}\n" +
                $"Tổng IO: {capacity.TotalIoCapacity}\n" +
                $"Giới hạn card: {BoardCapacity.MaxExpansionCardCount}.";
            return false;
        }

        if (_vm.Settings.IoConfirm1 is < 0 or > 127 || _vm.Settings.IoConfirmN is < 0 or > 31)
        {
            error = "Xác nhận IO1 phải 0..127 và IOn phải 0..31.";
            return false;
        }

        if (_vm.Settings.UsbDelay is < 1 or > 16)
        {
            error = "USB Delay phải từ 1 đến 16 ms.";
            return false;
        }

        if (_vm.Settings.Relay1JigPulseMs is < 50 or > 5000)
        {
            error = "R1 JIG phải từ 50 đến 5000 ms.";
            return false;
        }

        if (_vm.Settings.Relay2MarkingPulseMs is < 50 or > 5000)
        {
            error = "R2 MARKING phải từ 50 đến 5000 ms.";
            return false;
        }

        if (_vm.Settings.PassMarkingToJigDelayMs is < 0 or > 5000)
        {
            error = "Delay PASS từ R2 sang R1 phải từ 0 đến 5000 ms.";
            return false;
        }

        if (_vm.Settings.RelayWiringMode is < 0 or > 1)
        {
            error = "Hãy chọn đúng kiểu đấu Relay MARKING và Relay mở JIG của máy.";
            return false;
        }

        if (_vm.Settings.Label.WidthMm <= 0 || _vm.Settings.Label.HeightMm <= 0)
        {
            error = "Kích thước tem phải lớn hơn 0 mm.";
            return false;
        }

        if (_vm.Settings.Label.BaudRate <= 0 ||
            _vm.Settings.Label.WriteTimeoutMs < 100 ||
            _vm.Settings.Label.Copies is < 1 or > 20)
        {
            error = "Cấu hình máy in không hợp lệ: BaudRate > 0, timeout >= 100 ms, số bản in 1..20.";
            return false;
        }

        if (_vm.WaterProof.Enabled && !_vm.HasWaterProofConfigurationError)
        {
            if (string.IsNullOrWhiteSpace(_vm.Settings.WaterProofMachine.PortName))
            {
                error = "Model đang bật kiểm tra kín nước nhưng chưa cấu hình COM UART/RS232.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_vm.Settings.Label.PrinterCom) &&
                string.Equals(
                    _vm.Settings.WaterProofMachine.PortName.Trim(),
                    _vm.Settings.Label.PrinterCom.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                error = "Máy Leak và máy in tem không được dùng chung một cổng COM.";
                return false;
            }

            if (_vm.WaterProof.EnabledChannelCount == 0)
            {
                error = "Kiểm tra kín nước phải chọn ít nhất một kênh CH1/CH2/CH3.";
                return false;
            }

            (string Channel, bool Enabled, string Connector)[] connectorMappings =
            [
                ("CH1", _vm.WaterProof.Channel1Enabled, _vm.WaterProof.Channel1Connector),
                ("CH2", _vm.WaterProof.Channel2Enabled, _vm.WaterProof.Channel2Connector),
                ("CH3", _vm.WaterProof.Channel3Enabled, _vm.WaterProof.Channel3Connector)
            ];
            foreach ((string channel, bool enabled, string connector) in connectorMappings)
            {
                if (!enabled)
                    continue;

                if (string.IsNullOrWhiteSpace(connector))
                {
                    error = $"{channel}: phải chọn connector THT trước khi bật kiểm tra kín nước.";
                    return false;
                }

                if (_vm.WaterProofConnectorOptions.Count == 0)
                {
                    error = "Không đọc được connector từ file THT hiện tại. Không thể bật kiểm tra kín nước.";
                    return false;
                }

                if (!_vm.WaterProofConnectorOptions.Contains(
                        connector.Trim(),
                        StringComparer.OrdinalIgnoreCase))
                {
                    error = $"{channel}: connector '{connector}' không tồn tại trong file THT hiện tại.";
                    return false;
                }
            }

            if (_vm.WaterProof.PressMin < 0 || _vm.WaterProof.LeakLimit < 0)
            {
                error = "Áp tối thiểu và độ sụt tối đa không được âm.";
                return false;
            }

            if (_vm.WaterProof.PressTimeMs is < 1 or > 300000 ||
                _vm.WaterProof.WaitTimeMs is < 1 or > 300000)
            {
                error = "Thời gian tạo áp/giữ áp phải từ 1 đến 300000 ms.";
                return false;
            }
        }

        foreach (ResistanceChannelEditor channel in _vm.ResistanceChannels)
        {
            if (channel.ChannelSelection is < ResistanceMeasurementPlan.DisabledChannel or
                > D2xxResistanceRouting.MaxChannel)
            {
                error = $"Kênh của {channel.Name} phải nằm trong khoảng 0 đến 10.";
                return false;
            }

            if (!double.IsFinite(channel.MinOhm) ||
                !double.IsFinite(channel.MaxOhm) ||
                channel.MinOhm < 0 ||
                channel.MaxOhm < channel.MinOhm)
            {
                error = $"{channel.Name}: Min Ω phải <= Max Ω và không được âm.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Volatile.Read(ref _batchPrintInProgress) != 0)
        {
            SetSaveStatus("Đang in hàng loạt. Vui lòng chờ in xong trước khi lưu.", error: true);
            return;
        }

        _savedConfirmationTimer?.Stop();
        SettingsSavedStatusText.Visibility = Visibility.Hidden;
        if (await PersistSettingsAsync())
        {
            ShowSavedConfirmation();
        }
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        await TryLeaveAsync();
    }

    public async Task TryLeaveAsync()
    {
        if (_modelEditor is not null) { await CloseModelEditorAsync(); return; }
        if (Volatile.Read(ref _batchPrintInProgress) != 0)
        {
            ShowMessage("Đang in hàng loạt. Vui lòng chờ in xong trước khi trở về.",
                "IN HÀNG LOẠT", MessageBoxImage.Warning);
            return;
        }

        if (Volatile.Read(ref _saveInProgress) != 0)
            return;

        try
        {
            CommitPendingEditorValues();
            SyncCompatibilityFields();
            if (HasEditorValidationErrors(this) || !string.Equals(
                    _savedSettingsSnapshot,
                    CaptureEditableSettingsSnapshot(),
                    StringComparison.Ordinal))
            {
                bool? saveChanges = ConfirmSaveBeforeLeaving();
                if (saveChanges is null)
                    return;
                if (saveChanges == true && !await PersistSettingsAsync())
                    return;
            }
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"Check unsaved production settings failed: {ex}");
            ShowMessage("Chưa kiểm tra được các thay đổi cài đặt. Vui lòng thử lại.",
                "CHƯA THỂ TRỞ VỀ", MessageBoxImage.Error);
            return;
        }

        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    public bool IsThtEditorOpen => _modelEditor is not null;
    private bool _thtCatalogChanged;
    public bool HasThtCatalogChanges => _thtCatalogChanged || _modelEditor?.HasCatalogChanges == true;

    private async void EditTht_Click(object sender, RoutedEventArgs e) => await OpenThtEditorAsync();

    public async Task OpenThtEditorAsync()
    {
        if (IsReleased || _modelEditor is not null || _saveInProgress != 0 || _batchPrintInProgress != 0) return;
        if (!_accessSession.IsAdmin)
        {
            ShowMessage("Chỉ quản trị viên được chỉnh sửa toàn bộ cấu hình THT.", "QUYỀN QUẢN TRỊ", MessageBoxImage.Information);
            return;
        }
        if (_main?.Test.HasProductOnTestTable == true)
        {
            ShowMessage("VUI LÒNG THÁO SẢN PHẨM!!", "CHƯA THỂ SỬA THT", MessageBoxImage.Warning);
            return;
        }
        try
        {
            CommitPendingEditorValues(); SyncCompatibilityFields();
            if (!string.Equals(_savedSettingsSnapshot, CaptureEditableSettingsSnapshot(), StringComparison.Ordinal))
            {
                bool? save = ConfirmSaveBeforeLeaving();
                if (save is null || save == true && !await PersistSettingsAsync()) return;
            }
            await ReleaseManualOutputsAsync(closing: false);
            var editor = new JBZUniversalTester.ModelEditor.ThtEditorPage();
            editor.ProtectedModelPath = _main?.Test.CurrentModelPath;
            editor.RequestClose += CloseModelEditorAsync;
            _modelEditor = editor;
            // Covered settings controls must not perform layout/background initialization.
            SettingsScrollViewer.Visibility = Visibility.Collapsed;
            ModelEditorHost.Content = editor; ModelEditorHost.Visibility = Visibility.Visible;
            if (File.Exists(_vm.DiscardModelPath))
                await editor.OpenPathAsync(_vm.DiscardModelPath, _vm.ProfileModel?.SelectionKey ?? "");
        }
        catch (Exception ex)
        {
            ModelEditorHost.Content = null; ModelEditorHost.Visibility = Visibility.Collapsed;
            _modelEditor = null; SettingsScrollViewer.Visibility = Visibility.Visible;
            AsyncFileLogService.Current.Error($"THT EDIT open failed: {ex}");
            ShowMessage("Chưa mở được trình sửa THT. Kiểm tra file mã hàng và thử lại.", "CHƯA MỞ ĐƯỢC TRÌNH SỬA THT", MessageBoxImage.Warning);
        }
    }

    private async Task CloseModelEditorAsync()
    {
        var editor = _modelEditor;
        if (editor is null || !await editor.ConfirmCloseAsync()) return;
        if (_main is not null && _main.Test.CurrentModelPath is string current && editor.SavedPaths.Contains(System.IO.Path.GetFullPath(current)))
        {
            try { await _main.Test.LoadSelectedModelFromPathAsync(current); }
            catch (Exception ex)
            {
                AsyncFileLogService.Current.Error($"THT EDIT reload failed: {ex}");
                ShowMessage("Chưa nạp lại được mã hàng sau khi sửa. Kiểm tra cấu hình THT và chọn lại mã hàng.", "CHƯA NẠP LẠI ĐƯỢC THT", MessageBoxImage.Warning);
                return;
            }
        }
        _thtCatalogChanged |= editor.HasCatalogChanges;
        editor.RequestClose -= CloseModelEditorAsync;
        _modelEditor = null; ModelEditorHost.Content = null; ModelEditorHost.Visibility = Visibility.Collapsed;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    private bool? ConfirmSaveBeforeLeaving()
    {
        bool? saveChanges = null;
        var dialog = new Window
        {
            Title = "Lưu thay đổi cài đặt?",
            Owner = HostWindow,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            Background = Brushes.White,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = HostWindow is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner
        };
        DialogViewport.Attach(dialog);
        ThemePalette.Apply(dialog);
        var layout = new Grid { Margin = new Thickness(24) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock
        {
            Text = "Bạn có muốn lưu thay đổi?",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemePalette.Brush("TextPrimary"),
            TextWrapping = TextWrapping.Wrap
        });
        var description = new TextBlock
        {
            Text = "Cài đặt có thay đổi chưa được lưu.\nChọn Lưu để áp dụng, Không lưu để bỏ thay đổi,\nhoặc Quay lại để tiếp tục chỉnh sửa.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 22),
            FontSize = 16,
            Foreground = ThemePalette.Brush("TextSecondary")
        };
        Grid.SetRow(description, 1);
        layout.Children.Add(description);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var saveButton = new Button { Content = "LƯU", MinWidth = 126, Height = 42, Margin = new Thickness(4), IsDefault = true, Style = (Style)FindResource("SettingsActionButtonStyle") };
        var discardButton = new Button { Content = "KHÔNG LƯU", MinWidth = 126, Height = 42, Margin = new Thickness(4), Style = (Style)FindResource("SettingsWarningButtonStyle") };
        var cancelButton = new Button { Content = "QUAY LẠI", MinWidth = 126, Height = 42, Margin = new Thickness(4), IsCancel = true, Style = (Style)FindResource("SettingsInfoButtonStyle") };
        saveButton.Click += (_, _) => { saveChanges = true; dialog.DialogResult = true; };
        discardButton.Click += (_, _) => { saveChanges = false; dialog.DialogResult = true; };
        cancelButton.Click += (_, _) => dialog.DialogResult = false;
        buttons.Children.Add(saveButton);
        buttons.Children.Add(discardButton);
        buttons.Children.Add(cancelButton);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);
        dialog.Content = layout;
        dialog.ShowDialog();
        return saveChanges;
    }

    private void ShowMessage(string message, string title, MessageBoxImage image)
    {
        if (IsReleased)
            return;
        if (MessagePresenter is not null)
        {
            MessagePresenter(message, title, image);
            return;
        }

        Window? owner = HostWindow;
        if (owner is not null)
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, image);
        else
            MessageBox.Show(message, title, MessageBoxButton.OK, image);
    }

    private sealed record CardIoOption(int ExpansionCardCount, string Display);
    private sealed record ComPortOption(string PortName, string Display);
    private sealed record RelayWiringOption(int Mode, string Display);
}
