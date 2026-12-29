using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using JBZUniversalTester.Core;
using JBZUniversalTester.Models;
using JBZUniversalTester.Services;

namespace JBZUniversalTester.ViewModels;

public enum ProductionRuntimeState
{
    WaitingForProduct = 0,
    TestingRealtime = 1,
    PassSequence = 2,
    WaitingForRemoval = 3,
    Failed = 4
}

public enum ProbePresentationState
{
    Inactive = 0,
    Candidate = 1,
    Touch = 2,
    Released = 3
}

public enum ProductionPresentationMode
{
    Waiting = 0,
    Product = 1,
    Probe = 2,
    LiveTopology = 3
}

public sealed partial class TestViewModel : ObservableObject, IProductionPresentationState
{
    // Lỗi Keysight trong phép đo điện trở BẰNG TAY là lỗi thiết bị đo phụ.
    // Không được nâng thành DeviceFault của bo D2XX vì DeviceFault sẽ khóa phần cứng
    // và đóng toàn bộ ứng dụng sau khi người vận hành xác nhận.
    private sealed class ManualResistanceKeysightException : InvalidOperationException
    {
        public ManualResistanceKeysightException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed record LabelPrintContext(
        LabelPrintRequest Request,
        TestHistoryStore HistoryStore,
        long HistoryId);

    private enum RuntimeMode
    {
        Background = 0,
        Production = 1,
        Probe = 2,
        ShuttingDown = 3
    }

    private enum ProductionPhase
    {
        WaitingProduct = 0,
        Continuity = 1,
        Resistance = 2,
        WaterProof = 3,
        WaitingFaultConfirmation = 4,
        WaitingProductRemoval = 5,
        Completed = 6,
        EquipmentError = 7
    }

    private enum WaterProofRetestConnectorState
    {
        Inactive = 0,
        AwaitingConnectorRemoval = 1,
        AwaitingConnectorReconnect = 2,
        Running = 3
    }

    private readonly MainViewModel _main;
    private readonly TestEngine _engine;
    private readonly IBoardTransport _board;
    private readonly ScanSupervisor _scanSupervisor;
    private readonly KeysightVisaService _visa;
    private readonly WaterProofSerialService _waterProof;
    private readonly AppSettings _settings;
    private readonly ProductionSettings _productionSettings;
    private readonly LotSequenceService _lotSequence;
    private readonly Lazy<PartCounterStore> _partCounterStore = new(() => new PartCounterStore());
    private readonly LegacyPhtHistoryService _legacyHistory;
    private readonly SemaphoreSlim _statisticsLoadGate = new(1, 1);
    private readonly SemaphoreSlim _productionPersistenceGate = new(1, 1);
    private readonly Func<string, Task<bool>> _verifyProbeMaintenancePassword;
    private readonly Action<Exception, string, string?> _writeHardwareFaultReport;
    private readonly PeripheralReconnectWorker _keysightReconnect;
    private readonly PeripheralReconnectWorker _leakReconnect;
    private WaterProofMachineSettings? _leakReconnectSettings;
    private int _probeMaintenanceResetActive;
    private readonly SemaphoreSlim _removalPersistenceGate = new(1, 1);
    private readonly SemaphoreSlim _modelPersistenceGate = new(1, 1);
    // Serialize scan reconciliation so rapid model changes cannot run two
    // STOP/START capacity transitions in parallel. This gate never blocks the
    // WPF thread synchronously; all callers await it.
    private readonly SemaphoreSlim _productionScanEnsureGate = new(1, 1);
    private Task _modelPersistenceTask = Task.CompletedTask;
    private Task _modelScanReconcileTask = Task.CompletedTask;
    private Task _probePersistenceTask = Task.CompletedTask;
    private Task _removalPersistenceTask = Task.CompletedTask;
    private Task _masterPersistenceTask = Task.CompletedTask;
    private Task _deviceFaultHardwareLockTask = Task.CompletedTask;
    private long _statisticsLoadGeneration;
    private Task _statisticsLoadTask = Task.CompletedTask;
    private string _statisticsBatchKey = string.Empty;
    private readonly bool _requireStartupIoClear;
    private readonly object _historyStoreGate = new();
    private TestHistoryStore? _historyStore;
    private ProductionPersistenceService? _productionPersistence;
    private readonly LabelPrintService _labelPrintService;
    private readonly AppSoundService _sound = AppSoundService.Current;
    private int _faultAlarmEmptyFrames;
    private long _faultAlarmFrameRuntimeGeneration = -1;
    private long _faultAlarmFrameScanGeneration;
    private long _faultAlarmFrameSequence;
    private readonly Func<bool, Task> _playProductionPassSound;
    private readonly Func<WaterProofModelSettings, CancellationToken, Task<WaterProofRunResult>>? _waterProofRunOverride;
    private Task? _productionPassSoundTask;
    private readonly DiscardContactInterlock _discardInterlock = new();
    private readonly ThtModelParser _modelParser = new();
    private readonly object _initializationGate = new();
    private readonly object _cycleTokenGate = new();
    private readonly object _labelStateGate = new();
    private readonly ProductionUiVersionGate _productionUiVersionGate = new();
    private readonly SemaphoreSlim _manualRelayGate = new(1, 1);
    private readonly SemaphoreSlim _scanRecoveryGate = new(1, 1);
    private int _deferredResistanceRecoveryActive;
    private Task _deferredResistanceRecoveryTask = Task.CompletedTask;
    private Task _leakFailureCommitTask = Task.CompletedTask;
    private Task _productionResultCommitTask = Task.CompletedTask;
    private int _homeExitClearFrames;
    private long _homeExitFrameSequence = -1;
    private long _homeExitScanGeneration = -1;
    private long _wrongWiringStatusStartedTimestamp;
    private string? _wrongWiringStatusCycleId;
    private static readonly TimeSpan WrongWiringRemovalStatusDelay = TimeSpan.FromSeconds(5);
    private bool IsEquipmentErrorExit => IsDeviceFault || IsPersistenceFault ||
        _waterProofEquipmentErrorAwaitingRemoval || CurrentProductionPhase == ProductionPhase.EquipmentError;
    private bool IsEquipmentErrorTableConfirmedClear => IsEquipmentErrorExit &&
        Volatile.Read(ref _homeExitClearFrames) >= ProductReleaseConfirmationFrames;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private CancellationTokenSource? _cycleCts;

    private Task? _initializationTask;

    private ProductModel? _model;
    internal ProductModel? CurrentProduct => _model;
    private ILookup<int, PinRecord> _pinsByIoLookup = Array.Empty<PinRecord>().ToLookup(pin => pin.IoNumber);
    private string _state = "CHỜ CHỌN MÃ HÀNG";
    private string _lot = "0";
    private string _keysightResource;
    private WaterProofModelSettings _waterProofProfile = new();
    private WaterProofStage _waterProofStage = WaterProofStage.Idle;
    private string _waterProofStageText = "CHỜ KIỂM TRA";
    private string _waterProofOverallResult = "---";
    private int _waterProofRunning;
    private int _preContinuityWaterProofPassed;
    private int _waterProofPassedChannelsMask;
    private int _waterProofRemovedDuringRunMask;
    private WaterProofModelSettings _waterProofCurrentRunProfile = new();
    private WaterProofRunResult? _lastWaterProofRun;
    private int _waterProofRetestConnectorState;
    private int _waterProofRetestAttempt;
    private WaterProofTestViewModel? _waterProofWindowViewModel;
    private string _waterProofWindowCycle = string.Empty;
    // Runtime-only baseline dùng để hiển thị độ rò realtime trong giai đoạn WAIT.
    // Không tham gia PASS/FAIL, history hoặc kết quả :RESULT cuối cùng.
    private readonly double?[] _waterProofLivePressBaseline = new double?[3];
    private string _hardwareStatus = "Bo: đang khởi tạo...";
    private string _boardConnectionMessage = TesterConnectionNotice.Message;
    private int _boardStartupUnavailable;
    private string? _currentModelPath;

    private int _total;
    private int _pass;
    private int _fail;
    private volatile bool _cycleActive;
    private volatile bool _waitForProductRelease;
    private int _rearmAfterProductRemoval = 1;
    private int _productRemovalPending;
    private int _removalMonitoringFromMain;
    private volatile bool _waitForFaultProductRemoval;
    private int _faultProductRemoved;
    // Fault/Leak FAIL removal is observed directly on every authoritative
    // Production frame. Do not depend on a UI Changed callback to count the
    // two clean frames because the product may already be off the JIG before
    // D2XX restarts after Leak/relay handling.
    private int _faultRemovalClearFrames;

    // Sau PASS, giữ nguyên presentation PASS cho tới khi việc tháo sản phẩm
    // THỰC SỰ bắt đầu. Scan restart ngay sau relay có thể trả vài frame rỗng
    // tạm thời trước khi continuity của sản phẩm xuất hiện lại, vì vậy không
    // được đổi PASS -> THÁO SẢN PHẨM chỉ dựa vào các frame đầu tiên đó.
    private int _passRemovalArmed;
    private int _passRemovalStarted;
    private int _passRemovalBaselineSeen;
    private int _passRemovalClearFrames;
    private int _passProductRemoved;

    private int _discardRequiredForFault;
    private int _discardContactClosed;
    private int _discardStandaloneLocked;
    private volatile bool _waterProofEquipmentErrorAwaitingRemoval;
    private int _postContinuityStarted;
    private int _fullCycleResetInProgress;
    private int _wiringFaultHandlingStarted;
    private readonly MissingConnectionConfirmationGate _missingConnectionConfirmation = new();
    // Only the FAIL lifecycle is latched. These rows/details track the pairs
    // currently confirmed in each complete production frame.
    private FaultRow[] _latchedWiringFaultRows = [];
    private FaultDetail[] _latchedWiringFaultDetails = [];
    private Task? _hardwareInitializationTask;
    private Task? _hardwareMonitorTask;
    private int _selectedOperationTabIndex;
    private int _shutdownStarted;
    private volatile bool _productDetectedThisCycle;
    private volatile bool _presentationCycleStarted;
    private int _productStartSoundPlayed;
    private int _probeSessionActive;
    private int _topologyLearningActive;
    private int _runtimeMode = (int)RuntimeMode.Background;
    private int _productionPhase = (int)ProductionPhase.WaitingProduct;
    private long _runtimeGeneration;
    private int _enginePresentationWorkerRunning;
    private int _enginePresentationRecoveryPending;
    private readonly ConcurrentQueue<BoardFrameWorkItem> _boardFrameQueue = new();
    private readonly SemaphoreSlim _boardFrameSignal = new(0);
    private readonly Task _boardFrameWorkerTask;
    private readonly bool _processBoardFramesInline;
    private long _boardFrameQueueDepth;
    private long _boardFrameQueueHighWatermark;
    private long _boardFrameQueueWarningTimestamp;
    private const int ProductReleaseConfirmationFrames = 2;
    private long _engineUiUpdateRevision;
    private long _engineUiLastCompletedRevision;
    private long _productionUiCycleEpoch;
    private long _inlineProbeUiRevision;
    private long _productionProbePreviewUiRevision;
    private long _ioMappingUiRevision;
    private readonly object _probePreviewGate = new();
    private ProductionProbePreview? _pendingProductionProbePreview;
    private LiveTopologySnapshot _lastLiveTopologySnapshot = LiveTopologySnapshot.Empty();
    private int _probePresentationState = (int)ProbePresentationState.Inactive;
    private int _productionPresentationMode = (int)ProductionPresentationMode.Waiting;
    private int _productionRuntimeState = (int)ProductionRuntimeState.WaitingForProduct;
    private EngineUiUpdateRequest? _latestEngineUiUpdateRequest;
    // Model-switch barrier: blocks stale Production callbacks/snapshots from the
    // previous model until scan reconciliation for the selected model completes.
    private int _modelTransitionActive;
    private int _modelTransitionGeneration;
    // Separate presentation queue for pre-C0 continuity preview. It never runs
    // ProcessEngineChangedOnUi, so no PASS/FAIL/relay state machine can be entered.
    private int _continuityPreviewUiQueued;
    private long _continuityPreviewUiRevision;
    private long _continuityPreviewUiGeneration;
    private long _continuityPreviewUiCycleEpoch;
    private long _continuityPreviewUiSequence;
    private int _deviceFault;
    private int _persistenceFault;
    private int _boardUnavailablePresentationApplied;
    private int _manualModeActive;
    private int _hardwareReconfigurationActive;
    private int _deviceFaultDialogShown;
    private int _deviceFaultTransitionCount;
    private int _deviceFaultDialogCount;
    private int _manualActiveRelay;
    private int _firstFrameReceivedLogged;
    private int _firstLogicalStateLogged;
    private int _firstUiUpdateRenderedLogged;
    private long _lastObservedProductionFrameSequence;
    private long _lastObservedProductionScanGeneration;
    private long _cycleStartFrameSequence;
    private long _cycleStartScanGeneration;
    private int _freshFrameGateActive;
    // 0 = chờ frame sạch, 1 = đang chuyển trạng thái trên UI, 2 = đã mở khóa.
    // Frame không được đưa vào TestEngine trước khi đạt trạng thái 2.
    private int _startupIoInterlockState = 2;
    private string _startupIoWarningSignature = string.Empty;
    private int _stalePreCycleFrameLogged;
    private int _secondRequiredNetSeenLogged;
    private int _continuityPassedLogged;
    private long _productionFramesReceived;
    private long _productionFramesProcessed;
    private long _productionFramesDropped;
    private long _productionFramesRoutedToProbe;
    private long _engineUiUpdatesScheduled;
    private long _engineUiUpdatesRendered;
    private long _uiRequestCount;
    private long _uiDispatcherEnqueueCount;
    private long _uiRenderedCount;
    private readonly TestViewDiagnostics _diagnostics = new();
    private string _lastPassGateSignature = string.Empty;
    private string _lastFaultGateSignature = string.Empty;
    private string _lastFaultGateSuppressedSignature = string.Empty;
    private string _lastPassRemainingSignature = string.Empty;
    private string _lastIoMappingSignature = string.Empty;
    // V12.10.3: TestEngine.Reset() phát Changed đồng bộ. Trong Master state machine,
    // reset nội bộ không được phép tái nhập OnEngineChanged trước khi state hoàn tất.
    private readonly ProductPresenceStabilityGate _productPresenceStability = new();
    private int _suppressEngineChanged;
    // Gate liên luồng: mỗi chu kỳ chỉ một caller được chốt side effects.
    private int _resultRecordedThisCycle;
    private int _probeCycleRecordedThisCycle;
    private DateTime _cycleStartedAt = DateTime.Now;
    private DateTime? _cycleTestStartedAt;
    private DateTime? _cycleRemovalStartedAt;
    private DateTime? _cycleContinuityCompletedAt;
    private DateTime? _cycleResistanceStartedAt;
    private DateTime? _cycleResistanceCompletedAt;
    private DateTime? _cycleWaterProofStartedAt;
    private DateTime? _cycleWaterProofCompletedAt;
    private string _cycleWaterProofSummary = string.Empty;
    private readonly List<string> _cycleWaterProofAttempts = [];
    private IReadOnlyList<WaterProofChannelMeasurement> _lastWaterProofMeasurements = [];
    private string _activeCycleId = Guid.NewGuid().ToString("N");
    private string _recordedHistoryCycleId = string.Empty;
    private TestHistoryStore? _recordedHistoryStore;
    private string _lastFaultRejectSignature = string.Empty;
    private long _dailyTestCount;
    private long _monthlyTestCount;
    private long _lifetimeTestCount;
    private long _probeCycleCount;
    private string _deviceFaultMessage =
        TesterConnectionNotice.Message;
    private LabelPrintContext? _failedLabelPrint;
    private LabelPrintContext? _lastSuccessfulLabelPrint;
    private string _labelStatusText = "TEM: CHỜ LẮP SẢN PHẨM";
    private int _cachedOpenCount;
    private int _cachedWrongCount;
    private int _displayedLiveTopologyPairCount;
    private int _cachedShortCount;
    private FaultDetail? _visiblePrimaryFaultSnapshot;
    private bool _visiblePrimaryFaultSnapshotValid;

    // V11.9: nhận dạng đầu dò GND ngay cả khi TestView đang mở. Firmware có
    // chữ ký fan-out dày (một source kéo theo hàng chục target liên tiếp).
    // Frame dạng này là thao tác dò pin, không phải chập mạch sản phẩm.
    // _inlineProbeContactIo chỉ là sentinel/primary để các interlock cũ đọc lock-free.
    // Danh sách thật được giữ riêng để V12.8 có thể hiển thị đồng thời 2 I/O.
    private int _inlineProbeContactIo;
    private readonly object _inlineProbeGate = new();
    private int[] _inlineProbeContactIos = Array.Empty<int>();
    private long _inlineProbeLastSeenUtcTicks;
    private readonly ProbeStateTracker _probeStateTracker = new(confirmFrames: 2, releaseFrames: 1, maxContacts: 64);
    private readonly ProbeContactClassifier.ChangingFanInTracker _changingFanInProbeTracker = new();
    private readonly ManualProbeSession _manualProbeSession = new(confirmFrames: 2, releaseFrames: 1);
    // V12.9.2: Probe UI tuyệt đối không dùng TTL/quarantine dài.
    // Timestamp chỉ còn phục vụ interlock relay chống rung cực ngắn sau RELEASE,
    // không được phép giữ ProbeContacts trên giao diện.
    private const int ProbeRelayReleaseDebounceMs = 40;

    // V12.9.5 - MASTER SAMPLE hoàn toàn tự động. Không còn manual command/checkbox.
    // Master NG chỉ mở khóa khi đủ N fault dây DUY NHẤT; cùng fault lặp nhiều frame
    // không được tăng bộ đếm. Master không bao giờ cộng LOT/Pass/Fail production.
    private MasterSequenceState _masterSequenceState = MasterSequenceState.WaitingGoodMaster;
    private bool _masterApproved;
    private bool _masterGoodVerified;
    private bool _masterBadVerified;
    private int _masterRequiredFaultCount = 2;
    private MasterSampleType _masterSampleType;
    private int _masterWrongWiringRequiredCount = 2;
    private int _masterOpenRequiredCount = 1;
    private int _masterOpenExpectedTotal;
    public int MasterExpectedConnectionCount => _engine.GetMasterExpectedConnectionCount();
    private readonly HashSet<MasterSampleType> _validatedMasterFaultSamples = [];
    private MasterSampleSelection _masterSelectedFaultSamples = MasterSampleSelection.All;
    private MasterSampleType[] _requiredMasterFaultSamples = MasterSampleCatalog.SelectedFaultSamples(MasterSampleSelection.All);
    private int _masterRemovalClearFrames;
    private long _masterRemovalLastFrameSequence = -1;
    private long _masterRemovalLastScanGeneration = -1;
    private int _masterRemovalConfirmed;
    public string MasterSampleRequestText
    {
        get
        {
            if (_requiredMasterFaultSamples.Length == 0)
                return "CHỌN MẪU NG CẦN KIỂM TRA TRONG CÀI ĐẶT";
            MasterSampleType? requestedSample = IsMasterBadPhase ? _masterSampleType : null;
            // Keep the prompt and measurement table on the same physical sample.
            // The next sample is requested only after confirmed full removal.
            if (MasterState == MasterSequenceState.EjectingGoodMaster)
                return "HOÀN THÀNH KIỂM TRA MẪU ĐẠT";
            if (MasterState == MasterSequenceState.EjectingBadMaster)
                return $"HOÀN THÀNH KIỂM TRA MẪU {MasterSampleCatalog.Name(_masterSampleType)}";
            return $"KIỂM TRA MẪU {(requestedSample is null ? "ĐẠT" : MasterSampleCatalog.Name(requestedSample.Value))}";
        }
    }
    private DateOnly _masterValidationProductionDay;
    private DateOnly? _masterApprovedProductionDay;
    private string _masterValidationSessionId = string.Empty;
    private bool _dailyMasterAwaitingRemoval;
    private string SelectedMasterStatus => $"KIỂM TRA MASTER {MasterSampleCatalog.Name(_masterSampleType)}";
    private readonly HashSet<MasterFaultKey> _masterDetectedFaultKeys = [];
    // V12.10.1: cùng key dùng để dựng snapshot FaultGrid MasterBad. DataGrid chỉ
    // hiển thị một dòng cho mỗi fault unique, không lặp theo số frame scan.
    private readonly Dictionary<MasterFaultKey, FaultDetail> _masterDetectedFaultDetails = [];
    private bool _masterFaultCollectionLocked;
    private int _masterPostStarted;
    private int _masterEjectStarted;
    private int _masterEjectInProgress;
    private int _masterWaterProofSequenceActive;
    private int _masterWaterProofPassedChannelsMask;
    private int _legacyGoodMasterRecorded;
    private int _legacyBadMasterRecorded;
    private long _masterBadCollectNotBeforeUtcTicks;
    private DateTime? _masterInstallStartedAt;
    private DateTime? _masterTestStartedAt;
    private DateTime? _masterRemovalStartedAt;
    private string _masterHistoryCycleId = string.Empty;
    private string _masterHistoryInspectionType = string.Empty;
    private TestHistoryStore? _masterRecordedHistoryStore;
    private const int MasterBadSettleMs = 120;
    private string _masterStatus = "KIỂM TRA MASTER PASS";

    // Mỗi lần người vận hành chọn model mới sẽ tăng generation. Tác vụ
    // auto-load model gần nhất lúc startup chỉ được áp dụng nếu generation
    // vẫn không đổi. Nhờ vậy model cũ không thể hoàn thành muộn rồi ghi đè
    // model mới, vốn là nguyên nhân bảng TestView xuất hiện chậm/đổi model.
    private int _modelLoadGeneration;

    public FaultRowCollection Faults { get; } = new();

    /// <summary>Danh sách fault duy nhất đã xác nhận trên MASTER NG.</summary>
    public ObservableCollection<MasterFaultDisplayRow> MasterFaults { get; } = new();

    // V12.8: đầu dò chạy SONG SONG với bảng cấu hình production. ProbeContacts
    // chỉ cấp dữ liệu cho thanh trạng thái đầu dò, không bao giờ thay thế Faults.
    public ObservableCollection<FaultRow> ProbeContacts { get; } = new();

    // Card 64-I/O được sinh động từ BoardCapacity. Probe chỉ đổi
    // HasProbeActivity; card vẫn ACTIVE khi nhấc que.
    public ObservableCollection<BoardCardState> Cards { get; } = new();
    // Alias tương thích mã cũ; collection này chứa cả card bật và card tắt.
    public ObservableCollection<BoardCardState> ActiveCards => Cards;
    public BoardCapacity BoardCapacity => _board.Capacity;
    public string HomeScanRangeText =>
        $"Quét IO 1–{BoardCapacity.TotalIoCapacity} • {BoardCapacity.ExpansionCardCount}/{_productionSettings.ExpansionCardCount} card cấu hình";
    public string BoardCapacityText =>
        $"{BoardCapacity.ExpansionCardCount} CARD " +
        $"({BoardCapacity.StartCardNumber}-{BoardCapacity.ScanCardCount}) / " +
        $"{BoardCapacity.TotalIoCapacity} I/O";

    public bool HasInlineProbeContacts => ProbeContacts.Count > 0;
    public string ProbeModeText => HasInlineProbeContacts
        ? $"ĐANG DÒ ({SnapshotInlineProbeContacts().Length})"
        : "LẮP SẢN PHẨM";
    public string ProbeBarText => ProbeContacts.FirstOrDefault()?.Status
        ?? "LẮP SẢN PHẨM - BO TỰ PHÁT HIỆN ĐẦU DÒ TRONG CHU KỲ KIỂM TRA";
    public string ProbeBarBackground => HasInlineProbeContacts ? "#23D9D9" : "#F8F8F6";
    public ObservableCollection<ResistanceResult> Resistance { get; } = new();
    public ObservableCollection<ResistanceResult> ResistanceDisplayRows { get; } = new();
    public ObservableCollection<WaterProofChannelResult> WaterProofChannels { get; } = new();
    public ObservableCollection<WaterProofChannelResult> FinalWaterProofRows { get; } = new();
    public ObservableCollection<InspectionResultRow> InspectionResultRows { get; } = new();
    public bool HasResistanceResultRows => ResistanceDisplayRows.Count > 0;
    public bool HasLeakResultRows => FinalWaterProofRows.Count > 0;

    private void RebuildInspectionResultRows()
    {
        foreach (InspectionResultRow row in InspectionResultRows) row.Dispose();
        InspectionResultRows.Clear();
        foreach (ResistanceResult row in ResistanceDisplayRows) InspectionResultRows.Add(new(row));
        foreach (WaterProofChannelResult row in FinalWaterProofRows) InspectionResultRows.Add(new(row));
        Raise(nameof(HasResistanceResultRows));
        Raise(nameof(HasLeakResultRows));
    }
    private IReadOnlyList<WaterProofChannelMeasurement>? _pendingLeakFailureMeasurements;
    public bool IsWaterProofCardVisible => _model is not null && _waterProofProfile.Enabled;
    public string WaterProofStageText => _waterProofStageText;
    public string WaterProofOverallResult => _waterProofOverallResult;
    public string WaterProofLeakLimitText => _waterProofProfile.LeakLimit.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    public string WaterProofPortText => string.IsNullOrWhiteSpace(_productionSettings.WaterProofMachine.PortName)
        ? "CHƯA CẤU HÌNH COM"
        : _productionSettings.WaterProofMachine.PortName;
    public string HomeInspectionModeText => _model is null ? "CHƯA CHỌN MÃ HÀNG" :
        "ĐIỆN" + (IsResistanceEnabledForModel(_model) ? " + ĐIỆN TRỞ" : string.Empty) +
        (IsWaterProofEnabledForCurrentModel() ? " + LEAK" : string.Empty);
    public string HomeDiscardConfigurationText => DiscardConfigurationPresentation.For(_model).Summary;
    public string HomeDiscardConfigurationColor => DiscardConfigurationPresentation.For(_model).Color;
    public string HomeLeakStatusText => _model is null ? "CHƯA CHỌN MÃ HÀNG" :
        !_waterProofProfile.Enabled ? "KHÔNG SỬ DỤNG" :
        _waterProofProfile.EnabledChannelCount == 0 ? "CHƯA CHỌN KÊNH LEAK" :
        string.IsNullOrWhiteSpace(_productionSettings.WaterProofMachine.PortName) ? "CHƯA CẤU HÌNH COM" :
        $"{(_waterProof.IsConnected ? "ĐÃ KẾT NỐI" : "CHƯA KẾT NỐI")} • {WaterProofPortText}";
    public string HomePrinterStatusText => _model is null ? "CHƯA CHỌN MÃ HÀNG" :
        !ProductionConfigService.IsProductLabelPrintingEnabled(_productionSettings,
            ProductionConfigService.GetLotProductKey(_model)) ? "KHÔNG SỬ DỤNG" :
        string.IsNullOrWhiteSpace(_productionSettings.Label.PrinterCom) &&
            !string.IsNullOrWhiteSpace(_productionSettings.Label.PrinterName)
            ? (IsLabelPrinterConnected ? $"WINDOWS USB • {LabelPrinterConnectedPort}" :
                LabelStatusText.StartsWith("TEM: ", StringComparison.Ordinal) ? LabelStatusText[5..] : LabelStatusText) :
        string.IsNullOrWhiteSpace(_productionSettings.Label.PrinterCom) ? "CHƯA CẤU HÌNH COM" :
        IsLabelPrinterConnected ? $"ĐÃ KẾT NỐI • {LabelPrinterConnectedPort}" :
        LabelStatusText.StartsWith("TEM: ", StringComparison.Ordinal) ? LabelStatusText[5..] : LabelStatusText;
    private int _homeLeakConnectionState;
    private void RaiseHomeEquipmentPresentation()
    {
        Raise(nameof(HomeInspectionModeText));
        Raise(nameof(HomeDiscardConfigurationText));
        Raise(nameof(HomeDiscardConfigurationColor));
        Raise(nameof(HomeLeakStatusText));
        Raise(nameof(HomePrinterStatusText));
    }
    public string WaterProofCardBackground => _waterProofStage switch
    {
        WaterProofStage.Passed => "#E8F6EC",
        WaterProofStage.Failed or WaterProofStage.Error => "#FDECEC",
        WaterProofStage.Pressurizing or WaterProofStage.Waiting or WaterProofStage.Evaluating => "#FFF6C9",
        _ => "#FFFFFF"
    };
    public string WaterProofAccentBrush => _waterProofStage switch
    {
        WaterProofStage.Passed => "#26A653",
        WaterProofStage.Failed or WaterProofStage.Error => "#D32F2F",
        WaterProofStage.Pressurizing or WaterProofStage.Waiting or WaterProofStage.Evaluating => "#F2B705",
        _ => "#2B9C76"
    };

    public bool IsDeviceFault => Volatile.Read(ref _deviceFault) != 0;
    public bool IsPersistenceFault => Volatile.Read(ref _persistenceFault) != 0;
    public bool IsManualModeActive => Volatile.Read(ref _manualModeActive) != 0;
    public bool CanEnterManualMode => !IsDeviceFault && !IsManualForbiddenWorkActive;
    public string DeviceFaultMessage => _deviceFaultMessage;
    public int DeviceFaultTransitionCount => Volatile.Read(ref _deviceFaultTransitionCount);
    public int DeviceFaultDialogCount => Volatile.Read(ref _deviceFaultDialogCount);
    public long ProductionFramesReceived => Interlocked.Read(ref _productionFramesReceived);
    public long ProductionFramesProcessed => Interlocked.Read(ref _productionFramesProcessed);
    public long ProductionFramesDropped => Interlocked.Read(ref _productionFramesDropped);
    public long ProductionFramesRoutedToProbe => Interlocked.Read(ref _productionFramesRoutedToProbe);
    public long EngineUiUpdatesScheduled => Interlocked.Read(ref _engineUiUpdatesScheduled);
    public long EngineUiUpdatesRendered => Interlocked.Read(ref _engineUiUpdatesRendered);
    public long EngineUiRequestCount => Interlocked.Read(ref _uiRequestCount);
    public long EngineUiDispatcherEnqueueCount =>
        Interlocked.Read(ref _uiDispatcherEnqueueCount);
    public long EngineUiRenderedCount => Interlocked.Read(ref _uiRenderedCount);
    public ProductionRuntimeState CurrentProductionRuntimeState =>
        (ProductionRuntimeState)Volatile.Read(ref _productionRuntimeState);

    /// <summary>
    /// Phát trực tiếp frame scan đã được transport map về I/O toàn cục.
    /// PinProbe dùng event này thay vì cố phân tích chuỗi log.
    /// </summary>
    public event EventHandler<ScanFrame>? ScanFrameReceived;

    /// <summary>
    /// Báo hoạt động frame thật cho lớp hiển thị trạng thái; không tham gia xử lý kết quả test.
    /// </summary>
    public event EventHandler<ScanFrame>? BoardFrameActivity;

    public event EventHandler<WaterProofTestViewModel>? WaterProofWindowOpenRequested;
    public event EventHandler<string>? WaterProofWindowCloseRequested;

    public string State
    {
        get => Volatile.Read(ref _state);
        set
        {
            // Keep logical State synchronous for cycle gates, but WPF observers
            // and the derived presentation must run on the UI thread.
            bool changed = !string.Equals(Interlocked.Exchange(ref _state, value), value, StringComparison.Ordinal);
            InvokeUi(() =>
            {
                if (changed)
                {
                    Raise(nameof(State));
                    Raise(nameof(StateBackground));
                    Raise(nameof(StateForeground));
                    Raise(nameof(ResultStatusText));
                    RaiseCenterPresentation();
                    RaiseActiveFault();
                }
                TryReleaseElectricalFaultAlarmAfterRemoval();
            });
        }
    }

    // HTDRV_TESTWINDOW_FINAL_2026-09-05
    // HTDRV_WAIT_PRODUCT_2026-09-05: latch này chỉ nhận activity từ snapshot
    // Production đã qua TestEngine; Probe không đi vào ProcessFrame nên không
    // thể làm hiện bảng hoặc xóa lời nhắc lắp sản phẩm.
    // HTDRV_CENTER_RESULT_2026-09-05
    public string CenterResultText => IsFinalPassPresentation
        ? "PASS"
        : IsDiscardFaultConfirmationPresentation
            ? "ĐƯA HÀNG VÀO THÙNG HÀNG LỖI"
            : IsWaitingProductPresentation
                ? IsWaitingMasterSample ? MasterSampleRequestText : "LẮP SẢN PHẨM"
                : string.Empty;

    public bool IsCenterResultVisible =>
        (IsFinalPassPresentation && SelectedOperationTabIndex == 0) ||
        IsDiscardFaultConfirmationPresentation ||
        IsWaitingProductPresentation;

    public bool IsCenterPassPresentation => IsFinalPassPresentation;

    private long _passStatusLedRequest;
    private long _passStatusLedActiveRequest;
    private long _passStatusLedRuntimeGeneration;

    // The three PASS lamps are held only while the committed PASS workflow runs,
    // independently of the product-removal interlock or sticky result label.
    public bool IsPassStatusLedHeld =>
        !IsDeviceFault && !IsPersistenceFault &&
        !ProductionPresentationService.IsSpecificSystemError(State) &&
        Volatile.Read(ref _passStatusLedActiveRequest) != 0 &&
        Volatile.Read(ref _passStatusLedRuntimeGeneration) == Volatile.Read(ref _runtimeGeneration);

    private long BeginPassStatusLedPresentation(long generation)
    {
        if (generation != Volatile.Read(ref _runtimeGeneration))
            return 0;
        long request = Interlocked.Increment(ref _passStatusLedRequest);
        Volatile.Write(ref _passStatusLedRuntimeGeneration, generation);
        Interlocked.Exchange(ref _passStatusLedActiveRequest, request);
        Raise(nameof(IsPassStatusLedHeld));
        return request;
    }

    private void EndPassStatusLedPresentation(long request)
    {
        if (request != 0 &&
            Interlocked.CompareExchange(ref _passStatusLedActiveRequest, 0, request) == request)
            Raise(nameof(IsPassStatusLedHeld));
    }

    // Sau khi FAIL đã xác nhận và model có _Interlock, vùng chữ lớn giữa màn hình
    // dành riêng cho hướng dẫn đưa hàng NG qua cảm biến. Ô trạng thái nhỏ vẫn
    // hiển thị CHỜ XÁC NHẬN THÙNG LỖI qua ResultStatusText.
    private bool IsDiscardFaultConfirmationPresentation =>
        !IsDeviceFault && !IsPersistenceFault &&
        _waitForFaultProductRemoval &&
        Volatile.Read(ref _discardRequiredForFault) != 0;

    private bool IsPassResultHeldDuringRemoval =>
        !IsDeviceFault && !IsPersistenceFault &&
        _waitForProductRelease &&
        Volatile.Read(ref _passRemovalArmed) != 0 &&
        !_waterProofEquipmentErrorAwaitingRemoval &&
        Volatile.Read(ref _passRemovalStarted) == 0 &&
        Volatile.Read(ref _passProductRemoved) == 0;

    private bool IsFinalPassPresentation =>
        !IsDeviceFault && !IsPersistenceFault && ResultStatusText == "PASS" &&
        State.StartsWith("PASS", StringComparison.OrdinalIgnoreCase) &&
        ((CurrentProductionPhase == ProductionPhase.Completed &&
          !IsProductRemovalPending) ||
         IsPassResultHeldDuringRemoval);

    private bool IsWaitingProductPresentation =>
        !IsDeviceFault && !IsPersistenceFault &&
        (ResultStatusText == "LẮP SẢN PHẨM" ||
         (IsWaitingMasterSample && ResultStatusText == MasterSampleRequestText)) &&
        !_presentationCycleStarted &&
        !_engine.HasRealtimePresentationProductActivity &&
        ((CurrentProductionRuntimeState == ProductionRuntimeState.WaitingForProduct &&
          CurrentProductionPresentationMode == ProductionPresentationMode.Waiting) ||
         (CurrentProductionPhase == ProductionPhase.Continuity &&
          !_presentationCycleStarted)) &&
        CurrentProbePresentationState is ProbePresentationState.Inactive or ProbePresentationState.Released &&
        !IsProbeOwningProductionPresentation() &&
        !IsProductRemovalPending &&
        CurrentProductionPhase is ProductionPhase.WaitingProduct or ProductionPhase.Continuity;

    private void RaiseCenterPresentation()
    {
        Raise(nameof(ResultStatusText));
        Raise(nameof(StateBackground));
        Raise(nameof(StateForeground));
        Raise(nameof(IsPassStatusLedHeld));
        Raise(nameof(CenterResultText));
        Raise(nameof(IsCenterResultVisible));
        Raise(nameof(IsCenterPassPresentation));
    }

    private void ResetProductPresentationCycle()
    {
        _missingConnectionConfirmation.Reset();
        _presentationCycleStarted = false;
        RaiseCenterPresentation();
    }

    private bool IsProbeOwningProductionPresentation()
    {
        ProbePresentationState probeState = CurrentProbePresentationState;
        if (probeState is ProbePresentationState.Candidate or ProbePresentationState.Touch ||
            _probeStateTracker.HasTrackedContacts ||
            Volatile.Read(ref _inlineProbeContactIo) != 0)
        {
            return true;
        }

        lock (_probePreviewGate)
            return _pendingProductionProbePreview is not null;
    }

    public string ResultStatusText
    {
        get
        {
            if (IsDeviceFault || IsPersistenceFault)
                return ProductionPresentationService.GetResultStatusText(this);
            if (ProductionPresentationService.IsSpecificSystemError(State))
            {
                if (IsMasterSequenceActive && State.StartsWith("LỖI", StringComparison.OrdinalIgnoreCase) &&
                    MasterStatus.StartsWith("MASTER ĐÃ LƯU PASS", StringComparison.OrdinalIgnoreCase))
                    return MasterStatus;
                return ProductionPresentationService.GetResultStatusText(this);
            }
            if (WrongWiringRemovalStatusText is string wrongWiringStatus)
                return wrongWiringStatus;
            if (SelectedOperationTabIndex == 2 && _pendingLeakFailureMeasurements is not null &&
                !IsDeviceFault && !IsPersistenceFault)
                return "KIỂM TRA KÍN NƯỚC KHÔNG ĐẠT";
            if (IsMasterSequenceActive && !IsDeviceFault && !IsPersistenceFault &&
                !_dailyMasterAwaitingRemoval &&
                ((MasterState == MasterSequenceState.EjectingGoodMaster && _masterGoodVerified) ||
                 (MasterState == MasterSequenceState.EjectingBadMaster && _masterBadVerified)))
                return MasterSampleRequestText;
            if (IsMasterSequenceActive && !IsDeviceFault && !IsPersistenceFault &&
                !_dailyMasterAwaitingRemoval && MasterState == MasterSequenceState.TestingGoodMaster &&
                Volatile.Read(ref _masterWaterProofSequenceActive) != 0)
            {
                if (MasterStatus.Contains("THÁO CONNECTOR LEAK", StringComparison.OrdinalIgnoreCase))
                    return "SẢN PHẨM KHÔNG ĐẠT\nTHÁO CONNECTOR LEAK";
                if (MasterStatus.Contains("LẮP LẠI CONNECTOR LEAK", StringComparison.OrdinalIgnoreCase))
                    return MasterSampleRequestText + "\nLẮP LẠI CONNECTOR LEAK";
            }
            if (!IsMasterSequenceActive || IsDeviceFault || IsPersistenceFault ||
                _dailyMasterAwaitingRemoval || IsProductRemovalPending)
                return ProductionPresentationService.GetResultStatusText(this);

            if (MasterState == MasterSequenceState.TestingGoodMaster &&
                State.Equals("MASTER PASS - FAIL", StringComparison.OrdinalIgnoreCase))
                return ProductionPresentationService.RejectedProductRemovalText;

            if (State.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
                State.StartsWith("LỖI", StringComparison.OrdinalIgnoreCase) ||
                MasterStatus.StartsWith("LỖI", StringComparison.OrdinalIgnoreCase) ||
                MasterStatus.Contains(" - LỖI", StringComparison.OrdinalIgnoreCase) ||
                MasterStatus.Contains("KHÔNG ĐẠT", StringComparison.OrdinalIgnoreCase) ||
                MasterStatus.Contains("KHÔNG HỢP LỆ", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(MasterStatus) ? State : MasterStatus;

            if (MasterStatus.Contains("LEAK", StringComparison.OrdinalIgnoreCase))
            {
                string leakAction = MasterStatus.Contains("THÁO CONNECTOR", StringComparison.OrdinalIgnoreCase)
                    ? "THÁO CONNECTOR LEAK"
                    : MasterStatus.Contains("LẮP LẠI CONNECTOR", StringComparison.OrdinalIgnoreCase)
                        ? "LẮP LẠI CONNECTOR LEAK" : "ĐANG TEST LEAK";
                if (leakAction == "THÁO CONNECTOR LEAK")
                    return "SẢN PHẨM KHÔNG ĐẠT\n" + leakAction;
                return MasterSampleRequestText + "\n" + leakAction;
            }
            return MasterSampleRequestText;
        }
    }

    /// <summary>
    /// PASS và mọi mẫu đã xác nhận dùng xanh lá; các trạng thái khác
    /// lấy màu từ chính sách hiển thị hiện tại.
    /// </summary>
    public string StateBackground =>
        WrongWiringRemovalStatusText is not null ||
        (SelectedOperationTabIndex == 2 && _pendingLeakFailureMeasurements is not null) ||
        ResultStatusText == ProductionPresentationService.RejectedProductRemovalText ||
        ResultStatusText == "SẢN PHẨM KHÔNG ĐẠT\nTHÁO CONNECTOR LEAK"
            ? "#C62828"
            : ResultStatusText.StartsWith("HOÀN THÀNH KIỂM TRA MẪU ", StringComparison.Ordinal)
                ? "#2AA84A"
                : ProductionPresentationService.GetStateBackground(this);

    public string StateForeground =>
        ProductionPresentationService.GetStateForeground(StateBackground, ResultStatusText == "ĐANG KIỂM TRA");

    bool IProductionPresentationState.IsPassResultHeldDuringRemoval =>
        IsPassResultHeldDuringRemoval;
    bool IProductionPresentationState.IsWaitingProductRemovalPhase =>
        CurrentProductionPhase == ProductionPhase.WaitingProductRemoval;
    bool IProductionPresentationState.IsWaitingOrContinuityPhase =>
        CurrentProductionPhase is ProductionPhase.WaitingProduct or ProductionPhase.Continuity;
    bool IProductionPresentationState.WaitForFaultProductRemoval =>
        _waitForFaultProductRemoval;
    bool IProductionPresentationState.DiscardRequiredForFault =>
        Volatile.Read(ref _discardRequiredForFault) != 0;
    bool IProductionPresentationState.PresentationCycleStarted =>
        _presentationCycleStarted;
    bool IProductionPresentationState.HasProductActivity =>
        _engine.HasRealtimePresentationProductActivity;
    bool IProductionPresentationState.IsWaitingMasterSample => IsWaitingMasterSample;

    public string Lot
    {
        get => _lot;
        private set => Set(ref _lot, value);
    }

    public string KeysightResource
    {
        get => _keysightResource;
        set => Set(ref _keysightResource, value);
    }

    public string HardwareStatus
    {
        get => _hardwareStatus;
        set => Set(ref _hardwareStatus, value);
    }

    public bool IsBoardConnected => _board.IsConnected;

    /// <summary>
    /// Bo không sẵn sàng ngay từ lúc khởi động. Ứng dụng vẫn cho phép nạp mã và
    /// xem TestView, nhưng tuyệt đối không ARM test, nhận scan hay điều khiển relay.
    /// Mất kết nối sau khi bo đã chạy vẫn đi theo DeviceFault.
    /// </summary>
    public bool IsBoardStartupUnavailable => Volatile.Read(ref _boardStartupUnavailable) != 0;

    public bool LastProductionConfigurationSyncSucceeded { get; private set; }

    public string LastProductionConfigurationSyncMessage { get; private set; } = string.Empty;

    public bool RequiresProductionScanSynchronization =>
        _board.AppliedScanCapacity is not BoardCapacity appliedCapacity ||
        appliedCapacity.StartScanParameter != _board.Capacity.StartScanParameter ||
        appliedCapacity.TotalIoCapacity != _board.Capacity.TotalIoCapacity;

    public string BoardConnectionMessage
    {
        get => _boardConnectionMessage;
        private set
        {
            if (Set(ref _boardConnectionMessage, value))
            {
                Raise(nameof(HasBoardConnectionError));
            }
        }
    }

    /// <summary>
    /// Dùng để tự động ẩn/hiện thanh cảnh báo lỗi kết nối trong TestWindow.
    /// </summary>
    public bool HasBoardConnectionError =>
        !string.IsNullOrWhiteSpace(BoardConnectionMessage);

    public string? CurrentModelPath
    {
        get => _currentModelPath;
        private set => Set(ref _currentModelPath, value);
    }

    public int Total
    {
        get => _total;
        set
        {
            if (Set(ref _total, value))
            {
                Raise(nameof(Rate));
            }
        }
    }

    public int Pass
    {
        get => _pass;
        set
        {
            if (Set(ref _pass, value))
            {
                Raise(nameof(Rate));
            }
        }
    }

    public int Fail
    {
        get => _fail;
        set
        {
            if (Set(ref _fail, value))
            {
                Raise(nameof(Rate));
            }
        }
    }

    // Htdrv gốc hiển thị/đếm theo từng dòng pin map đang còn trên bảng.
    // Chưa nối là trạng thái hiển thị thao tác, không phải OPEN fault/FAIL.
    public int OpenCount => _cachedOpenCount;

    public int WrongCount => _cachedWrongCount;

    public string WrongCountText => IsMasterBadPhase
        ? $"{MasterDetectedFaultCount}/{MasterRequiredFaultCount}"
        : WrongCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public int ShortCount => _cachedShortCount;

    public int WiringFaultCount => WrongCount + ShortCount;

    public int CurrentFaultCount => OpenCount + WrongCount + ShortCount;
    private bool _showFaultIoColumns = true;
    public bool ShowFaultIoColumns => _showFaultIoColumns;

    public int PassedNetworkCount =>
        _engine.PassedNetCount;

    public int ExpectedNetworkCount =>
        _engine.ExpectedNetCount;

    public string NetworkProgress => IsOpenMasterSample
        ? $"{_masterOpenExpectedTotal}/{(_masterFaultCollectionLocked
            ? Math.Max(0, _masterOpenExpectedTotal - MasterDetectedFaultCount)
            : _engine.GetMasterConnectedConnectionCount())}"
        : IsMasterBadPhase ? WrongCountText : $"{PassedNetworkCount}/{ExpectedNetworkCount}";

    public string ActiveFaultTitle
    {
        get
        {
            if (IsMasterSequenceActive)
                return NormalizeSingleLine(State);

            if (State.Equals("PASS", StringComparison.OrdinalIgnoreCase))
                return "PASS";

            FaultDetail? fault = GetVisiblePrimaryFault();
            return fault is null
                ? State
                : FaultDisplayFormatter.OperatorInstruction(fault.Type);
        }
    }

    private static string NormalizeSingleLine(string? value) =>
        (value ?? string.Empty)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " • ", StringComparison.Ordinal)
            .Trim();

    public string ActiveFaultMessage
    {
        get
        {
            if (IsMasterSequenceActive)
                return MasterStatus;

            FaultDetail? fault = GetVisiblePrimaryFault();
            if (fault is null)
                return string.Empty;

            if (fault.Type == ProductFaultType.OpenCircuit)
                return string.IsNullOrWhiteSpace(fault.WireName)
                    ? fault.Message
                    : $"Dây {fault.WireName} chưa kết nối";

            if (fault.Type == ProductFaultType.ResistanceOutOfRange)
                return fault.Message;

            return fault.Message;
        }
    }

    public string ActiveFaultExpectedText
    {
        get
        {
            FaultDetail? fault = GetVisiblePrimaryFault();
            if (fault?.ExpectedSourceIo is not int source || fault.ExpectedTargetIo is not int target)
                return string.Empty;
            return $"Tiêu chuẩn: {DescribeIoCompact(source)}  →  {DescribeIoCompact(target)}";
        }
    }

    public string ActiveFaultActualText
    {
        get
        {
            FaultDetail? fault = GetVisiblePrimaryFault();
            if (fault is null)
                return string.Empty;

            if (fault.ActualSourceIo is int source && fault.ActualTargetIo is int target)
                return $"Thực tế: {DescribeIoCompact(source)}  →  {DescribeIoCompact(target)}";

            if (fault.Type == ProductFaultType.ShortCircuit && fault.RelatedIos.Length > 1)
                return "Thực tế: " + string.Join("  ↔  ", fault.RelatedIos.Select(DescribeIoCompact));

            return string.Empty;
        }
    }

    public string ActiveFaultBackground
    {
        get
        {
            if (IsMasterSequenceActive)
                return StateBackground;

            FaultDetail? fault = GetVisiblePrimaryFault();
            if (State.Equals("PASS", StringComparison.OrdinalIgnoreCase))
                return "#58D36B";
            return fault?.Type switch
            {
                ProductFaultType.ShortCircuit => "#D32F2F",
                ProductFaultType.WrongWiring => "#E53935",
                ProductFaultType.OpenCircuit => "#F28C28",
                ProductFaultType.ResistanceOutOfRange => "#E53935",
                ProductFaultType.WaterProofLeak => "#E53935",
                _ => StateBackground
            };
        }
    }

    public string ActiveFaultForeground =>
        IsMasterSequenceActive || GetVisiblePrimaryFault() is null || State.Equals("PASS", StringComparison.OrdinalIgnoreCase)
            ? StateForeground
            : "#FFFFFF";

    public string ModelName =>
        _model?.ModelName ?? string.Empty;

    public IReadOnlyList<string> CurrentConnectorIds => _model?.Connectors
        .Select(connector => connector.ConnectorId)
        .Where(connector => !string.IsNullOrWhiteSpace(connector))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray() ?? [];

    public string PartNumber =>
        _model?.PartNumber ?? string.Empty;

    public string ProductName =>
        _model?.ProductName ?? string.Empty;

    public string VehicleType =>
        _model?.VehicleType ?? string.Empty;

    public string CustomerCode =>
        _model?.CustomerCode ?? string.Empty;

    public string Eco => _model?.Eco ?? string.Empty;
    public string Nco => _model?.Nco ?? string.Empty;
    public string Alc => _model?.Alc ?? string.Empty;

    public int ItemHeight => Math.Clamp(_productionSettings.ItemHeight, 30, 44);
    public int ScrollDelay => Math.Clamp(_productionSettings.ScrollDelay, 0, 5000);
    public int PageDelay => Math.Clamp(_productionSettings.PageDelay, 0, 5000);
    public bool ShowTitle => _productionSettings.ShowTitle;
    public bool ShowConnector => _productionSettings.ShowConnector;

    public PinRecord? FindPinByIo(int io) =>
        _pinsByIoLookup[io].FirstOrDefault();

    /// <summary>
    /// V12.9: lookup 1 -> N, không làm mất duplicate mapping khi một Global IO
    /// xuất hiện ở nhiều connector/pin trong THT.
    /// </summary>
    public IReadOnlyList<PinRecord> FindPinsByIo(int io) =>
        _pinsByIoLookup[io].ToArray();

    /// <summary>
    /// Trả các I/O cùng một tên dây/network với chân đang dò. TestPin dùng
    /// thông tin này để hiển thị đúng kiểu máy gốc: IO hiện tại + tên dây +
    /// màu + chân đó đang ghép với I/O nào trong file THT.
    /// </summary>
    public IReadOnlyList<int> FindRelatedIo(int io, string? wireName)
    {
        ProductModel? model = _model;
        if (model is null)
            return Array.Empty<int>();

        // V12.4: CLIP phải tra theo topology, không phụ thuộc WireName vì các
        // row AO/aN trong THT thực tế có thể để trống tên dây.
        if (model.Clip is not null)
        {
            IEnumerable<ClipBranch> clipBranches = model.Clip.Branches.Where(branch =>
                io == model.Clip.CommonIo ||
                io == branch.TargetIo);

            int[] clipRelated = clipBranches
                .SelectMany(branch => new[]
                {
                    model.Clip.CommonIo,
                    branch.TargetIo
                })
                .Where(candidate => candidate != io)
                .Distinct()
                .OrderBy(candidate => candidate)
                .ToArray();

            if (clipRelated.Length > 0)
                return clipRelated;
        }

        if (string.IsNullOrWhiteSpace(wireName))
            return Array.Empty<int>();

        string name = wireName.Trim();

        WireNet? net = model.Nets.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase) ||
            candidate.Pins.Any(pin =>
                string.Equals(pin.WireName?.Trim(), name, StringComparison.OrdinalIgnoreCase)));

        IEnumerable<int> related = net is not null
            ? net.IoNumbers
            : model.Pins
                .Where(pin =>
                    string.Equals(pin.WireName?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                .Select(pin => pin.IoNumber);

        return related
            .Where(candidate => candidate != io)
            .Distinct()
            .OrderBy(candidate => candidate)
            .ToArray();
    }

    public double Rate =>
        Total == 0 ? 0 : 100.0 * Pass / Total;

    public long DailyTestCount
    {
        get => _dailyTestCount;
        private set => Set(ref _dailyTestCount, value);
    }

    public long MonthlyTestCount
    {
        get => _monthlyTestCount;
        private set => Set(ref _monthlyTestCount, value);
    }

    public long LifetimeTestCount
    {
        get => _lifetimeTestCount;
        private set => Set(ref _lifetimeTestCount, value);
    }

    public long ProbeCycleCount
    {
        get => _probeCycleCount;
        private set
        {
            if (Set(ref _probeCycleCount, value))
            {
                Raise(nameof(ProbeCycleText));
                Raise(nameof(ProbeMaintenanceDue));
                Raise(nameof(ProbeMaintenanceStatus));
                Raise(nameof(ProbeMaintenanceBackground));
            }
        }
    }

    public long ProbeReplacementThreshold => Math.Max(1, _productionSettings.ProbeReplacementThreshold);
    public string TestViewLanguage => TestViewText.NormalizeLanguage(_productionSettings.TestViewLanguage);

    private static string FormatProbeCycleNumber(long value) =>
        value.ToString(
            "N0",
            System.Globalization.CultureInfo.GetCultureInfo("vi-VN"));

    public string ProbeCycleText =>
        $"{FormatProbeCycleNumber(ProbeCycleCount)}/{FormatProbeCycleNumber(ProbeReplacementThreshold)}";
    public bool ProbeMaintenanceDue => ProbeCycleCount >= ProbeReplacementThreshold;
    public string ProbeMaintenanceStatus => ProbeMaintenanceDue
        ? "ĐẾN CHU KỲ THAY PROBE PIN"
        : "PROBE PIN ĐANG TRONG CHU KỲ SỬ DỤNG";
    public string ProbeMaintenanceBackground => ProbeMaintenanceDue ? "#C62828" : "#16734B";

    public MasterSequenceState MasterState
    {
        get => _masterSequenceState;
        private set
        {
            if (Set(ref _masterSequenceState, value))
            {
                if (value is MasterSequenceState.WaitingGoodMaster or MasterSequenceState.WaitingBadMaster or
                    MasterSequenceState.TestingBadMaster or MasterSequenceState.Completed)
                {
                    Resistance.Clear();
                    ResistanceDisplayRows.Clear();
                    SelectedOperationTabIndex = 0;
                }
                if (value is MasterSequenceState.EjectingGoodMaster or MasterSequenceState.EjectingBadMaster)
                {
                    ResetMasterSampleRemovalObservation();
                }
                Raise(nameof(MasterSampleRequestText));
                Raise(nameof(IsOpenMasterSample));
                Raise(nameof(IsOpenMasterSampleAccepted));
                Raise(nameof(MasterOpenProgressText));
                Raise(nameof(IsMasterSampleAccepted));
                Raise(nameof(MasterSampleProgressText));
                Raise(nameof(IsMasterSequenceActive));
                Raise(nameof(IsMasterBadPhase));
                Raise(nameof(ProductionEnabled));
                Raise(nameof(ResultStatusText));
                Raise(nameof(StateBackground));
                Raise(nameof(StateForeground));
                RaiseCenterPresentation();
                Raise(nameof(WrongCountText));
                Raise(nameof(NetworkProgress));
                RaiseActiveFault();
            }
        }
    }

    public bool MasterApproved
    {
        get => _masterApproved;
        private set
        {
            if (Set(ref _masterApproved, value))
            {
                Raise(nameof(IsMasterSequenceActive));
                Raise(nameof(ProductionEnabled));
                Raise(nameof(ResultStatusText));
                Raise(nameof(WrongCountText));
                Raise(nameof(NetworkProgress));
                Raise(nameof(IsMasterSampleAccepted));
                Raise(nameof(MasterSampleProgressText));
                RaiseActiveFault();
            }
        }
    }

    public bool ProductionEnabled => MasterApproved;
    public bool IsIoMappingMode => _model is not null && _engine.ExpectedNetCount == 0;
    public ProbePresentationState CurrentProbePresentationState =>
        (ProbePresentationState)Volatile.Read(ref _probePresentationState);
    public ProductionPresentationMode CurrentProductionPresentationMode =>
        (ProductionPresentationMode)Volatile.Read(ref _productionPresentationMode);
    public bool IsMasterSequenceActive => _model is not null && !MasterApproved;
    private bool IsWaitingMasterSample =>
        IsMasterSequenceActive &&
        MasterState is (MasterSequenceState.WaitingGoodMaster or MasterSequenceState.WaitingBadMaster) &&
        !_engine.HasRealtimePresentationProductActivity;
    public bool IsMasterBadPhase => MasterState is
        MasterSequenceState.WaitingBadMaster or
        MasterSequenceState.TestingBadMaster or
        MasterSequenceState.EjectingBadMaster;

    public int MasterRequiredFaultCount => _masterRequiredFaultCount;
    public int MasterDetectedFaultCount => _masterDetectedFaultKeys.Count;

    public string MasterStatus
    {
        get => _masterStatus;
        private set
        {
            if (Set(ref _masterStatus, value))
            {
                RaiseActiveFault();
            }
        }
    }

    public int SelectedOperationTabIndex
    {
        get => _selectedOperationTabIndex;
        set
        {
            // NG samples validate wiring only. Never reopen the previous good
            // sample's resistance table through a delayed presentation update.
            if (value == 1 && IsMasterSequenceActive && IsMasterBadPhase)
                value = 0;
            if (Set(ref _selectedOperationTabIndex, value))
            {
                if (value == 0)
                {
                    FinalWaterProofRows.Clear();
                    _pendingLeakFailureMeasurements = null;
                }
                Raise(nameof(ResultStatusText));
                Raise(nameof(StateBackground));
                Raise(nameof(StateForeground));
                RaiseCenterPresentation();
            }
        }
    }

    public AsyncRelayCommand ConnectKeysightCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand MeasureCommand { get; }
    public AsyncRelayCommand CompleteCommand { get; }
    public AsyncRelayCommand Relay1Command { get; }
    public AsyncRelayCommand Relay2Command { get; }
    public AsyncRelayCommand RelaysOffCommand { get; }
    public AsyncRelayCommand RetryLabelCommand { get; }
    public AsyncRelayCommand ReprintLabelCommand { get; }
    public bool IsOpenMasterSample => IsMasterBadPhase && _masterSampleType == MasterSampleType.OpenCircuit;
    public bool IsOpenMasterSampleAccepted => IsOpenMasterSample && _masterBadVerified &&
        _masterFaultCollectionLocked && !IsDeviceFault && !IsPersistenceFault;
    public string MasterOpenProgressText => NetworkProgress + (IsOpenMasterSampleAccepted ? " • OK" : string.Empty);
    public bool IsMasterSampleAccepted => IsMasterSequenceActive && !IsDeviceFault && !IsPersistenceFault &&
        (IsMasterBadPhase ? _masterBadVerified && _masterFaultCollectionLocked :
            MasterState == MasterSequenceState.EjectingGoodMaster && _masterGoodVerified);
    // This is a fault counter, not a connected-pin counter. All NG samples
    // share detected/required progress; good samples retain production counts.
    public string MasterSampleProgressText => IsMasterBadPhase
        ? WrongCountText
        : CurrentFaultCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string LabelStatusText
    {
        get => _labelStatusText;
        private set
        {
            if (Set(ref _labelStatusText, value)) Raise(nameof(HomePrinterStatusText));
        }
    }

    public bool IsLabelPrinterConnected => _labelPrintService.IsConnected;

    public string LabelPrinterConnectedPort => _labelPrintService.ConnectedPort;

    public bool CanRetryLabel
    {
        get
        {
            lock (_labelStateGate)
                return _failedLabelPrint is not null;
        }
    }

    public bool CanReprintLabel
    {
        get
        {
            lock (_labelStateGate)
                return _lastSuccessfulLabelPrint is not null;
        }
    }

    public TestViewModel(
        MainViewModel main,
        TestEngine engine,
        IBoardTransport board,
        KeysightVisaService visa,
        WaterProofSerialService waterProof,
        AppSettings settings,
        ProductionSettings productionSettings,
        LegacyPhtHistoryService? legacyHistory = null,
        bool requireStartupIoClear = true,
        LabelPrintService? labelPrintService = null,
        Func<bool, Task>? passSoundPlayback = null,
        Func<WaterProofModelSettings, CancellationToken, Task<WaterProofRunResult>>? waterProofRun = null,
        Func<string, Task<bool>>? verifyProbeMaintenancePassword = null,
        Action<Exception, string, string?>? hardwareFaultReport = null)
    {
        // Cache before scheduling workers: CTS.Token throws after CTS disposal.
        _lifetimeToken = _lifetimeCts.Token;
        _main = main;
        _engine = engine;
        _board = board;
        _scanSupervisor = new ScanSupervisor(_board, AddLog);
        _visa = visa;
        _waterProof = waterProof;
        _waterProofRunOverride = waterProofRun;
        _settings = settings;
        _productionSettings = productionSettings;
        _keysightReconnect = new PeripheralReconnectWorker("Keysight", async ct =>
        {
            ct.ThrowIfCancellationRequested();
            await Task.Run(() => _visa.ConnectAutomatic(_settings.Keysight.Resource));
        }, _lifetimeToken);
        _leakReconnect = new PeripheralReconnectWorker("Leak", async ct =>
        {
            WaterProofMachineSettings machine = Volatile.Read(ref _leakReconnectSettings)!;
            if (!string.IsNullOrWhiteSpace(LabelPrinterConnectedPort) &&
                string.Equals(machine.PortName, LabelPrinterConnectedPort, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Leak COM đang được máy in sử dụng.");
            await _waterProof.EnsureConnectedAsync(machine, ct);
        }, _lifetimeToken);
        _verifyProbeMaintenancePassword = verifyProbeMaintenancePassword ??
            (password => Task.Run(() => SettingsAccessService.Current.VerifyAdmin(password)));
        _writeHardwareFaultReport = hardwareFaultReport ?? ((exception, source, context) =>
        {
            if (Application.Current is not null)
                CrashReportService.Write(exception, source, context);
        });
        _labelPrintService = labelPrintService ?? new LabelPrintService();
        _playProductionPassSound = passSoundPlayback ?? _sound.PlayTestOkAsync;
        ResistanceDisplayRows.CollectionChanged += (_, _) => RebuildInspectionResultRows();
        FinalWaterProofRows.CollectionChanged += (_, _) => RebuildInspectionResultRows();

        // ALWAYS_PROBE_2026-09-05:
        // Test pointer không còn là tùy chọn vận hành. Que dò luôn hoạt động.
        // Giữ property legacy = true để các service/code cũ còn đọc UseTestPointer
        // cũng nhận đúng hành vi, nhưng UI không còn cho bật/tắt nữa.
        _productionSettings.UseTestPointer = true;

        _legacyHistory = legacyHistory ?? new LegacyPhtHistoryService();
        _requireStartupIoClear = requireStartupIoClear;
        _lotSequence = new LotSequenceService(_productionSettings);
        UpdateDailyLotDisplay();
        // App sở hữu lifecycle của AppSoundService. Không initialize audio trong
        // constructor ViewModel vì constructor chạy trước frame render đầu tiên.
        _keysightResource =
            settings.Keysight.Resource ?? string.Empty;

        // D2XX reader must never execute TestEngine/UI work inline. All board
        // frames are serialized on this VM-owned worker so the USB reader can
        // continue draining the FTDI queue even if WPF is busy rendering.
        // Headless self-tests have no WPF Dispatcher and use an in-memory board.
        // Keep those deterministic; the production WPF/D2XX path always owns the
        // dedicated worker so the FTDI reader never runs engine or UI work inline.
        _processBoardFramesInline = Application.Current?.Dispatcher is null;
        _boardFrameWorkerTask = _processBoardFramesInline
            ? Task.CompletedTask
            : Task.Run(() => BoardFrameWorkerLoopAsync(_lifetimeToken));

        _engine.Changed += OnEngineChanged;
        _engine.ResistanceChannelMeasurementStarted += OnResistanceChannelMeasurementStarted;
        _board.Log += OnBoardLog;
        _board.FrameReceived += OnBoardFrameReceived;
        _board.ProductionProbePreviewReceived += OnProductionProbePreviewReceived;
        _waterProof.Log += OnWaterProofLog;

        // FileSystemWatcher được tạo sau first-render trong InitializeCoreAsync,
        // không làm nặng constructor của MainWindow/TestViewModel.
        RebuildActiveCards();

        ConnectKeysightCommand =
            new AsyncRelayCommand(ConnectKeysightAsync);

        StopCommand =
            new AsyncRelayCommand(StopTestAsync);

        MeasureCommand =
            new AsyncRelayCommand(MeasureResistanceAsync);

        CompleteCommand =
            new AsyncRelayCommand(CompleteTestAsync);

        Relay1Command =
            new AsyncRelayCommand(async () =>
            {
                await WaitForResistanceRecoveryAsync(_lifetimeToken);
                if (!EnsureManualBoardReady("thử Relay 1", requireD2xxRelay: true))
                    return;

                int relay1Ms = Math.Clamp(_productionSettings.Relay1JigPulseMs, 50, 5_000);
                AddLog($"THỬ RELAY 1 vật lý: pulse 1 lần ({relay1Ms} ms)");
                await _engine.PulsePhysicalRelayAsync(1);
                AddLog("Relay 1 OFF - đã cưỡng bức về trạng thái chờ.");
            });

        Relay2Command =
            new AsyncRelayCommand(async () =>
            {
                await WaitForResistanceRecoveryAsync(_lifetimeToken);
                if (!EnsureManualBoardReady("thử Relay 2", requireD2xxRelay: true))
                    return;

                int relay2Ms = Math.Clamp(_productionSettings.Relay2MarkingPulseMs, 50, 5_000);
                AddLog($"THỬ RELAY 2 vật lý: pulse 1 lần ({relay2Ms} ms)");
                await _engine.PulsePhysicalRelayAsync(2);
                AddLog("Relay 2 OFF - đã cưỡng bức về trạng thái chờ.");
            });

        RelaysOffCommand =
            new AsyncRelayCommand(async () =>
            {
                await WaitForResistanceRecoveryAsync(_lifetimeToken);
                if (!EnsureManualBoardReady("tắt relay", requireD2xxRelay: true))
                    return;

                await _board.AllRelaysOffAsync();
                AddLog("Tất cả relay OFF");
            });

        RetryLabelCommand = new AsyncRelayCommand(RetryLastFailedLabelAsync, () => CanRetryLabel);
        ReprintLabelCommand = new AsyncRelayCommand(ReprintLastSuccessfulLabelAsync, () => CanReprintLabel);

    }

    private bool EnsureManualBoardReady(string action, bool requireD2xxRelay = false)
    {
        if (IsDeviceFault) return false;
        if (!_board.IsConnected)
        {
            ReportBoardUnavailableForOperatorAction($"Manual:{action}");
            return false;
        }

        return true;
    }

    public async Task EnterManualModeAsync()
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        if (!CanEnterManualMode)
            throw new InvalidOperationException(
                "Không thể bật Manual khi đang kiểm tra. Hãy kết thúc chu kỳ trước.");

        Interlocked.Exchange(ref _manualModeActive, 1);
        CancelCycleOperations();
        ResetManualProbeSession("enter-manual-mode");
        SwitchRuntimeMode(RuntimeMode.Background);
        Interlocked.Exchange(ref _probeSessionActive, 0);
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _masterEjectStarted, 0);
        Interlocked.Exchange(ref _masterWaterProofSequenceActive, 0);
        Interlocked.Exchange(ref _masterWaterProofPassedChannelsMask, 0);
        _cycleActive = false;
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        _productDetectedThisCycle = false;
        _sound.SetWiringFaultAlarm(false);
        _sound.StopAll();
        _engine.SetFrameProcessingEnabled(false);

        if (_board.IsConnected)
        {
            if (_board.IsScanning)
                await StopScanIntentionallyAsync("ManualMode");
            await _board.AllRelaysOffAsync();
        }

        Volatile.Write(ref _manualActiveRelay, 0);
        State = "MANUAL";
        Raise(nameof(IsManualModeActive));
        Raise(nameof(CanEnterManualMode));
        AddLog("MANUAL TỰ ĐỘNG ON - thao tác relay tay, tất cả relay đã OFF an toàn.");
    }

    public bool IsProductRemovalPending =>
        Volatile.Read(ref _productRemovalPending) != 0;

    public IReadOnlyList<StartupIoContactPair> MainRemovalContacts { get; private set; } =
        Array.Empty<StartupIoContactPair>();
    public IReadOnlyList<FaultRow> MainRemovalRows { get; private set; } = Array.Empty<FaultRow>();
    private ProductModel? _mainRemovalRowsModel;
    private long _mainRemovalContactsRevision;

    private void UpdateMainRemovalContacts(IReadOnlyList<StartupIoContactPair> pairs, long generation)
    {
        long revision = Interlocked.Increment(ref _mainRemovalContactsRevision);
        InvokeUi(() =>
        {
            if (generation != Volatile.Read(ref _runtimeGeneration) ||
                revision != Volatile.Read(ref _mainRemovalContactsRevision) ||
                (ReferenceEquals(_mainRemovalRowsModel, _model) && MainRemovalContacts.SequenceEqual(pairs)))
                return;

            MainRemovalContacts = pairs;
            MainRemovalRows = BuildRemovalContactRows(pairs);
            _mainRemovalRowsModel = _model;
            Raise(nameof(MainRemovalContacts));
            Raise(nameof(MainRemovalRows));
        });
    }

    private IReadOnlyList<FaultRow> BuildRemovalContactRows(IReadOnlyList<StartupIoContactPair> pairs)
    {
        var rows = new List<FaultRow>();
        foreach (StartupIoContactPair pair in pairs)
        {
            bool firstRowOfPair = true;
            foreach (int io in new[] { pair.FirstIo, pair.SecondIo })
            {
                ClipTopology? clip = _model?.Clip;
                ClipBranch? branch = clip?.Branches.FirstOrDefault(item => item.TargetIo == io);
                PinRecord? clipPin = clip?.CommonIo == io ? clip.CommonPin : branch?.TargetPin ?? branch?.ClipPin;
                PinRecord?[] pins = FindPinsByIo(io).Cast<PinRecord?>().DefaultIfEmpty(clipPin).ToArray();
                foreach (PinRecord? pin in pins)
                {
                    string wireName = pin?.WireName ?? string.Empty;
                    if (clipPin is not null && (string.IsNullOrWhiteSpace(wireName) ||
                        wireName.StartsWith("CLIP-", StringComparison.OrdinalIgnoreCase) ||
                        wireName.StartsWith("CLIP ", StringComparison.OrdinalIgnoreCase)))
                    {
                        wireName = branch?.Name ?? new[] { clip!.CommonPin.PinType, clip.CommonPin.PinNumber, "A0" }
                            .First(value => !string.IsNullOrWhiteSpace(value));
                    }
                    rows.Add(new FaultRow
                    {
                        Kind = FaultKind.Info,
                        Io = io,
                        IoTextOverride = $"IO{io}",
                        ActualSourceIo = pair.FirstIo,
                        ActualTargetIo = pair.SecondIo,
                        RelatedIos = [pair.FirstIo, pair.SecondIo],
                        Connector = pin?.Connector ?? string.Empty,
                        Pin = pin?.PinNumber ?? string.Empty,
                        WireName = wireName,
                        Color = pin?.Color ?? string.Empty,
                        Section = pin?.Section ?? string.Empty,
                        IoCnPnOverride = pin is null ? $"IO{io}" : $"IO{io}-{pin.Connector}-{pin.PinNumber}",
                        IsNetworkStart = firstRowOfPair && rows.Count > 0
                    });
                    firstRowOfPair = false;
                }
            }
        }
        return rows;
    }
    public bool HasProductOnTestTable =>
        !IsEquipmentErrorTableConfirmedClear && (IsProductRemovalPending ||
        _engine.HasProductActivity ||
        _engine.GetProductEvidenceSnapshot().ValidProductEvidence ||
        // Ejection resets the engine snapshot before the sample is removed.
        // Keep its physical-presence latch until real scan frames confirm removal.
        ((MasterState is MasterSequenceState.EjectingGoodMaster or MasterSequenceState.EjectingBadMaster) &&
         Volatile.Read(ref _masterRemovalConfirmed) == 0));

    private void SetProductRemovalPending(bool pending)
    {
        if (!pending)
            UpdateMainRemovalContacts(Array.Empty<StartupIoContactPair>(), Volatile.Read(ref _runtimeGeneration));

        if (pending && Volatile.Read(ref _resultRecordedThisCycle) != 0)
            MarkProductRemovalStarted();

        int next = pending ? 1 : 0;
        if (Interlocked.Exchange(ref _productRemovalPending, next) != next)
        {
            Raise(nameof(IsProductRemovalPending));
            RaiseCenterPresentation();
        }
    }

    public async Task ExitManualModeAsync(bool outputsAlreadyOff = false)
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        await _manualRelayGate.WaitAsync();
        try
        {
            if (!IsManualModeActive)
                return;
            if (_board.IsConnected && !outputsAlreadyOff)
                await _board.AllRelaysOffAsync();
            Volatile.Write(ref _manualActiveRelay, 0);
            Interlocked.Exchange(ref _manualModeActive, 0);
        }
        finally
        {
            _manualRelayGate.Release();
        }

        Raise(nameof(IsManualModeActive));
        Raise(nameof(CanEnterManualMode));
        State = ReadyStateForCurrentModel();
        AddLog("MANUAL TỰ ĐỘNG OFF - relay OFF, quét Production tiếp tục.");

        if (_board.IsConnected)
            await EnsureContinuousProductionScanAsync();
    }

    /// <summary>
    /// Manual relay tương thích JBZ I/O Monitor V1.9: BẬT giữ đúng một relay,
    /// TẮT cưỡng bức cả hai relay OFF rồi mới khôi phục Production scan.
    /// </summary>
    public async Task<int> SetManualRelayAsync(int relay, bool turnOn)
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        if (IsDeviceFault)
            throw new InvalidOperationException("DeviceFault đang khóa lệnh Manual. Hãy thoát và mở lại ứng dụng.");
        if (relay is not 1 and not 2)
            throw new ArgumentOutOfRangeException(nameof(relay));
        if (!EnsureManualBoardReady($"manual Relay {relay}", requireD2xxRelay: true))
            return Volatile.Read(ref _manualActiveRelay);
        long started = Stopwatch.GetTimestamp();
        AsyncFileLogService.Current.Performance(
            $"MANUAL_RELAY_LATENCY relay={relay} action={(turnOn ? "ON" : "OFF")} event=button_click");

        if (!IsManualModeActive)
            await EnterManualModeAsync();

        int activeRelay;
        await _manualRelayGate.WaitAsync();
        try
        {
            AsyncFileLogService.Current.Performance(
                $"MANUAL_RELAY_LATENCY relay={relay} action={(turnOn ? "ON" : "OFF")} event=command_enqueued");

            if (_board.IsScanning)
                await StopScanIntentionallyAsync("ManualRelay");

            try
            {
                // Mỗi lần BẬT luôn gửi OFF trước để relay đang giữ phải nhả
                // hoàn toàn, sau đó mới chọn đúng một relay vật lý cần bật.
                await _board.AllRelaysOffAsync();
                if (turnOn)
                    await _board.SetRelayAsync(relay);

                Volatile.Write(ref _manualActiveRelay, turnOn ? relay : 0);
                double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                AsyncFileLogService.Current.Performance(
                    $"MANUAL_RELAY_LATENCY relay={relay} action={(turnOn ? "ON" : "OFF")} event=ui_update elapsed_ms={elapsedMs:0.###}");
                AddLog(turnOn
                    ? $"MANUAL Relay {relay} ON - relay còn lại đã OFF."
                    : $"MANUAL Relay {relay} OFF - tất cả relay OFF.");
                activeRelay = Volatile.Read(ref _manualActiveRelay);
            }
            catch (Exception ex)
            {
                try { await _board.AllRelaysOffAsync(); }
                catch (Exception offEx) { AddLog($"MANUAL safe OFF sau lỗi relay thất bại: {offEx.Message}"); }
                Volatile.Write(ref _manualActiveRelay, 0);
                EnterDeviceFault(ex, "ManualRelay");
                throw;
            }
        }
        finally
        {
            _manualRelayGate.Release();
        }

        // Giữ Manual khi relay ON. Chỉ khi bấm TẮT mới thoát Manual và
        // khôi phục scan Production.
        if (!turnOn)
            await ExitManualModeAsync(outputsAlreadyOff: true);

        return activeRelay;
    }

    public async Task ResetManualOutputsAsync()
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        if (IsDeviceFault)
            throw new InvalidOperationException("DeviceFault đang khóa lệnh Manual. Hãy thoát và mở lại ứng dụng.");
        if (!EnsureManualBoardReady("manual RESET", requireD2xxRelay: true))
            return;
        if (!IsManualModeActive)
            await EnterManualModeAsync();

        await _manualRelayGate.WaitAsync();
        try
        {
            try
            {
                if (_board.IsScanning)
                    await StopScanIntentionallyAsync("ManualReset");
                await _board.AllRelaysOffAsync();
                await _board.ResetClearAsync();
                await _board.AllRelaysOffAsync();
                Volatile.Write(ref _manualActiveRelay, 0);
                State = "MANUAL";
                AddLog("MANUAL RESET - reset clear hoàn tất, tất cả relay OFF.");
            }
            catch (Exception ex)
            {
                try { await _board.AllRelaysOffAsync(); }
                catch (Exception offEx) { AddLog($"MANUAL safe OFF sau lỗi reset thất bại: {offEx.Message}"); }
                Volatile.Write(ref _manualActiveRelay, 0);
                EnterDeviceFault(ex, "ManualReset");
                throw;
            }
        }
        finally
        {
            _manualRelayGate.Release();
        }

        await ExitManualModeAsync(outputsAlreadyOff: true);
    }

    public async Task<IReadOnlyList<ResistanceResult>> MeasureManualResistanceAsync(
        IReadOnlyList<ResistanceStep> steps,
        Action<ResistanceResult>? onChannelUpdated = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ct.ThrowIfCancellationRequested();
        if (steps.Count == 0)
            throw new InvalidOperationException("Chưa có kênh điện trở hợp lệ để đo.");
        if (IsDeviceFault)
            throw new InvalidOperationException("DeviceFault đang khóa thao tác phần cứng.");
        if (!EnsureManualBoardReady("đo điện trở bằng tay", requireD2xxRelay: true))
            return [];
        if (!IsManualModeActive)
            await EnterManualModeAsync();

        bool manualGateTaken = false;
        try
        {
            await _manualRelayGate.WaitAsync(ct);
            manualGateTaken = true;
            ct.ThrowIfCancellationRequested();
            State = "ĐO ĐIỆN TRỞ BẰNG TAY";
            AddLog(
                "[MANUAL-R] Bắt đầu đo " +
                string.Join(", ", steps.Select(step => $"{step.Name}/CH{step.Channel}")));
            try
            {
                await EnsureKeysightConnectedAsync();
                ct.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Manual-R phải là thao tác có thể phục hồi. Không có Keysight/VISA
                // không đồng nghĩa bo JBZ/D2XX bị hỏng và tuyệt đối không được gọi
                // EnterDeviceFault() / đóng ứng dụng.
                string detail = ex.GetBaseException().Message;
                State = "KHÔNG KẾT NỐI KEYSIGHT 34461A";
                AddLog($"[MANUAL-R] KEYSIGHT CONNECT FAILED - APP PRESERVED: {detail}");
                throw new ManualResistanceKeysightException(
                    "Không kết nối được Keysight 34461A qua VISA/USB. " +
                    "Kiểm tra nguồn đồng hồ, cáp USB và VISA rồi bấm CHẠY ĐO để thử lại. " +
                    "Ứng dụng vẫn tiếp tục hoạt động.",
                    ex);
            }

            _scanSupervisor.Suspend("Resistance");
            List<ResistanceResult> results =
                await _engine.MeasureResistanceStepsAsync(steps, onChannelUpdated, ct);
            AddLog(
                "[MANUAL-R] Hoàn thành: " +
                string.Join(", ", results.Select(result =>
                    $"{result.Name}/CH{result.Channel}={result.Display} {result.ResultText}")));
            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ManualResistanceKeysightException)
        {
            // Đã phân loại ở trên: lỗi thiết bị Keysight phụ, không phải DeviceFault.
            // Để lớp Settings hiển thị thông báo cho người vận hành rồi cho phép thử lại.
            throw;
        }
        catch (KeysightEquipmentException ex) when (_board.IsConnected)
        {
            // The Settings operation owns manual cleanup. Do not start a second
            // production recovery concurrently with ExitManualModeAsync.
            State = "KHÔNG KẾT NỐI KEYSIGHT 34461A";
            AsyncFileLogService.Current.Error($"[MANUAL-R] KEYSIGHT READ FAILED - APP PRESERVED: {ex}");
            await Task.Run(_visa.Dispose);
            RequestKeysightReconnect();
            throw new ManualResistanceKeysightException(
                "Không đọc được đồng hồ Keysight. Kiểm tra nguồn, USB và VISA rồi thử lại.", ex);
        }
        catch (Exception ex)
        {
            // Các lỗi còn lại của đường relay/D2XX vẫn giữ chính sách an toàn cũ.
            EnterDeviceFault(ex, "ManualResistance");
            throw;
        }
        finally
        {
            if (manualGateTaken) _manualRelayGate.Release();
            if (IsManualModeActive)
                await ExitManualModeAsync();
        }
    }

    public async Task<WaterProofRunResult> TestManualWaterProofAsync(
        WaterProofMachineSettings machine,
        WaterProofModelSettings profile,
        Action<WaterProofProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(profile);
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(LabelPrinterConnectedPort) &&
            string.Equals(machine.PortName?.Trim(), LabelPrinterConnectedPort, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{machine.PortName} đang được máy in tem sử dụng. Hãy chọn cổng COM riêng cho máy Leak.");
        // Manual run is explicit and independent of automatic production enablement.
        // Clone first: never re-enable the saved/runtime automatic profile.
        profile = profile.Clone();
        profile.Enabled = true;
        if (profile.EnabledChannelCount == 0)
            throw new InvalidOperationException("Chưa bật kênh Leak nào để test.");
        if (!IsManualModeActive && !CanEnterManualMode)
            throw new InvalidOperationException("Không thể chạy thử máy Leak khi chu trình production đang hoạt động.");
        if (Interlocked.CompareExchange(ref _waterProofRunning, 1, 0) != 0)
            throw new InvalidOperationException("Máy Leak đang được một chu trình khác sử dụng.");

        bool ownsManualMode = false;
        try
        {
            if (!IsManualModeActive)
            {
                await EnterManualModeAsync();
                ownsManualMode = true;
            }

            await _manualRelayGate.WaitAsync(ct);
            try
            {
                if (_board.IsConnected)
                {
                    if (_board.IsScanning)
                        await StopScanIntentionallyAsync("ManualLeak");
                    await _board.AllRelaysOffAsync();
                }
                Volatile.Write(ref _manualActiveRelay, 0);

                State = "CHẠY THỬ MÁY LEAK";
                AddLog(
                    $"[MANUAL-LEAK] START port={machine.PortName?.Trim()} baud={WaterProofMachineSettings.DefaultBaudRate}; " +
                    "không ghi sản lượng, không chạy relay.");
                int firstResponseTimeoutMs = Math.Clamp(
                    machine.ReadTimeoutMs + 1_000,
                    2_000,
                    3_000);
                using var firstResponseCts =
                    CancellationTokenSource.CreateLinkedTokenSource(ct);
                firstResponseCts.CancelAfter(firstResponseTimeoutMs);
                int firstResponseReceived = 0;

                void ReportProgress(WaterProofProgress update)
                {
                    if (Interlocked.Exchange(ref firstResponseReceived, 1) == 0)
                        firstResponseCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    progress?.Invoke(update);
                }

                WaterProofRunResult result;
                try
                {
                    result = _waterProofRunOverride is not null
                        ? await _waterProofRunOverride(profile, firstResponseCts.Token)
                        : await _waterProof.RunTestAsync(
                        machine,
                        profile,
                        ReportProgress,
                        firstResponseCts.Token);
                }
                catch (OperationCanceledException ex) when (
                    !ct.IsCancellationRequested &&
                    firstResponseCts.IsCancellationRequested &&
                    Volatile.Read(ref firstResponseReceived) == 0)
                {
                    RequestLeakReconnect(machine);
                    throw new TimeoutException(
                        $"Không nhận được phản hồi hợp lệ từ máy Leak trên {machine.PortName} " +
                        $"trong {firstResponseTimeoutMs / 1000.0:0.#} giây. " +
                        "Hãy chọn đúng cổng COM và kiểm tra cáp/kết nối máy Leak.",
                        ex);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RequestLeakReconnect(machine);
                    throw;
                }
                if (!result.Passed)
                    _sound.PlayLeakFail();
                AddLog($"[MANUAL-LEAK] COMPLETE result={(result.Passed ? "PASS" : "FAIL")}");
                return result;
            }
            finally
            {
                _manualRelayGate.Release();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _waterProofRunning, 0);
            if (ownsManualMode && IsManualModeActive)
            {
                AddLog("LEAK_CLEANUP once=true");
                await ExitManualModeAsync(outputsAlreadyOff: true);
            }
        }
    }

    private string ReadyStateForCurrentModel()
    {
        if (IsProductRemovalPending)
            return "THÁO SẢN PHẨM";

        if (IsManualModeActive)
            return "MANUAL";

        if (_model is null)
            return "CHỜ CHỌN MÃ HÀNG";
        if (IsIoMappingMode)
            return "LẮP SẢN PHẨM";
        if (_requireStartupIoClear && Volatile.Read(ref _startupIoInterlockState) != 2)
            return "CHỜ ĐỒNG BỘ DỮ LIỆU BO";
        return MasterApproved
            ? "CHỜ LẮP SẢN PHẨM"
            : "KIỂM TRA MASTER PASS";
    }

    private string PassRelaySequenceText()
    {
        bool jigEnabled = _productionSettings.JigEjectRelayEnabled;
        bool markingEnabled = _productionSettings.PassMarkingRelayEnabled;
        int wiringMode = ProductionConfigService.GetRelayWiringModeForPath(_productionSettings, _model?.SourcePath, _model);
        int jigRelay = wiringMode == 1 ? 2 : 1;
        int markingRelay = wiringMode == 1 ? 1 : 2;

        if (!jigEnabled && !markingEnabled)
            return "PASS không kích relay theo cấu hình";
        if (!jigEnabled)
            return $"Relay {markingRelay} MARKING";
        if (!markingEnabled)
            return $"Relay {jigRelay} mở JIG";

        return $"Relay {markingRelay} MARKING -> Relay {jigRelay} mở JIG";
    }

    private string FaultJigRelayText()
    {
        int relay = ProductionConfigService.GetRelayWiringModeForPath(_productionSettings, _model?.SourcePath, _model) == 1 ? 2 : 1;
        int pulseMs = relay == 2
            ? _productionSettings.Relay2MarkingPulseMs
            : _productionSettings.Relay1JigPulseMs;
        return $"Relay {relay} mở JIG ({pulseMs} ms)";
    }

    private void ReportDeviceFaultForTest(Exception exception, int desiredRowsCount = -1) =>
        EnterDeviceFault(exception, "SELF-TEST", desiredRowsCount);

    private void EnterDeviceFault(Exception exception, string source, int desiredRowsCount = -1)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is KeysightEquipmentException && _board.IsConnected)
        {
            _ = ObserveDetachedTaskAsync(HandleKeysightEquipmentErrorAsync(exception), "HandleKeysightEquipmentErrorAsync");
            return;
        }

        bool firstTransition = Interlocked.Exchange(ref _deviceFault, 1) == 0;
        if (firstTransition)
        {
            Interlocked.Increment(ref _deviceFaultTransitionCount);
            Interlocked.Increment(ref _modelLoadGeneration);
            Interlocked.Increment(ref _statisticsLoadGeneration);
        }

        string diagnostic =
            $"DEVICE FAULT [{source}]{Environment.NewLine}" +
            $"Timestamp={DateTime.Now:O}{Environment.NewLine}" +
            $"Exception={exception.GetType().FullName}{Environment.NewLine}" +
            $"Message={exception.Message}{Environment.NewLine}" +
            $"StackTrace={exception.StackTrace}{Environment.NewLine}" +
            $"InnerException={exception.InnerException}{Environment.NewLine}" +
            $"Thread={Environment.CurrentManagedThreadId}{Environment.NewLine}" +
            $"CycleId={_activeCycleId}{Environment.NewLine}" +
            $"MasterState={MasterState}{Environment.NewLine}" +
            $"ProductionState={State}{Environment.NewLine}" +
            $"Faults.Count={Faults.Count}{Environment.NewLine}" +
            $"desiredRows.Count={desiredRowsCount}{Environment.NewLine}" +
            $"Model={_model?.ModelName ?? "(none)"} / {_model?.PartNumber ?? "(none)"}{Environment.NewLine}" +
            $"BoardGeneration={Volatile.Read(ref _runtimeGeneration)}{Environment.NewLine}" +
            $"LastFrameSequence={_engine.LastFrameSequence}";

        AsyncFileLogService.Current.Error(diagnostic);
        AddLog($"DEVICE FAULT: {exception.GetType().Name}: {exception.Message}");

        if (!firstTransition)
            return;

        _writeHardwareFaultReport(exception, $"Hardware.DeviceFault.{source}", diagnostic);

        _deviceFaultPersistenceTask = PersistBoardFaultAsync(exception, source);
        _deviceFaultMessage = TesterConnectionNotice.Message;
        BoardConnectionMessage = _deviceFaultMessage;
        HardwareStatus = TesterConnectionNotice.Message;
        MasterStatus = TesterConnectionNotice.Message;
        ResetManualProbeSession("device-fault");
        _cycleActive = false;
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        _productDetectedThisCycle = false;
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _masterEjectStarted, 0);
        Interlocked.Exchange(ref _resultRecordedThisCycle, 0);
        Interlocked.Exchange(ref _manualModeActive, 0);
        Volatile.Write(ref _manualActiveRelay, 0);
        SwitchRuntimeMode(RuntimeMode.Background);
        CancelCycleOperations();
        _sound.HoldElectricalFaultAlarm();
        _engine.SetFrameProcessingEnabled(false);
        ShowBoardUnavailablePresentation(force: true);
        State = TesterConnectionNotice.Message;
        RaiseDeviceFaultState();

        _deviceFaultHardwareLockTask = SafeLockHardwareForDeviceFaultAsync();
        ShowDeviceFaultDialogOnce();
    }

    private async Task HandleKeysightEquipmentErrorAsync(Exception exception)
    {
        long generation = Volatile.Read(ref _runtimeGeneration);
        ProductModel? model = _model;
        CancellationToken ct = CurrentCycleToken();
        bool IsCurrentRecovery() => !ct.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested &&
            generation == Volatile.Read(ref _runtimeGeneration) && ReferenceEquals(model, _model);
        if (!IsCurrentRecovery()) return;
        AsyncFileLogService.Current.Error($"KEYSIGHT EQUIPMENT ERROR - APP PRESERVED: {exception}");
        ArmWaterProofEquipmentErrorRemovalWait();
        State = "LỖI KEYSIGHT - CHỜ THÁO SẢN PHẨM";
        try { await Task.Run(_visa.Dispose); }
        catch (Exception closeException)
        {
            AsyncFileLogService.Current.Error($"KEYSIGHT session cleanup failed: {closeException}");
        }
        RequestKeysightReconnect();
        if (!IsCurrentRecovery()) return;
        try
        {
            await _board.AllRelaysOffAsync(ct);
            await StartProductionScanAndVerifyFrameAsync(ct, "KEYSIGHT_DEVICE_ERROR");
        }
        catch (OperationCanceledException) when (!IsCurrentRecovery())
        {
            AddLog("Bỏ qua khôi phục Keysight: đã rời màn hình hoặc hủy chu kỳ.");
            return;
        }
        catch (Exception boardException)
        {
            if (!IsCurrentRecovery()) return;
            EnterDeviceFault(boardException, "KeysightRecovery.D2XX");
            return;
        }
        if (!IsCurrentRecovery()) return;
        if (Application.Current is not null)
            await InvokeUiAsync(() => LocalizedMessageBox.Show(TestViewLanguage,
                ResolveOperatorDialogOwner(),
                "Không kết nối hoặc đọc được đồng hồ Keysight. Kiểm tra nguồn, USB và VISA. " +
                "Tháo sản phẩm rồi lắp lại để thử lại.\n" + exception.GetBaseException().Message,
                "LỖI ĐỒNG HỒ KEYSIGHT", MessageBoxButton.OK, MessageBoxImage.Error));
    }

    private void EnterBoardStartupUnavailable(Exception exception, string source)
    {
        ArgumentNullException.ThrowIfNull(exception);

        bool firstTransition = Interlocked.Exchange(ref _boardStartupUnavailable, 1) == 0;
        AsyncFileLogService.Current.Error(
            $"BOARD STARTUP UNAVAILABLE [{source}] {exception.GetType().Name}: {exception.Message}");
        AddLog($"Không kết nối được bo lúc khởi động: {exception.Message}");

        if (!firstTransition)
            return;

        // Startup failures are handled (UI-only mode), so they never reach the
        // unhandled-exception reporter. Preserve one report even with logs off.
        _writeHardwareFaultReport(exception, $"Hardware.DeviceFault.{source}",
            $"StartupUnavailable=true; Model={_model?.ModelName ?? "(none)"}");

        _engine.SetFrameProcessingEnabled(false);
        BoardConnectionMessage =
            TesterConnectionNotice.Message;
        HardwareStatus = TesterConnectionNotice.Message;
        State = TesterConnectionNotice.Message;
        MasterStatus = TesterConnectionNotice.Message;
        Raise(nameof(IsBoardStartupUnavailable));
        Raise(nameof(IsBoardConnected));
    }

    private async Task SafeLockHardwareForDeviceFaultAsync()
    {
        try
        {
            if (_board.IsConnected)
            {
                _scanSupervisor.MarkFaulted("device-fault-hardware-lock");
                await _board.StopScanAsync();
                await _board.AllRelaysOffAsync();
            }
        }
        catch (Exception ex)
        {
            AsyncFileLogService.Current.Error($"DeviceFault hardware lock failed: {ex}");
            AddLog($"DEVICE FAULT: không thể cưỡng bức dừng phần cứng: {ex.Message}");
        }
    }

    private void ShowDeviceFaultDialogOnce()
    {
        // One fault notification/exit request. No modal acknowledgment or reconnect
        // can hold the application in a half-disconnected production session.
        if (Interlocked.Exchange(ref _deviceFaultDialogShown, 1) != 0) return;
        Interlocked.Increment(ref _deviceFaultDialogCount);
        _ = ObserveDetachedTaskAsync(CompleteBoardFaultExitAsync(), "BoardFault.SafeExit");
    }

    private void RaiseDeviceFaultState()
    {
        Raise(nameof(IsDeviceFault));
        Raise(nameof(IsOpenMasterSampleAccepted));
        Raise(nameof(MasterOpenProgressText));
        Raise(nameof(IsMasterSampleAccepted));
        Raise(nameof(MasterSampleProgressText));
        Raise(nameof(IsBoardConnected));
        Raise(nameof(BoardConnectionMessage));
        Raise(nameof(HasBoardConnectionError));
        Raise(nameof(IsManualModeActive));
        Raise(nameof(CanEnterManualMode));
        Raise(nameof(DeviceFaultMessage));
        Raise(nameof(DeviceFaultTransitionCount));
        Raise(nameof(DeviceFaultDialogCount));
        Raise(nameof(ResultStatusText));
        Raise(nameof(StateBackground));
        Raise(nameof(StateForeground));
        RaiseActiveFault();
    }

    private static string ResolveHistoryDatabasePath(ProductionSettings settings) =>
        RuntimePaths.DatabaseFile;

    private PartCounterStore PartCounterStore => _partCounterStore.Value;

    private TestHistoryStore HistoryStore
    {
        get
        {
            lock (_historyStoreGate)
                return _historyStore ??= new TestHistoryStore(ResolveHistoryDatabasePath(_productionSettings));
        }
    }

    private ProductionPersistenceService ProductionPersistence
    {
        get
        {
            lock (_historyStoreGate)
            {
                TestHistoryStore repository = _historyStore ??=
                    new TestHistoryStore(ResolveHistoryDatabasePath(_productionSettings));
                return _productionPersistence ??= new ProductionPersistenceService(
                    repository,
                    _productionSettings,
                    ProgramIdentityService.VersionText);
            }
        }
    }

    private async Task<bool> EnsureProductionPersistenceReadyAsync(string source)
    {
        try
        {
            ProductionPersistenceService persistence = ProductionPersistence;
            await persistence.Initialization;
            if (persistence.SchemaVersion != TestHistoryStore.CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    $"SQLite schema v{persistence.SchemaVersion} không khớp runtime " +
                    $"v{TestHistoryStore.CurrentSchemaVersion}.");
            }

            Interlocked.Exchange(ref _persistenceFault, 0);
            Raise(nameof(IsPersistenceFault));
            Raise(nameof(IsOpenMasterSampleAccepted));
            Raise(nameof(MasterOpenProgressText));
            Raise(nameof(IsMasterSampleAccepted));
            Raise(nameof(MasterSampleProgressText));
            return true;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            await HandlePersistenceFaultAsync(
                ex,
                source,
                productMayBePresent: false,
                stopScan: false);
            return false;
        }
    }

    private async Task HandlePersistenceFaultAsync(
        Exception exception,
        string source,
        bool productMayBePresent,
        bool stopScan)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Interlocked.Exchange(ref _persistenceFault, 1);
        Raise(nameof(IsPersistenceFault));
        Raise(nameof(IsOpenMasterSampleAccepted));
        Raise(nameof(MasterOpenProgressText));
        Raise(nameof(IsMasterSampleAccepted));
        Raise(nameof(MasterSampleProgressText));

        string diagnostic =
            $"PERSISTENCE FAULT [{source}]{Environment.NewLine}" +
            $"Domain=Data.Persistence.{source}{Environment.NewLine}" +
            $"Timestamp={DateTime.Now:O}{Environment.NewLine}" +
            $"Exception={exception.GetType().FullName}{Environment.NewLine}" +
            $"Message={exception.Message}{Environment.NewLine}" +
            $"CycleId={_activeCycleId}{Environment.NewLine}" +
            $"Model={_model?.ModelName ?? "(none)"} / {_model?.PartNumber ?? "(none)"}{Environment.NewLine}" +
            $"Database={ResolveHistoryDatabasePath(_productionSettings)}";
        AsyncFileLogService.Current.Error(diagnostic);
        AddLog($"LỖI LƯU DỮ LIỆU [{source}]: {exception.Message}");

        _cycleActive = false;
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        _sound.SetWiringFaultAlarm(false);
        SetProductionPhase(ProductionPhase.EquipmentError);

        if (productMayBePresent)
        {
            Interlocked.Exchange(ref _passRemovalArmed, 0);
            _waitForProductRelease = true;
            // Commit có thể chưa tạo Tests row, vì vậy không gọi
            // SetProductRemovalPending() (hàm đó sẽ ghi RemovalStarted khi latch
            // result đã bật). Chỉ khóa runtime để không ARM cycle khác.
            if (Interlocked.Exchange(ref _productRemovalPending, 1) != 1)
                Raise(nameof(IsProductRemovalPending));
        }

        if (stopScan && _board.IsConnected)
        {
            try
            {
                _scanSupervisor.Suspend("PersistenceFault");
                if (_board.IsScanning)
                    await _board.StopScanAsync(CancellationToken.None);
                await _board.AllRelaysOffAsync(CancellationToken.None);
            }
            catch (Exception hardwareException)
            {
                // Chỉ lỗi thật từ board/relay mới được phân loại DeviceFault.
                EnterDeviceFault(hardwareException, "PersistenceFault.SafeHardware");
                return;
            }
        }

        await InvokeUiAsync(() =>
        {
            State = productMayBePresent
                ? "LỖI LƯU DỮ LIỆU - KHÔNG MARKING/JIG"
                : "LỖI LƯU DỮ LIỆU - KHÔNG BẮT ĐẦU TEST";
            RaiseTestStatistics();
        });
    }

    private CancellationToken BeginCycleOperations()
    {
        CancellationTokenSource? old;
        CancellationToken token;

        lock (_cycleTokenGate)
        {
            old = _cycleCts;
            _cycleCts = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetimeToken);
            // Cancellation callbacks may replace/dispose this CTS after the lock.
            token = _cycleCts.Token;
        }

        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }

        return token;
    }

    private CancellationToken CurrentCycleToken()
    {
        lock (_cycleTokenGate)
            return _cycleCts?.Token ?? CancellationToken.None;
    }

    private void CancelCycleOperations()
    {
        CancellationTokenSource? current;

        lock (_cycleTokenGate)
        {
            current = _cycleCts;
            _cycleCts = null;
        }

        if (current is not null)
        {
            try { current.Cancel(); } catch { }
            current.Dispose();
        }

        // SerialPort driver có thể đang kẹt trong ReadExisting/Write. Tách và
        // đóng handle trên worker riêng để đóng view/app không chờ COM vô hạn.
        _waterProof.AbortActiveRun();
        CloseWaterProofWindow("CANCEL");
    }

    /// <summary>
    /// Chạy đúng một lần khi TestWindow được mở: kết nối bo trước,
    /// sau đó tự tải file model đã kiểm tra gần nhất nếu chưa có model hiện tại.
    /// </summary>
    /// <summary>
    /// Khởi động kết nối bo đúng một lần ngay khi ứng dụng được tạo.
    /// Không yêu cầu người vận hành bấm nút KẾT NỐI BO.
    /// </summary>
    public Task InitializeHardwareAsync()
    {
        lock (_initializationGate)
        {
            if (IsDeviceFault)
                return Task.CompletedTask;

            if (_board.IsConnected)
                return EnsureContinuousProductionScanAsync();

            // Một phiên ứng dụng chỉ được mở bo đúng một lần. Kết quả lỗi được
            // cache suốt phiên; chỉ đóng/mở lại ứng dụng mới tạo lifecycle mới.
            return _hardwareInitializationTask ??= ConnectBoardAsync();
        }
    }

    private async Task EnsureContinuousProductionScanAsync()
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        if (IsDeviceFault || _lifetimeCts.IsCancellationRequested ||
            IsManualModeActive ||
            Volatile.Read(ref _probeSessionActive) != 0 ||
            Volatile.Read(ref _postContinuityStarted) != 0 ||
            Volatile.Read(ref _wiringFaultHandlingStarted) != 0 ||
            !_board.IsConnected)
        {
            return;
        }

        try
        {
            await _productionScanEnsureGate.WaitAsync(_lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        bool ownsReconfigurationGate = false;
        bool capacityTransition = false;
        try
        {
            // A Settings-driven reconfigure owns the hardware gate independently.
            // Wait asynchronously instead of launching a second STOP/START on top
            // of it. This is especially important when an operator changes model
            // while the previous capacity transition is still finishing.
            while (Volatile.Read(ref _hardwareReconfigurationActive) != 0 &&
                   !_lifetimeCts.IsCancellationRequested)
            {
                await Task.Delay(20, _lifetimeToken);
            }

            if (_lifetimeCts.IsCancellationRequested ||
                IsManualModeActive ||
                Volatile.Read(ref _probeSessionActive) != 0 ||
                Volatile.Read(ref _postContinuityStarted) != 0 ||
                Volatile.Read(ref _wiringFaultHandlingStarted) != 0 ||
                !_board.IsConnected)
            {
                return;
            }

            // A model/card-count mismatch is a correctable configuration error,
            // not a failed FTDI handle. In particular Manual Leak/Keysight cleanup
            // must not turn its original peripheral error into reopen/DeviceFault.
            // Configure first and retain the mismatch so a partial model can never PASS.
            _board.ConfigureActiveScanRange(_model?.MaxIo ?? 0);
            if (!_board.ScanCapacity.IsModelWithinInstalledCapacity)
            {
                _engine.SetFrameProcessingEnabled(false);
                _scanSupervisor.Suspend("model-capacity-mismatch");
                State = _board.ScanCapacity.CapacityErrorMessage;
                AddLog($"MODEL_CAPACITY_BLOCKED - BOARD PRESERVED: {State}");
                return;
            }

            // Model may have changed while this caller was waiting. Always read
            // the current requested/applied capacity at the last responsible
            // moment so a stale model task cannot restore the old range.
            BoardCapacity requestedCapacity = _board.Capacity;
            BoardCapacity? appliedCapacity = _board.AppliedScanCapacity;
            capacityTransition = appliedCapacity is null ||
                appliedCapacity.StartScanParameter != requestedCapacity.StartScanParameter ||
                appliedCapacity.TotalIoCapacity != requestedCapacity.TotalIoCapacity;

            if (capacityTransition)
            {
                ownsReconfigurationGate =
                    Interlocked.CompareExchange(ref _hardwareReconfigurationActive, 1, 0) == 0;
                if (!ownsReconfigurationGate)
                    return;

                // Capacity is switched on the current FTDI handle. Suspend the
                // supervisor so watchdog recovery cannot race STOP/RESET/INIT/START.
                _scanSupervisor.Suspend("ProductionReconfigure");
            }

            bool backgroundOnly = CurrentRuntimeMode == RuntimeMode.Background &&
                                  !_cycleActive &&
                                  !_waitForProductRelease &&
                                  !_waitForFaultProductRemoval;
            if (backgroundOnly)
                _engine.SetFrameProcessingEnabled(false);

            bool started = await _scanSupervisor.EnsureProductionScanAsync(
                _model?.MaxIo ?? 0,
                _lifetimeToken);

            if (backgroundOnly)
                State = ReadyStateForCurrentModel();
            if (started)
                AddLog("Bo đã kết nối và START SCAN I/O liên tục ở chế độ nền.");
            if (capacityTransition && _scanSupervisor.HealthSnapshot.State == ScanHealthState.Starting)
                State = $"ĐANG ĐỒNG BỘ {requestedCapacity.ScanCardCount} CARD...";
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!_board.IsConnected)
            {
                EnterDeviceFault(ex, "EnsureProductionScan.Disconnected");
                return;
            }
            _scanSupervisor.BeginRecovery("ensure-production-failed");
            if (!await RecoverProductionScanAsync(
                    "EnsureProductionScan",
                    allowTransportReopen: !capacityTransition))
            {
                if (capacityTransition)
                {
                    _scanSupervisor.Suspend("capacity-sync-failed");
                    State = "CHƯA ĐỒNG BỘ CARD/MÃ HÀNG - HÃY THỬ LẠI";
                    AddLog($"Không đồng bộ được capacity/model tại chỗ: {ex.Message}");
                    return;
                }
                EnterDeviceFault(ex, "EnsureProductionScan");
            }
        }
        finally
        {
            if (ownsReconfigurationGate)
                Interlocked.Exchange(ref _hardwareReconfigurationActive, 0);
            _productionScanEnsureGate.Release();
        }
    }

    private void ScheduleModelScanReconcile(int generation)
    {
        // Task.Yield lets the current model-selection command return first so the
        // TestWindow can be created/rendered before any capacity STOP/START work.
        _modelScanReconcileTask = ReconcileModelScanAsync(generation);
        _ = ObserveDetachedTaskAsync(_modelScanReconcileTask, "ModelScanReconcile");
    }

    private async Task ReconcileModelScanAsync(int generation)
    {
        long started = Stopwatch.GetTimestamp();
        string completionReason = "ScanReconciled";
        try
        {
            await Task.Yield();
            if (_lifetimeCts.IsCancellationRequested)
            {
                completionReason = "LifetimeCancelled";
                return;
            }

            if (generation != Volatile.Read(ref _modelLoadGeneration))
            {
                completionReason = "Superseded";
                return;
            }

            if (!_board.IsConnected)
            {
                completionReason = "BoardDisconnected";
                return;
            }

            await EnsureContinuousProductionScanAsync();

            if (!IsDeviceFault && !IsProductionScanReadyForArm())
            {
                bool monitoring = await WaitForProductionScanReadyForArmAsync(_lifetimeToken);
                completionReason = monitoring ? "Monitoring" : "MonitoringTimeout";
            }
            else
            {
                completionReason = IsDeviceFault ? "DeviceFault" : "Monitoring";
            }

            if (completionReason == "Monitoring" && generation == Volatile.Read(ref _modelLoadGeneration))
            {
                State = $"ĐÃ ĐỒNG BỘ MÃ HÀNG: {ModelName} • {_board.Capacity.ScanCardCount} CARD";
                AddLog(State);
            }
            else if (completionReason == "MonitoringTimeout" && !IsDeviceFault)
            {
                State = "CHƯA NHẬN ĐƯỢC FRAME CỦA MÃ HÀNG - HÃY THỬ LẠI";
            }
        }
        finally
        {
            AsyncFileLogService.Current.Performance(
                $"MODEL_LOAD_PERF phase=SCAN_RECONCILE generation={generation} " +
                $"duration_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} " +
                $"reason={completionReason}");
            CompleteModelTransition(generation, completionReason);
        }
    }

    private async Task<bool> StartProductionScanAndVerifyFrameAsync(
        CancellationToken ct,
        string reason,
        bool allowTransportReopen = true,
        bool enterDeviceFaultOnFailure = true,
        bool recoveryOwner = false)
    {
        if (!recoveryOwner) await WaitForResistanceRecoveryAsync(ct);
        if (IsDeviceFault) return false;
        try
        {
            await _scanSupervisor.StartProductionScanAndVerifyFrameAsync(
                _model?.MaxIo ?? 0,
                ct,
                reason);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _scanSupervisor.BeginRecovery($"start-first-frame-failed:{reason}");
            if (await RecoverProductionScanAsync(
                    $"ProductionScan:{reason}",
                    allowTransportReopen))
                return true;

            if (enterDeviceFaultOnFailure)
            {
                EnterDeviceFault(ex, $"ProductionScan:{reason}");
                throw;
            }

            _scanSupervisor.Suspend($"configuration-sync-failed:{reason}");
            AddLog($"Không đồng bộ được scan tại chỗ sau {reason}: {ex.Message}");
            return false;
        }
    }

    private async Task StopScanIntentionallyAsync(
        string reason,
        CancellationToken ct = default)
    {
        // Suspend before STOP so the watchdog can never observe a stopped scan
        // while still using the previous Monitoring baseline.
        _scanSupervisor.Suspend(reason);
        await _board.StopScanAsync(ct);
    }

    private async Task<bool> RecoverProductionScanAsync(
        string reason,
        bool allowTransportReopen = false)
    {
        bool recoveryGateEntered = false;
        try
        {
            await _scanRecoveryGate.WaitAsync(_lifetimeToken);
            recoveryGateEntered = true;
            if (IsDeviceFault || !_board.IsConnected) return false;
            if (_scanSupervisor.HealthSnapshot.State == ScanHealthState.Monitoring &&
                _board.IsConnected &&
                _board.IsScanning)
            {
                return true;
            }

            BoardScanMode resumeMode = _scanSupervisor.HealthSnapshot.ExpectedMode;
            int maxIo = _model?.MaxIo ?? 0;
            if (await _scanSupervisor.RecoverSoftAsync(
                    maxIo,
                    resumeMode,
                    _lifetimeToken))
            {
                InvokeUi(UpdateCardScanningState);
                return true;
            }

            _scanSupervisor.Suspend($"soft-recovery-failed:{reason}");
            return false; // Main tester never reopens a USB handle within this application session.

        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (recoveryGateEntered)
                _scanRecoveryGate.Release();
        }
    }

    private async Task HardwareMonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (IsDeviceFault)
                    break;

                // Capacity/model reconfiguration intentionally stops/restarts the
                // scan. Watchdog must never race that controlled transition.
                if (Volatile.Read(ref _hardwareReconfigurationActive) != 0)
                {
                    await Task.Delay(100, ct);
                    continue;
                }

                if (!_board.IsConnected)
                {
                    _productPresenceStability.Reset();
                    EnterDeviceFault(new IOException("Bo D2XX mất kết nối USB. Phải mở lại phần mềm để kết nối lại."),
                        "HardwareMonitor.Disconnected");
                    break;
                }

                ScanHealthSnapshot health = _scanSupervisor.HealthSnapshot;
                if (health.State is ScanHealthState.Starting or ScanHealthState.Monitoring)
                {
                    int firstFrameTimeoutMs =
                        ScanSupervisor.ResolveFirstFrameTimeoutMs(_board.Capacity);
                    int stallTimeoutMs =
                        ScanSupervisor.ResolveProductionStallTimeoutMs(_board.Capacity);
                    if (_scanSupervisor.TryBeginWatchdogRecovery(
                            firstFrameTimeoutMs,
                            stallTimeoutMs,
                            out ScanHealthSnapshot stalled))
                    {
                        if (Volatile.Read(ref _hardwareReconfigurationActive) != 0)
                        {
                            _scanSupervisor.Suspend("ProductionReconfigure");
                            continue;
                        }

                        AsyncFileLogService.Current.Performance(
                            $"SCAN_WATCHDOG stall_age_ms={stalled.CompleteFrameAgeMilliseconds:0.###} " +
                            $"state_age_ms={stalled.StateAgeMilliseconds:0.###} " +
                            $"generation={stalled.ScanGeneration} reason={stalled.Reason}");
                        EnterDeviceFault(new TimeoutException(
                            $"Luồng quét bo D2XX không sẵn sàng: reason={stalled.Reason}; " +
                            $"state_age={stalled.StateAgeMilliseconds:0} ms; frame_age={stalled.CompleteFrameAgeMilliseconds:0} ms."),
                            "ScanWatchdog.ScanUnavailable");
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                EnterDeviceFault(ex, "HardwareMonitor");
                break;
            }

            try
            {
                await Task.Delay(2000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public Task InitializeAsync()
    {
        lock (_initializationGate)
        {
            return _initializationTask ??= InitializeCoreAsync();
        }
    }

    private async Task InitializeCoreAsync()
    {
        AddLog("Khởi tạo ứng dụng: kết nối bo trước, sau đó mới nạp mã gần nhất.");

        // SetModel mở gate kiểm tra IO nền. Vì vậy phải chờ D2XX Connect/handshake
        // hoàn tất trước khi nạp THT, tránh kích hoạt gate bằng frame trong giai
        // đoạn transport còn đang khởi tạo.
        await InitializeHardwareAsync();

        if (IsDeviceFault)
        {
            AddLog("Khởi động bo gặp lỗi thiết bị; phiên hiện tại bị khóa đến khi thoát và mở lại ứng dụng.");
            StartupPerformanceTrace.Mark("T12 STARTUP_BOARD_FAULT");
            return;
        }

        if (_model is null)
        {
            await LoadLastTestedModelAsync();
        }
        else
        {
            CurrentModelPath = ResolveOptionalModelPath(_model.SourcePath);
            AddLog($"Giữ model đang chọn: {ModelName}");
        }

        if (_board.IsConnected)
        {
            await EnsureContinuousProductionScanAsync();

            // Watchdog chỉ khóa phiên khi mất bo/scan; không tự reconnect.
            _hardwareMonitorTask ??= HardwareMonitorLoopAsync(_lifetimeToken);
            State = ReadyStateForCurrentModel();
            StartupPerformanceTrace.Mark("T12 STARTUP_READY");
            return;
        }

        State = TesterConnectionNotice.Message;
        StartupPerformanceTrace.Mark("T12 STARTUP_OFFLINE");
    }

    private static void ValidateModelPath(string path, out string fullPath)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Đường dẫn model không hợp lệ.", nameof(path));

        fullPath = ResolveModelPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Không tìm thấy file model .tht.", fullPath);
    }

    /// <summary>
    /// Nạp model do NGƯỜI VẬN HÀNH chọn. Lựa chọn này luôn ưu tiên hơn
    /// auto-load model startup. Parse chạy background, SetModel trở lại UI
    /// continuation nên bảng TestView được dựng ngay khi task hoàn tất.
    /// </summary>
    public async Task<ProductModel?> LoadSelectedModelFromPathAsync(string path)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0) return null;
        ValidateModelPath(path, out string fullPath);

        int generation = Interlocked.Increment(ref _modelLoadGeneration);
        State = "ĐANG NẠP MÃ HÀNG...";
        await WaitForLotConfigurationWritesAsync();
        if (generation != Volatile.Read(ref _modelLoadGeneration)) return null;

        ProductModel model;
        TestEngine.PreparedModelState preparedEngineModel;
        using (StartupPerformanceTrace.Measure("THT_MODEL_LOAD"))
        {
            IReadOnlyList<ProductModel> candidates = await Task.Run(() =>
            {
                long parseStarted = Stopwatch.GetTimestamp();
                IReadOnlyList<ProductModel> parsed = _modelParser.LoadAll(fullPath);
                double parseMs = Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds;
                AsyncFileLogService.Current.Performance(
                    $"MODEL_LOAD_PERF phase=THT_PARSE path={Path.GetFileName(fullPath)} duration_ms={parseMs:0.###}");
                StartupPerformanceTrace.Mark("T8 MODEL_PARSE_DONE");
                return parsed;
            });

            if (generation != Volatile.Read(ref _modelLoadGeneration))
                return null;

            if (candidates.Count > 1)
            {
                var dialog = new JBZUniversalTester.Views.PartSelectionWindow(
                    candidates,
                    _productionSettings.LastThtPartKey)
                {
                    Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
                };
                if (dialog.ShowDialog() != true || dialog.SelectedModel is null)
                {
                    State = "ĐÃ HỦY CHỌN PART";
                    return null;
                }
                model = dialog.SelectedModel;
            }
            else
            {
                model = candidates[0];
            }

            NotifyDiscardConfiguration(model, generation, deferred: false);
            if (generation != Volatile.Read(ref _modelLoadGeneration)) return null;
            preparedEngineModel = await Task.Run(() =>
            {
                ModelFileIdentityService.Capture(model, fullPath);
                long engineStarted = Stopwatch.GetTimestamp();
                TestEngine.PreparedModelState prepared = _engine.PrepareModel(model);
                AsyncFileLogService.Current.Performance(
                    $"MODEL_LOAD_PERF phase=ENGINE_MODEL_BUILD model={model.ModelName} duration_ms={Stopwatch.GetElapsedTime(engineStarted).TotalMilliseconds:0.###}");
                StartupPerformanceTrace.Mark("T9 MODEL_LOGIC_READY");
                return prepared;
            });
        }

        // Nếu người vận hành chọn tiếp file khác trong lúc file này đang parse,
        // bỏ kết quả cũ thay vì ghi đè model mới hơn.
        if (generation != Volatile.Read(ref _modelLoadGeneration))
            return null;

        BeginModelTransition(generation);
        try
        {
            SetModel(model, preparedEngineModel);
        }
        catch
        {
            CompleteModelTransition(generation, "SetModelFailed");
            throw;
        }

        // Navigation must not wait for the in-place D2XX capacity switch. Return
        // the selected model to MainWindow immediately so TestWindow can render;
        // reconcile the scan asynchronously. StartProductionTestAsync has its own
        // capacity-aware readiness gate and cannot ARM on the previous model's
        // scan range. Same-capacity model changes therefore feel instantaneous.
        if (_board.IsConnected)
            ScheduleModelScanReconcile(generation);
        else
            CompleteModelTransition(generation, "BoardDisconnected");

        if (_startupNeedsPartSelection)
        {
            _startupNeedsPartSelection = false;
            BoardRecoveryNotice = string.Empty;
            if (_startupBoardRecovery is { } recovery)
            {
                _boardRestartRemovalRequired = 1;
                _boardRestartEmptyFrames = 0;
                await PersistSelectedModelPathAsync(fullPath);
                try
                {
                    await Task.Run(() => new TestHistoryStore(ResolveHistoryDatabasePath(_productionSettings))
                        .AcceptBoardFaultCheckpoint(recovery.CycleId));
                }
                catch (Exception ex)
                {
                    AsyncFileLogService.Current.Error($"Unable to acknowledge startup recovery: {ex}");
                    BoardRecoveryNotice = "Chưa xác nhận được mốc khôi phục. Kiểm tra dữ liệu lịch sử trước khi khởi động lại.";
                }
                if (generation != Volatile.Read(ref _modelLoadGeneration)) return null;
            }
        }

        StartupPerformanceTrace.Mark("T10 MODEL_UI_READY");
        State = _board.IsConnected && !IsDeviceFault
            ? ReadyStateForCurrentModel()
            : TesterConnectionNotice.Message;
        return model;
    }

    /// <summary>Nhận model đã parse sẵn bởi caller nội bộ.</summary>
    public async Task<ProductModel?> LoadPreparedModelAsync(ProductModel model)
    {
        if (Volatile.Read(ref _shutdownStarted) != 0) return null;
        if (model is null) throw new ArgumentNullException(nameof(model));
        int generation = Interlocked.Increment(ref _modelLoadGeneration);
        TestEngine.PreparedModelState prepared = await Task.Run(() =>
        {
            ModelFileIdentityService.Capture(model);
            return _engine.PrepareModel(model);
        });
        if (generation != Volatile.Read(ref _modelLoadGeneration))
            return null;

        BeginModelTransition(generation);
        try
        {
            SetModel(model, prepared);
        }
        catch
        {
            CompleteModelTransition(generation, "SetModelFailed");
            throw;
        }

        if (_board.IsConnected)
            ScheduleModelScanReconcile(generation);
        else
            CompleteModelTransition(generation, "BoardDisconnected");

        State = _board.IsConnected && !IsDeviceFault
            ? ReadyStateForCurrentModel()
            : TesterConnectionNotice.Message;
        return model;
    }

    /// <summary>Compatibility helper for internal callers.</summary>
    public async Task LoadModelFromPathAsync(string path)
    {
        await LoadSelectedModelFromPathAsync(path);
    }

    private void NotifyDiscardConfiguration(ProductModel model, int generation, bool deferred)
    {
        AddLog("[DISCARD-THT] " + DiscardConfigurationPresentation.For(model).Summary);
        if (!_productionSettings.ShowDiscardConfigurationNotice) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        void ShowNotice()
        {
            if (!_productionSettings.ShowDiscardConfigurationNotice ||
                generation != Volatile.Read(ref _modelLoadGeneration) ||
                Volatile.Read(ref _shutdownStarted) != 0 ||
                (deferred && !ReferenceEquals(_model, model))) return;
            // A remembered-model notice belongs to the operating screen. Do not
            // open a modal dialog over startup or keep the splash waiting on it.
            if (deferred && Application.Current?.MainWindow is JBZUniversalTester.Views.StartupWindow splash)
            {
                void AfterStartup(object? sender, EventArgs args)
                {
                    splash.Closed -= AfterStartup;
                    dispatcher.BeginInvoke(ShowNotice, System.Windows.Threading.DispatcherPriority.Background);
                }
                splash.Closed += AfterStartup;
                return;
            }
            var notice = new JBZUniversalTester.Views.DiscardConfigurationNoticeWindow(model);
            if (ResolveOperatorDialogOwner() is { } owner) notice.Owner = owner;
            notice.ShowDialog();
        }
        // Startup does not wait for a dialog before completing its first render.
        // A newer user selection invalidates an older queued startup notice.
        if (deferred || !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(ShowNotice, System.Windows.Threading.DispatcherPriority.Background);
        else ShowNotice();
    }

    private sealed record PreparedStartupModel(ProductModel Model, TestEngine.PreparedModelState Prepared,
        string FullPath, int Generation);
    private Task<PreparedStartupModel?>? _startupModelPreparationTask;
    private bool _startupNeedsPartSelection;

    // Parsing/building immutable topology is safe during board handshake. Only
    // LoadLastTestedModelAsync commits it, after InitializeHardwareAsync finishes.
    public Task PrepareStartupModelAsync() => GetStartupModelPreparation();

    private Task<PreparedStartupModel?> GetStartupModelPreparation()
    {
        lock (_initializationGate)
        {
            return _startupModelPreparationTask ??= PrepareStartupModelCoreAsync();
        }
    }

    private async Task<PreparedStartupModel?> PrepareStartupModelCoreAsync()
    {
        try
        {
            _startupBoardRecovery = await Task.Run(() =>
            {
                string database = ResolveHistoryDatabasePath(_productionSettings);
                if (!File.Exists(database) && !File.Exists(BoardFaultRecoveryJournal.JournalPath(database))) return null;
                var store = new TestHistoryStore(database);
                BoardFaultRecoveryJournal.Replay(store);
                return store.GetBoardFaultCheckpoint();
            });
            string savedPath = _startupBoardRecovery?.ModelPath ?? _productionSettings.LastThtPath;
            if (string.IsNullOrWhiteSpace(savedPath))
            {
                AddLog("Chưa có file model được kiểm tra gần nhất.");
                return null;
            }
            string fullPath = ResolveModelPath(savedPath);
            string partKey = _startupBoardRecovery?.PartKey ?? _productionSettings.LastThtPartKey;
            int generation = Volatile.Read(ref _modelLoadGeneration);
            return await Task.Run(() =>
            {
                if (!File.Exists(fullPath))
                {
                    AddLog($"File model gần nhất không còn tồn tại: {fullPath}");
                    return null;
                }
                long parseStarted = Stopwatch.GetTimestamp();
                IReadOnlyList<ProductModel> candidates = _modelParser.LoadAll(fullPath);
                ProductModel? parsed = Views.PartSelectionWindow.ResolveSavedPart(candidates, partKey);
                if (parsed is null)
                {
                    _startupNeedsPartSelection = true;
                    AddLog("Không xác định duy nhất Part/Option đã lưu. Hãy chọn lại mã hàng.");
                    return null;
                }
                ModelFileIdentityService.Capture(parsed, fullPath);
                double parseMs = Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds;
                AsyncFileLogService.Current.Performance(
                    $"MODEL_LOAD_PERF phase=STARTUP_THT_PARSE path={Path.GetFileName(fullPath)} duration_ms={parseMs:0.###}");
                StartupPerformanceTrace.Mark("T8 MODEL_PARSE_DONE");
                long engineStarted = Stopwatch.GetTimestamp();
                TestEngine.PreparedModelState prepared = _engine.PrepareModel(parsed);
                AsyncFileLogService.Current.Performance(
                    $"MODEL_LOAD_PERF phase=ENGINE_MODEL_BUILD model={parsed.ModelName} duration_ms={Stopwatch.GetElapsedTime(engineStarted).TotalMilliseconds:0.###}");
                StartupPerformanceTrace.Mark("T9 MODEL_LOGIC_READY");
                return new PreparedStartupModel(parsed, prepared, fullPath, generation);
            });
        }
        catch (Exception ex)
        {
            AddLog($"Không thể tải model gần nhất: {ex.Message}");
            AsyncFileLogService.Current.Error($"STARTUP_MODEL_PREPARE failed: {ex}");
            return null;
        }
    }

    private async Task LoadLastTestedModelAsync()
    {
        try
        {
            State = "ĐANG TẢI MODEL GẦN NHẤT";
            PreparedStartupModel? startup = await GetStartupModelPreparation();
            if (Volatile.Read(ref _shutdownStarted) != 0) return;
            if (startup is null)
            {
                if (_startupNeedsPartSelection && _model is null)
                    BoardRecoveryNotice = "Part/Option đã lưu không còn khớp. Chọn lại file THT và Part cần kiểm tra.";
                return;
            }
            int generation = startup.Generation;
            if (generation == Volatile.Read(ref _modelLoadGeneration) && _model is null)
            {
                SetModel(startup.Model, startup.Prepared);
                NotifyDiscardConfiguration(startup.Model, generation, deferred: true);
                StartupPerformanceTrace.Mark("T10 MODEL_UI_READY");
                AddLog($"Đã tự tải model gần nhất: {Path.GetFileName(startup.FullPath)}");
                if (_startupBoardRecovery is not null)
                {
                    _boardRestartRemovalRequired = 1;
                    _boardRestartEmptyFrames = 0;
                    BoardRecoveryNotice = $"ĐÃ KHÔI PHỤC {Path.GetFileName(startup.FullPath)} • " +
                        $"Phiên trước mất kết nối lúc {_startupBoardRecovery.InterruptedAt:dd/MM HH:mm:ss}. " +
                        "Sản lượng/LOTNO đã lưu được giữ nguyên. Tháo sản phẩm rồi lắp lại để kiểm tra từ đầu.";
                    await PersistSelectedModelPathAsync(startup.FullPath);
                    await Task.Run(() => new TestHistoryStore(ResolveHistoryDatabasePath(_productionSettings))
                        .AcceptBoardFaultCheckpoint(_startupBoardRecovery.CycleId));
                }
            }
            else
            {
                AddLog($"Bỏ model startup {Path.GetFileName(startup.FullPath)} vì người vận hành đã chọn model mới.");
            }

            State = _board.IsConnected && !IsDeviceFault
                ? ReadyStateForCurrentModel()
                : TesterConnectionNotice.Message;
        }
        catch (Exception ex)
        {
            State = _board.IsConnected
                ? "LẮP SẢN PHẨM"
                : TesterConnectionNotice.Message;
            AddLog($"Không thể tải model gần nhất: {ex.Message}");
        }
    }

    private static string ResolveModelPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Đường dẫn model không hợp lệ.", nameof(path));
        }

        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }

    private RuntimeMode CurrentRuntimeMode =>
        (RuntimeMode)Volatile.Read(ref _runtimeMode);

    private long SwitchRuntimeMode(RuntimeMode mode)
    {
        _productPresenceStability.Reset();
        Volatile.Write(ref _runtimeMode, (int)mode);
        return Interlocked.Increment(ref _runtimeGeneration);
    }

    private bool IsRuntimeMode(RuntimeMode mode) =>
        CurrentRuntimeMode == mode;

    private bool IsRuntimeContext(RuntimeMode mode, long generation) =>
        CurrentRuntimeMode == mode &&
        Volatile.Read(ref _runtimeGeneration) == generation;

    private bool IsModelTransitionActive =>
        Volatile.Read(ref _modelTransitionActive) != 0;

    private void BeginModelTransition(int generation)
    {
        Volatile.Write(ref _modelTransitionGeneration, generation);
        Interlocked.Exchange(ref _modelTransitionActive, 1);

        // Invalidate every queued Product/Probe/continuity-preview callback from
        // the previous model before CommitPreparedModel can emit Changed.
        long epoch = AdvanceProductionUiCycleEpoch();
        Interlocked.Increment(ref _inlineProbeUiRevision);
        Interlocked.Increment(ref _continuityPreviewUiRevision);
        Volatile.Write(ref _latestEngineUiUpdateRequest, null);

        // Old Production callbacks must fail IsRuntimeContext immediately.
        SwitchRuntimeMode(RuntimeMode.Background);

        AsyncFileLogService.Current.Performance(
            $"MODEL_TRANSITION_BEGIN generation={generation} ui_epoch={epoch}");
    }

    private void CompleteModelTransition(int generation, string reason)
    {
        if (generation != Volatile.Read(ref _modelLoadGeneration) ||
            generation != Volatile.Read(ref _modelTransitionGeneration))
        {
            return;
        }

        if (Interlocked.Exchange(ref _modelTransitionActive, 0) == 0)
            return;

        AsyncFileLogService.Current.Performance(
            $"MODEL_TRANSITION_READY generation={generation} reason={reason} " +
            $"scan_state={_scanSupervisor.HealthSnapshot.State} " +
            $"runtime={CurrentProductionRuntimeState}");
    }

    private ProductionPhase CurrentProductionPhase =>
        (ProductionPhase)Volatile.Read(ref _productionPhase);

    private void SetProductionPhase(ProductionPhase phase)
    {
        Volatile.Write(ref _productionPhase, (int)phase);
        ProductionRuntimeState? lifecycleState = phase switch
        {
            ProductionPhase.WaitingProduct => ProductionRuntimeState.WaitingForProduct,
            ProductionPhase.WaitingProductRemoval => ProductionRuntimeState.WaitingForRemoval,
            ProductionPhase.WaitingFaultConfirmation or ProductionPhase.EquipmentError =>
                ProductionRuntimeState.Failed,
            ProductionPhase.WaterProof => ProductionRuntimeState.TestingRealtime,
            ProductionPhase.Resistance or ProductionPhase.Completed =>
                ProductionRuntimeState.PassSequence,
            _ => null
        };
        if (lifecycleState.HasValue)
            SetProductionRuntimeState(lifecycleState.Value);
    }

    private long AdvanceProductionUiCycleEpoch()
    {
        _productPresenceStability.Reset();
        return Interlocked.Increment(ref _productionUiCycleEpoch);
    }

    private void SetProductionRuntimeState(
        ProductionRuntimeState state,
        long frameSequence = 0,
        string reason = "LIFECYCLE")
    {
        // Hard invariant: no path is allowed to expose TestingRealtime while a
        // model switch is still reconciling its scan session/capacity.
        if (state == ProductionRuntimeState.TestingRealtime && IsModelTransitionActive)
        {
            AsyncFileLogService.Current.Performance(
                $"PRODUCT_STATE_SUPPRESSED requested=TestingRealtime seq={frameSequence} " +
                $"reason={reason} guard=MODEL_TRANSITION");
            state = ProductionRuntimeState.WaitingForProduct;
            reason = "MODEL_TRANSITION_GUARD";
        }

        int previous = Interlocked.Exchange(ref _productionRuntimeState, (int)state);
        if (previous != (int)state)
        {
            Raise(nameof(CurrentProductionRuntimeState));
            RaiseCenterPresentation();
            AsyncFileLogService.Current.Performance(
                $"PRODUCT_STATE old={(ProductionRuntimeState)previous} new={state} " +
                $"seq={frameSequence} reason={reason}");
        }
    }

    private void SetProbePresentationState(
        ProbePresentationState state,
        IReadOnlyList<int> ios,
        long frameSequence)
    {
        int requested = (int)state;
        int previous;
        while (true)
        {
            previous = Volatile.Read(ref _probePresentationState);
            if (previous == requested)
                return;

            // Preview là tín hiệu đến sớm trong cùng chu kỳ quét. Sau khi một
            // tiếp điểm đã được xác nhận Touch, preview tiếp theo tuyệt đối không
            // được hạ presentation trở lại Candidate.
            if (previous == (int)ProbePresentationState.Touch &&
                state == ProbePresentationState.Candidate)
            {
                return;
            }

            if (Interlocked.CompareExchange(
                    ref _probePresentationState,
                    requested,
                    previous) == previous)
            {
                break;
            }
        }

        Raise(nameof(CurrentProbePresentationState));
        // Center overlay depends on Probe state: hide "LẮP SẢN PHẨM" while
        // Candidate/Touch owns the presentation, restore it only after Release.
        RaiseCenterPresentation();
        AsyncFileLogService.Current.Performance(
            $"PROBE_STATE old={(ProbePresentationState)previous} new={state} " +
            $"ios={string.Join(',', ios.OrderBy(io => io).Select(io => $"IO{io}"))} seq={frameSequence}");
    }

    private void SetProductionPresentationMode(
        ProductionPresentationMode mode,
        long frameSequence,
        string reason)
    {
        if (mode != ProductionPresentationMode.Waiting && IsModelTransitionActive)
        {
            AsyncFileLogService.Current.Performance(
                $"PRESENTATION_STATE_SUPPRESSED requested={mode} seq={frameSequence} " +
                $"reason={reason} guard=MODEL_TRANSITION");
            mode = ProductionPresentationMode.Waiting;
            reason = "MODEL_TRANSITION_GUARD";
        }

        int previous = Interlocked.Exchange(ref _productionPresentationMode, (int)mode);
        if (previous == (int)mode)
            return;

        Raise(nameof(CurrentProductionPresentationMode));
        // Center waiting overlay is presentation-owned. When Probe/Product takes
        // visual priority it must be hidden immediately, without changing ProductState.
        RaiseCenterPresentation();
        AsyncFileLogService.Current.Performance(
            $"PRESENTATION_STATE old={(ProductionPresentationMode)previous} new={mode} " +
            $"seq={frameSequence} reason={reason}");
    }

    /// <summary>
    /// Chỉ Production thật mới được phép tạo lỗi dây/popup.
    /// Probe phải bị loại kể cả khi callback Production cũ đã được xếp hàng
    /// trước lúc chuyển cửa sổ.
    /// </summary>
    private bool IsProductionFaultContext(long generation) =>
        IsRuntimeContext(RuntimeMode.Production, generation) &&
        Volatile.Read(ref _probeSessionActive) == 0 &&
        Volatile.Read(ref _inlineProbeContactIo) == 0 &&
        MasterApproved;

    /// <summary>
    /// API chẩn đoán explicit Probe: khóa Production trước khi chuyển transport.
    /// V12.9 không còn cửa sổ PinProbe riêng; UI vận hành dùng Probe song song
    /// trong TestWindow. StartProbeScanAsync vẫn được giữ cho diagnostic/service
    /// sau đó, nhưng từ thời điểm này không callback Production nào được phép đổi UI,
    /// phát âm lỗi hoặc mở popup.
    /// </summary>
    public void PrepareProbeUiMode()
    {
        // ALWAYS_PROBE_2026-09-05:
        // Probe/TestPin luôn là lớp quan sát song song trên stream Production.
        // Không còn trạng thái bật/tắt từ Production Settings.
        InvokeUi(RaiseTestStatistics);
    }

    private static string? ResolveOptionalModelPath(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? null
            : ResolveModelPath(path);
    }

    private void ResetEngineWithoutChangedReentry(bool preserveProductPresence = false, bool resetProductCycle = false)
    {
        _productPresenceStability.Reset();
        Interlocked.Increment(ref _suppressEngineChanged);
        try
        {
            if (resetProductCycle) _engine.ResetProductCycle();
            else if (preserveProductPresence) _engine.ResetForProductRemoval();
            else _engine.Reset();
        }
        finally
        {
            Interlocked.Decrement(ref _suppressEngineChanged);
        }
    }

    private static void ReportSoftwareObserverError(Exception ex, string source) =>
        AsyncFileLogService.Current.Error($"SOFTWARE_OBSERVER_ERROR source={source}: {ex}");

    private void OnEngineChanged(object? sender, EventArgs e)
    {
        if (IsDeviceFault)
            return;

        // TestEngine.Reset() phát Changed đồng bộ. Bỏ qua callback lồng nhau
        // khi chính ViewModel đang reset engine trong một transition Master.
        if (Volatile.Read(ref _suppressEngineChanged) != 0)
            return;

        // V11.6: chỉ RuntimeMode.Production mới được phép cập nhật bảng lỗi,
        // phát TESTPOINT hoặc mở popup. Probe/Background bị chặn tuyệt đối.
        if (!IsRuntimeMode(RuntimeMode.Production) ||
            Volatile.Read(ref _probeSessionActive) != 0)
        {
            return;
        }

        long generation = Volatile.Read(ref _runtimeGeneration);

        try
        {
            ScheduleEngineUiUpdate(generation);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            ReportSoftwareObserverError(ex, "EngineChanged");
            Interlocked.Exchange(ref _enginePresentationRecoveryPending, 1);
        }
    }

    private void ScheduleEngineUiUpdate(long generation)
    {
        Interlocked.Increment(ref _uiRequestCount);
        long revision = Interlocked.Increment(ref _engineUiUpdateRevision);
        long cycleEpoch = Volatile.Read(ref _productionUiCycleEpoch);
        long probeRevision = Volatile.Read(ref _inlineProbeUiRevision);
        Volatile.Write(
            ref _latestEngineUiUpdateRequest,
            new EngineUiUpdateRequest(
                revision,
                generation,
                cycleEpoch,
                probeRevision,
                Stopwatch.GetTimestamp()));

        // Never execute presentation synchronously merely because Changed was
        // raised on the Dispatcher. Reset/transition paths can do that and the
        // old inline path could recursively force layout. A single worker owns
        // snapshot construction and at most one Dispatcher operation at a time.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            EngineUiUpdateRequest request =
                Volatile.Read(ref _latestEngineUiUpdateRequest)!;
            try
            {
                TestEnginePresentationSnapshot? snapshot = BuildEngineFaultRowsSnapshot();
                if (snapshot is not null && TryAcceptProductionUiSnapshot(request, snapshot))
                {
                    Interlocked.Increment(ref _engineUiUpdatesScheduled);
                    Interlocked.Increment(ref _engineUiUpdatesRendered);
                    Interlocked.Increment(ref _uiRenderedCount);
                    ProcessScheduledEngineChangedOnUi(request, snapshot);
                }
            }
            finally
            {
                MarkEngineUiRevisionCompleted(request.Revision);
            }
            return;
        }

        QueueEnginePresentationWorker(dispatcher);
    }

    private void QueueEnginePresentationWorker(System.Windows.Threading.Dispatcher dispatcher)
    {
        if (Interlocked.Exchange(ref _enginePresentationWorkerRunning, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            long processingRevision = 0;
            try
            {
                while (!_lifetimeCts.IsCancellationRequested)
                {
                    EngineUiUpdateRequest? request = Volatile.Read(ref _latestEngineUiUpdateRequest);
                    if (request is null ||
                        request.Revision <= Volatile.Read(ref _engineUiLastCompletedRevision))
                    {
                        return;
                    }

                    processingRevision = request.Revision;
                    TestEnginePresentationSnapshot? rows = BuildEngineFaultRowsSnapshot();
                    if (Volatile.Read(ref _latestEngineUiUpdateRequest)?.Revision != request.Revision)
                        continue;

                    long queuedAt = Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref _engineUiUpdatesScheduled);
                    Interlocked.Increment(ref _uiDispatcherEnqueueCount);

                    await dispatcher.InvokeAsync(
                        () =>
                        {
                            try
                            {
                                if (Volatile.Read(ref _latestEngineUiUpdateRequest)?.Revision != request.Revision)
                                    return;

                                if (rows is null || !TryAcceptProductionUiSnapshot(request, rows))
                                    return;

                                Interlocked.Increment(ref _engineUiUpdatesRendered);
                                Interlocked.Increment(ref _uiRenderedCount);
                                ProcessScheduledEngineChangedOnUi(request, rows);
                            }
                            finally
                            {
                                // A rejected/stale snapshot is still completed work.
                                // The old code advanced this only after render, so one
                                // rejected revision could recursively requeue forever.
                                MarkEngineUiRevisionCompleted(request.Revision);
                            }
                        },
                        System.Windows.Threading.DispatcherPriority.DataBind);

                    double queueDelayMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
                    if (queueDelayMs > 16)
                    {
                        AsyncFileLogService.Current.Performance(
                            $"UI_PERF_WARNING phase=ENGINE_DISPATCHER duration_ms={queueDelayMs:0.###}");
                    }

                    EngineUiUpdateRequest? latest = Volatile.Read(ref _latestEngineUiUpdateRequest);
                    if (latest is null ||
                        latest.Revision <= Volatile.Read(ref _engineUiLastCompletedRevision))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ReportSoftwareObserverError(ex, "EnginePresentationWorker");
                Interlocked.Exchange(ref _enginePresentationRecoveryPending, 1);
                // Retire only the failed request. A newer frame may rebuild the
                // presentation, but the same broken snapshot must not spin.
                MarkEngineUiRevisionCompleted(processingRevision);
            }
            finally
            {
                Interlocked.Exchange(ref _enginePresentationWorkerRunning, 0);
                EngineUiUpdateRequest? latest = Volatile.Read(ref _latestEngineUiUpdateRequest);
                if (!_lifetimeCts.IsCancellationRequested &&
                    latest is not null &&
                    latest.Revision > Volatile.Read(ref _engineUiLastCompletedRevision))
                {
                    QueueEnginePresentationWorker(dispatcher);
                }
            }
        });
    }

    private void MarkEngineUiRevisionCompleted(long revision)
    {
        while (true)
        {
            long current = Volatile.Read(ref _engineUiLastCompletedRevision);
            if (revision <= current)
                return;

            if (Interlocked.CompareExchange(
                    ref _engineUiLastCompletedRevision,
                    revision,
                    current) == current)
            {
                return;
            }
        }
    }

    private TestEnginePresentationSnapshot? BuildEngineFaultRowsSnapshot()
    {
        // PASS đang được giữ nguyên: tuyệt đối không dựng RET/removal rows.
        // Điều này tránh hiện RET1/RETxx ngay cả khi scan vừa restart sau relay.
        if (IsFinalPassPresentation)
        {
            ProductionElectricalSnapshot electrical = _engine.GetProductionElectricalSnapshot();
            return new TestEnginePresentationSnapshot(
                electrical,
                Removal: true,
                Array.Empty<FaultRow>(),
                RowBuildMilliseconds: 0);
        }

        bool removal = _waitForProductRelease || _waitForFaultProductRemoval;
        // Frame rỗng đã là nguồn authoritative cho ProductRemoved. Không dựng
        // lại bảng removal hàng trăm dòng trước khi Dispatcher được quyền reset
        // cycle và hiện CHỜ LẮP SẢN PHẨM.
        if (removal && _engine.IsConfirmedProductRemoved)
        {
            ProductionElectricalSnapshot electrical = _engine.GetProductionElectricalSnapshot();
            return new TestEnginePresentationSnapshot(
                electrical,
                Removal: true,
                Array.Empty<FaultRow>(),
                RowBuildMilliseconds: 0);
        }

        return _engine.CapturePresentationSnapshot(removal);
    }

    private sealed record EngineUiUpdateRequest(
        long Revision,
        long Generation,
        long CycleEpoch,
        long ProbeRevision,
        long RequestedAt);

    private bool TryAcceptProductionUiSnapshot(
        EngineUiUpdateRequest request,
        TestEnginePresentationSnapshot snapshot)
    {
        if (!IsRuntimeContext(RuntimeMode.Production, request.Generation) ||
            request.CycleEpoch != Volatile.Read(ref _productionUiCycleEpoch) ||
            request.ProbeRevision != Volatile.Read(ref _inlineProbeUiRevision))
        {
            return false;
        }

        return _productionUiVersionGate.TryAccept(
            request.Generation,
            request.CycleEpoch,
            snapshot.Electrical.ScanGeneration,
            snapshot.Electrical.FrameSequence,
            request.Revision);
    }

    private void ProcessScheduledEngineChangedOnUi(
        EngineUiUpdateRequest request,
        TestEnginePresentationSnapshot rowsSnapshot)
    {
        long applyStarted = Stopwatch.GetTimestamp();
        var rowsBefore = _diagnostics.CaptureRenderedRows(Faults, RowKey);
        long generation = request.Generation;
        RefreshDailyMasterRequirement();
        if (!MasterApproved)
        {
            // Khi người vận hành đã rời TestView giữa chu trình Master, frame
            // tiếp theo chỉ còn nhiệm vụ xác nhận đã tháo toàn bộ sản phẩm.
            // Không đưa frame đó trở lại state machine Master vì snapshot cũ
            // có thể đã làm StopView ARM removal gate ngay sau khi sản phẩm
            // được tháo ngoài thực tế.
            if (Volatile.Read(ref _removalMonitoringFromMain) != 0 &&
                IsProductRemovalPending &&
                _waitForProductRelease)
            {
                ProcessMasterRemovalAfterReturningToMain(generation);
                return;
            }

            ProcessMasterEngineChangedOnUi(generation);
        }
        else
            ProcessEngineChangedOnUi(generation, rowsSnapshot);

        double applyMs = Stopwatch.GetElapsedTime(applyStarted).TotalMilliseconds;
        double queueDelayMs = Stopwatch.GetElapsedTime(request.RequestedAt).TotalMilliseconds - applyMs;
        if (rowsBefore is not null)
            _diagnostics.LogEngineUiFrame(rowsBefore, Faults, RowKey,
                rowsSnapshot, request.Generation, CaptureUiDiagnosticContext(),
                applyMs, queueDelayMs);
    }

    private TestViewUiDiagnosticContext CaptureUiDiagnosticContext() => new(
        CurrentProductionRuntimeState.ToString(),
        CurrentProbePresentationState.ToString(),
        CurrentProductionPresentationMode.ToString(), Faults.Count);

    private void LogUiSnapshot(
        long frameSequence,
        long scanGeneration,
        int sourceRows,
        string source,
        int removed = 0,
        int added = 0,
        int changed = 0)
    {
        if (_diagnostics.Enabled)
            _diagnostics.LogUiSnapshot(frameSequence, scanGeneration, sourceRows,
                source, CaptureUiDiagnosticContext(), removed, added, changed);
    }

    private void ProcessMasterRemovalAfterReturningToMain(long generation)
    {
        if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
            !_engine.IsConfirmedProductRemoved)
        {
            return;
        }

        _waitForProductRelease = false;
        SetProductRemovalPending(false);
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingProduct);
        SwitchRuntimeMode(RuntimeMode.Background);
        _engine.SetFrameProcessingEnabled(false);
        ResetProductPresentationCycle();
        MasterFaults.Clear();
        SynchronizeFaultRows(Array.Empty<FaultRow>());
        State = ReadyStateForCurrentModel();
        AddLog("Đã xác nhận frame rỗng sau khi rời kiểm tra Master; xóa khóa tháo sản phẩm.");
    }

    private void ProcessEngineChangedOnUi(
        long generation,
        TestEnginePresentationSnapshot? rowsSnapshot = null)
    {
        if (IsDeviceFault || Volatile.Read(ref _fullCycleResetInProgress) != 0)
            return;

        if (!IsProductionFaultContext(generation))
            return;

        ObservePassedWaterProofConnectorRemoval();

        ProductionElectricalSnapshot electrical =
            rowsSnapshot?.Electrical ?? _engine.GetProductionElectricalSnapshot();
        ApplyAuthoritativeProductionState(electrical);

        // Sau lỗi: chỉ chờ tháo sản phẩm, không phát lại lỗi.
        if (_waitForFaultProductRemoval)
        {
            // The frame worker owns the two consecutive fully-clear frames.
            // Model-only removal can be true while an outside-THT short remains.
            TryCompleteFaultProductRemoval();
            if (_waitForFaultProductRemoval)
            {
                RefreshFaultsFromSnapshot(rowsSnapshot);
                ObserveWaterProofRetestConnectorCycle(generation);
            }

            return;
        }

        // PASS đã commit là bất biến. Trong giai đoạn chờ tháo:
        // - sản phẩm còn nguyên topology => giữ nguyên PASS, không hiện RET row;
        // - mất ít nhất một connection => mới chuyển sang THÁO SẢN PHẨM và
        //   hiển thị các connection còn lại trên JIG;
        // - chỉ khi toàn bộ connectivity mất đủ debounce mới ARM lượt mới.
        if (_waitForProductRelease &&
            Volatile.Read(ref _passRemovalArmed) != 0)
        {
            if (Volatile.Read(ref _passProductRemoved) != 0)
            {
                TryCompletePassProductRemoval();
                return;
            }

            if (Volatile.Read(ref _passRemovalStarted) == 0)
            {
                State = "PASS";
                if (Faults.Count > 0)
                    SynchronizeFaultRows(Array.Empty<FaultRow>());
                RaiseCenterPresentation();
                RaiseActiveFault();
            }
            else
            {
                State = "THÁO SẢN PHẨM";
                RefreshFaultsFromSnapshot(rowsSnapshot);
                ObserveWaterProofRetestConnectorCycle(generation);
            }

            return;
        }

        // Các luồng removal KHÔNG phải PASS (lỗi thiết bị, quay về Main,
        // recovery chưa commit...) giữ nguyên semantics cũ.
        if (_waitForProductRelease)
        {
            bool productPresent = electrical.ProductEvidence || electrical.RealtimeEvaluationEnabled;
            if (!productPresent &&
                _engine.IsConfirmedProductRemoved)
            {
                MarkProductRemoved();
                _waitForProductRelease = false;
                SetProductRemovalPending(false);
                bool returnedToMain =
                    Interlocked.Exchange(ref _removalMonitoringFromMain, 0) != 0;
                bool rearmAfterRemoval =
                    Interlocked.Exchange(ref _rearmAfterProductRemoval, 1) != 0;
                bool wasWaterProofEquipmentRecovery = _waterProofEquipmentErrorAwaitingRemoval;
                _waterProofEquipmentErrorAwaitingRemoval = false;
                ResetFullCycleAfterProductRemoved();
                if (returnedToMain || !rearmAfterRemoval)
                {
                    _cycleActive = false;
                    SetProductionPhase(ProductionPhase.WaitingProduct);
                    _engine.SetFrameProcessingEnabled(false);
                    if (returnedToMain)
                        SwitchRuntimeMode(RuntimeMode.Background);
                }
                State = "CHỜ LẮP SẢN PHẨM";
                AddLog(wasWaterProofEquipmentRecovery
                    ? "Đã tháo sản phẩm sau lỗi thiết bị leak - ARM lại chu kỳ, leak COM sẽ reconnect ở lần chạy kế tiếp."
                    : "Đã tháo sản phẩm - ARM lượt test mới.");
            }
            else
            {
                RefreshFaultsFromSnapshot(rowsSnapshot);
                ObserveWaterProofRetestConnectorCycle(generation);
            }

            return;
        }

        if (_cycleActive &&
            CurrentProductionPhase == ProductionPhase.Continuity &&
            !electrical.ProductEvidence &&
            _productDetectedThisCycle &&
            _engine.IsConfirmedProductRemoved &&
            !_engine.HasWiringFault)
        {
            ResetFullCycleAfterProductRemoved();
            State = "LẮP SẢN PHẨM";
            AddLog(
                $"Đã xác nhận tháo sản phẩm sau {ProductReleaseConfirmationFrames} frame Production hoàn chỉnh không còn connectivity.");
            return;
        }

        RefreshFaultsFromSnapshot(rowsSnapshot);

        // WRONG/SHORT candidate remains realtime inside TestEngine and the
        // confirmation gate, but must not own the main operator lifecycle.
        // Otherwise one transient edge while changing model makes the screen
        // flash ĐANG TEST/ĐANG XÁC NHẬN before returning to LẮP SẢN PHẨM.
        // Only confirmed presence or a confirmed wiring fault may change the
        // main production state.

        LogFaultGate(generation);
        if (Volatile.Read(ref _firstLogicalStateLogged) != 0 &&
            Interlocked.CompareExchange(ref _firstUiUpdateRenderedLogged, 1, 0) == 0)
        {
            AsyncFileLogService.Current.Performance("FIRST_UI_UPDATE_RENDERED");
        }

        // Chỉ product fault đã qua monotonic confirmation gate mới được
        // dừng scan/popup/ghi FAIL. Candidate raw không đi vào lifecycle FAIL.
        ProductionPhase phase = CurrentProductionPhase;

        // Leak FAIL chỉ yêu cầu tháo/lắp lại connector đã cấu hình để retest
        // trên cùng sản phẩm. Không chốt FAIL, popup hoặc eject toàn sản phẩm.
        if (_cycleActive &&
            phase == ProductionPhase.WaterProof &&
            Volatile.Read(ref _preContinuityWaterProofPassed) == 0)
        {
            // D2XX keeps updating continuity independently of Leak COM. Confirmed
            // WRONG/SHORT after the Leak run must still drive TESTPOINT even
            // though this cycle remains in the WaterProof phase.
            // Do not enter the normal FAIL popup/history/relay
            // lifecycle: Leak FAIL only permits connector removal and retest.
            bool leakRetestWiringFault =
                Volatile.Read(ref _waterProofRunning) == 0 &&
                ShouldKeepWiringFaultAlarm();
            bool alarmWasActive = _sound.IsWiringFaultAlarmActive;
            _sound.SetWiringFaultAlarm(leakRetestWiringFault);
            if (leakRetestWiringFault && !alarmWasActive)
            {
                AddLog(
                    "[WATERPROOF-RETEST] Đã xác nhận sai dây/chập mạch; " +
                    "phát TESTPOINT cho tới khi lỗi được tháo.");
            }

            var retestState = (WaterProofRetestConnectorState)Volatile.Read(
                ref _waterProofRetestConnectorState);
            if (Volatile.Read(ref _waterProofRunning) == 0 &&
                retestState is WaterProofRetestConnectorState.AwaitingConnectorRemoval or
                    WaterProofRetestConnectorState.AwaitingConnectorReconnect)
                State = WaterProofConnectorWaitingState();
            if (retestState is WaterProofRetestConnectorState.AwaitingConnectorReconnect or
                WaterProofRetestConnectorState.Running)
            {
                ObserveWaterProofRetestConnectorCycle(generation);
                UpdatePendingWaterProofFailurePresentation();
                TryFinalizeWaterProofFailure(generation);
                return;
            }

            if (Volatile.Read(ref _waterProofRunning) == 0)
            {
                ObserveWaterProofRetestConnectorCycle(generation);
            }
            UpdatePendingWaterProofFailurePresentation();
            TryFinalizeWaterProofFailure(generation);
            return;
        }

        // Model có Leak luôn chạy Leak trước. Mỗi connector đã gán chỉ cần
        // một pin tạo cạnh continuity là đủ khởi động máy Leak; toàn bộ mạng
        // dây vẫn phải PASS ở pha Continuity kế tiếp.
        if (_cycleActive &&
            phase == ProductionPhase.Continuity &&
            _engine.ReadyToEvaluateProductFaults &&
            electrical.ProductEvidence)
        {
            CaptureProductTestStartedAt();
        }

        ObserveMissingConnectionTimeout(generation);
        if (Volatile.Read(ref _wiringFaultHandlingStarted) != 0) return;
        if (TryBeginConfirmedWiringFaultHandling(generation))
            return;
        else if (_engine.HasWiringFault)
        {
            AddFaultGateSuppressedLog(phase);
        }

        if (TryBeginWaterProofOnConnector(generation))
            return;

        if (_cycleActive && _engine.HasContactInstability)
        {
            _sound.SetWiringFaultAlarm(false);
            Interlocked.Exchange(ref _postContinuityStarted, 0);
            bool hasProductEvidence = rowsSnapshot?.Electrical.ProductEvidence ??
                                      _engine.HasProductActivity;
            if (hasProductEvidence)
                State = "TIẾP XÚC JIG/PROBE KHÔNG ỔN ĐỊNH — KIỂM TRA PROBE PIN/JIG";

            if (!hasProductEvidence && _productDetectedThisCycle && _engine.IsConfirmedProductRemoved)
            {
                // Complete frame hiện tại đã xác nhận mất TOÀN BỘ connectivity
                // model-aware. Reset ngay trong cùng UI update; không chờ cửa
                // sổ contact-loss vì operator cần lắp/tháo phản hồi tức thời.
                // ResetProductCycle phải xóa cả latch WireNet và CLIP AO/A0-aN.
                // Nếu còn dù chỉ một cạnh dây thường hoặc CLIP thì
                // HasProductActivity vẫn true và tuyệt đối không vào nhánh này.
                ResetFullCycleAfterProductRemoved();
                State = "LẮP SẢN PHẨM";
                AddLog("Complete frame đã xác nhận tháo hoàn toàn; reset ngay dây thường và toàn bộ nhánh CLIP để lắp lại từ đầu.");
            }
            else if (hasProductEvidence && !_productDetectedThisCycle)
            {
                _cycleStartedAt = DateTime.Now;
                _productDetectedThisCycle = true;
                RecordProbeCycleStarted();
            }

            return;
        }

        // Chỉ khi không có lỗi mới cập nhật trạng thái lắp sản phẩm.
        if (_cycleActive)
        {
            ProductionElectricalSnapshot activitySnapshot =
                rowsSnapshot?.Electrical ?? _engine.GetProductionElectricalSnapshot();
            bool realtimeActivity = activitySnapshot.RealtimeEvaluationEnabled;
            bool confirmedPresence = activitySnapshot.ProductEvidence;
            bool hasCompletedConnection = activitySnapshot.PassedExpectedConnectionCount > 0;

            // Presentation enters ĐANG KIỂM TRA as soon as one expected network
            // is electrically complete. Product ownership/PASS still follows the
            // existing confirmed-presence and full-continuity safety gates.
            if ((confirmedPresence || hasCompletedConnection) &&
                !State.Equals("PASS", StringComparison.OrdinalIgnoreCase))
            {
                State = "ĐANG KIỂM TRA...";
            }

            // ProbeCounter/cycle ownership starts on the same confirmed presence.
            // Full correct topology uses the engine fast-path, so the normal
            // LẮP SẢN PHẨM -> ĐANG KIỂM TRA transition remains immediate.
            if (confirmedPresence && !_productDetectedThisCycle)
            {
                _cycleStartedAt = DateTime.Now;
                _productDetectedThisCycle = true;
                RecordProbeCycleStarted();
            }
            else if (!realtimeActivity && _productDetectedThisCycle)
            {
                // One transient loss does not reset the cycle; the engine's
                // two-frame removal confirmation owns the actual release.
                State = "TIẾP XÚC JIG/PROBE KHÔNG ỔN ĐỊNH — KIỂM TRA PROBE PIN/JIG";
            }
        }

        if (_cycleActive &&
            phase == ProductionPhase.Continuity &&
            (!IsWaterProofEnabledForCurrentModel() ||
             Volatile.Read(ref _preContinuityWaterProofPassed) != 0) &&
            _engine.ContinuityPassed &&
            !_engine.HasWiringFault &&
            _engine.ReadyToEvaluateProductFaults &&
            electrical.ProductEvidence &&
            IsProductPresenceStableForCompletion &&
            Interlocked.CompareExchange(ref _postContinuityStarted, 1, 0) == 0)
        {
            AsyncFileLogService.Current.Performance(
                $"AUTO_RESISTANCE_TRIGGER continuity_complete={_engine.ContinuityPassed} " +
                $"resistance_enabled={IsResistanceEnabledForModel(_model)} scan_running={_board.IsScanning}");
            _ = ObserveDetachedTaskAsync(StartAutomaticPostContinuityAfterPresentationAsync(
                generation, Volatile.Read(ref _productionUiCycleEpoch)), "StartAutomaticPostContinuityAfterPresentationAsync");
        }
    }

    private void ApplyAuthoritativeProductionState(ProductionElectricalSnapshot electrical)
    {
        ProductionPhase phase = CurrentProductionPhase;

        // During a model switch the old scan may still be draining while D2XX is
        // reopening/changing active range. No electrical snapshot is allowed to
        // own the operator lifecycle until reconciliation finishes.
        if (IsModelTransitionActive)
        {
            SetProductionRuntimeState(
                ProductionRuntimeState.WaitingForProduct,
                electrical.FrameSequence,
                "MODEL_TRANSITION");
            SetProductionPresentationMode(
                ProductionPresentationMode.Waiting,
                electrical.FrameSequence,
                "MODEL_TRANSITION");
            // Keep the explicit transition text chosen by the caller
            // ("ĐANG NẠP MÃ HÀNG..." / "BO ĐANG CHUẨN BỊ"). Do not let a stale
            // snapshot rewrite State while the transition barrier is active.
            return;
        }

        bool continuityPresentation =
            phase == ProductionPhase.Continuity &&
            _cycleActive &&
            !_waitForProductRelease &&
            !_waitForFaultProductRemoval &&
            !IsProductRemovalPending;

        bool confirmedPresence = electrical.ProductEvidence;
        bool hasCompletedConnection = electrical.PassedExpectedConnectionCount > 0;
        ProductionRuntimeState runtimeState = phase switch
        {
            ProductionPhase.WaitingProduct => ProductionRuntimeState.WaitingForProduct,
            ProductionPhase.WaitingProductRemoval => ProductionRuntimeState.WaitingForRemoval,
            ProductionPhase.WaitingFaultConfirmation or ProductionPhase.EquipmentError =>
                ProductionRuntimeState.Failed,
            ProductionPhase.WaterProof => ProductionRuntimeState.TestingRealtime,
            ProductionPhase.Resistance or ProductionPhase.Completed =>
                ProductionRuntimeState.PassSequence,
            _ when electrical.HasConfirmedWiringFault => ProductionRuntimeState.Failed,
            // RealtimeEvaluationEnabled is intentionally NOT a lifecycle gate.
            // A first-frame WRONG/SHORT candidate may be a transient contact while
            // changing model or inserting the harness. Keep operator state at
            // LẮP SẢN PHẨM until product presence is confirmed. Full correct
            // topology still takes the TestEngine fast-path and confirms on the
            // first authoritative frame, so normal PASS entry is not slowed.
            _ when confirmedPresence => ProductionRuntimeState.TestingRealtime,
            _ => ProductionRuntimeState.WaitingForProduct
        };

        string reason = electrical.HasConfirmedWiringFault
            ? "CONFIRMED_WIRING_FAULT"
            : confirmedPresence
                ? "PRODUCT_EVIDENCE_CONFIRMED"
                : "NO_CONFIRMED_PRODUCT_EVIDENCE";

        SetProductionRuntimeState(runtimeState, electrical.FrameSequence, reason);
        // Presentation may react to the first completed expected connection.
        // Keep the debounced runtime state authoritative for PASS/FAIL, but do
        // not let WaitingForProduct repaint the center "LẮP SẢN PHẨM" overlay
        // on top of a product that is already electrically visible.
        bool productPresentationActive =
            runtimeState != ProductionRuntimeState.WaitingForProduct ||
            (continuityPresentation && hasCompletedConnection);
        SetProductionPresentationMode(
            productPresentationActive
                ? ProductionPresentationMode.Product
                : ProductionPresentationMode.Waiting,
            electrical.FrameSequence,
            "ENGINE_SNAPSHOT");

        if (!continuityPresentation)
            return;

        State = runtimeState switch
        {
            ProductionRuntimeState.TestingRealtime when hasCompletedConnection =>
                "ĐANG KIỂM TRA...",
            ProductionRuntimeState.WaitingForProduct when hasCompletedConnection =>
                "ĐANG KIỂM TRA...",
            ProductionRuntimeState.TestingRealtime =>
                "ĐANG KIỂM TRA...",
            ProductionRuntimeState.WaitingForProduct =>
                "LẮP SẢN PHẨM",
            _ => State
        };
        if (runtimeState == ProductionRuntimeState.WaitingForProduct && !hasCompletedConnection)
        {
            // These bindings also depend on activity/presentation flags. Raw State
            // can already be LAP while its last published projection was TESTING.
            RaiseCenterPresentation();
        }
    }

    private void CaptureProductTestStartedAt()
    {
        if (_cycleTestStartedAt.HasValue)
            return;

        DateTime now = DateTime.Now;
        if (!_productDetectedThisCycle)
        {
            _cycleStartedAt = now;
            _productDetectedThisCycle = true;
            RecordProbeCycleStarted();
        }

        _cycleTestStartedAt = now < _cycleStartedAt ? _cycleStartedAt : now;
        _ = PersistActiveCycleStageAsync("TEST_STARTED");
    }

    private void MarkProductRemovalStarted()
    {
        DateTime removalStarted = _cycleRemovalStartedAt ?? DateTime.Now;
        _cycleRemovalStartedAt = removalStarted;

        TestHistoryStore? store = _recordedHistoryStore;
        string cycleId = _recordedHistoryCycleId;
        if (store is null || string.IsNullOrWhiteSpace(cycleId))
            return;

        _removalPersistenceTask = PersistRemovalTimingAsync(
            cycleId,
            removalStarted,
            removedAt: null,
            "HISTORY_REMOVAL_START");
    }

    private void MarkProductRemoved()
    {
        TestHistoryStore? store = _recordedHistoryStore;
        string cycleId = _recordedHistoryCycleId;
        if (store is null || string.IsNullOrWhiteSpace(cycleId))
            return;

        DateTime removedAt = DateTime.Now;
        DateTime removalStarted = _cycleRemovalStartedAt ?? removedAt;
        _cycleRemovalStartedAt = removalStarted;

        _removalPersistenceTask = PersistRemovalTimingAsync(
            cycleId,
            removalStarted,
            removedAt,
            "HISTORY_REMOVAL_COMPLETE");
    }

    private async Task PersistRemovalTimingAsync(
        string cycleId,
        DateTime removalStarted,
        DateTime? removedAt,
        string performanceMarker)
    {
        await _removalPersistenceGate.WaitAsync();
        try
        {
            long timestamp = Stopwatch.GetTimestamp();
            bool updated = await ProductionPersistence.UpdateRemovalTimingAsync(
                cycleId, removalStarted, removedAt, _lifetimeToken);
            if (!updated)
                return;

            double durationMs = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
            AsyncFileLogService.Current.Performance(
                $"{performanceMarker} cycle={cycleId} db_ms={durationMs:0.###}");
            if (removedAt.HasValue)
                AddLog($"History: cycle {cycleId} đã lưu xác nhận tháo toàn bộ sản phẩm.");
        }
        catch (Exception ex)
        {
            string action = removedAt.HasValue ? "tháo hoàn tất" : "bắt đầu tháo";
            AddLog($"Không thể lưu thời điểm {action} cho cycle {cycleId}: {ex.Message}");
        }
        finally
        {
            _removalPersistenceGate.Release();
        }
    }

    private static DateTime? NormalizeCycleTimestamp(DateTime? value, DateTime lower, DateTime upper)
    {
        if (value is not DateTime timestamp || timestamp < lower || timestamp > upper)
            return null;
        return timestamp;
    }

    private void ResetCycleInspectionTrace()
    {
        _productionPassSoundTask = null;
        Interlocked.Exchange(ref _preContinuityWaterProofPassed, 0);
        Interlocked.Exchange(ref _waterProofPassedChannelsMask, 0);
        _waterProofCurrentRunProfile = new WaterProofModelSettings();
        _lastWaterProofRun = null;
        _cycleContinuityCompletedAt = null;
        _cycleResistanceStartedAt = null;
        _cycleResistanceCompletedAt = null;
        _cycleWaterProofStartedAt = null;
        _cycleWaterProofCompletedAt = null;
        _cycleWaterProofSummary = string.Empty;
        _cycleWaterProofAttempts.Clear();
        _lastWaterProofMeasurements = [];
    }

    private async Task PersistActiveCycleStageAsync(string stage)
    {
        ProductModel? model = _model;
        string cycleId = _activeCycleId;
        if (model is null || string.IsNullOrWhiteSpace(cycleId))
            return;
        try
        {
            await ProductionPersistence.UpsertActiveCycleAsync(
                cycleId,
                model.PartNumber,
                model.SourcePath,
                _cycleStartedAt,
                stage,
                _lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AddLog($"Không thể lưu tiến trình cycle {cycleId}/{stage}: {ex.Message}");
        }
    }

    private void ResetFullCycleAfterProductRemoved()
    {
        if (Interlocked.CompareExchange(ref _fullCycleResetInProgress, 1, 0) != 0)
            return;

        try
        {
        // Leak result belongs to the physical product currently on the JIG.
        // Keep the three result cells visible after Leak PASS/FAIL and close
        // them only when ProductRemoved is authoritatively confirmed.
        CloseWaterProofWindow("PRODUCT_REMOVED");

        // Invalidate every queued presentation callback from the product that
        // has just been removed before Reset() emits its synchronous Changed.
        AdvanceProductionUiCycleEpoch();
        ResetManualProbeSession("product-removed");
        _engine.ResetProductCycle();
        _latchedWiringFaultRows = [];
        _latchedWiringFaultDetails = [];
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _faultRemovalClearFrames, 0);
        Interlocked.Exchange(ref _passRemovalArmed, 0);
        Interlocked.Exchange(ref _passRemovalStarted, 0);
        Interlocked.Exchange(ref _passRemovalBaselineSeen, 0);
        Interlocked.Exchange(ref _passRemovalClearFrames, 0);
        Interlocked.Exchange(ref _passProductRemoved, 0);
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _waterProofRunning, 0);
        Interlocked.Exchange(
            ref _waterProofRetestConnectorState,
            (int)WaterProofRetestConnectorState.Inactive);
        Interlocked.Exchange(ref _waterProofRetestAttempt, 0);
        Interlocked.Exchange(ref _resultRecordedThisCycle, 0);
        Interlocked.Exchange(ref _probeCycleRecordedThisCycle, 0);
        _cycleActive = true;
        SetProductionPhase(ProductionPhase.Continuity);
        _waterProofEquipmentErrorAwaitingRemoval = false;
        _productDetectedThisCycle = false;
        SetProductionRuntimeState(ProductionRuntimeState.WaitingForProduct);
        SetProductionPresentationMode(
            ProductionPresentationMode.Waiting,
            frameSequence: 0,
            reason: "PRODUCT_REMOVED");
        ResetProductPresentationCycle();
        Interlocked.Exchange(ref _productStartSoundPlayed, 0);
        _lastFaultRejectSignature = string.Empty;
        _lastPassGateSignature = string.Empty;
        _lastFaultGateSignature = string.Empty;
        _lastFaultGateSuppressedSignature = string.Empty;
        _lastPassRemainingSignature = string.Empty;
        _diagnostics.ResetProductEvidence();
        _activeCycleId = Guid.NewGuid().ToString("N");
        _cycleStartedAt = DateTime.Now;
        _cycleTestStartedAt = null;
        _cycleRemovalStartedAt = null;
        ResetCycleInspectionTrace();
        _recordedHistoryCycleId = string.Empty;
        _recordedHistoryStore = null;
        UpdateDailyLotDisplay();
        Resistance.Clear();
        ResistanceDisplayRows.Clear();
        ResetWaterProofDisplay();
        SelectedOperationTabIndex = 0;
        ClearInlineProbeContactsState(clearLastSeen: true);
        // Preview can own Candidate without ever entering the debounced tracker
        // (for example a frame intercepted by _Interlock). Confirmed removal must
        // release that presentation too and invalidate queued preview callbacks.
        lock (_probePreviewGate)
            _pendingProductionProbePreview = null;
        Interlocked.Increment(ref _productionProbePreviewUiRevision);
        SetProbePresentationState(ProbePresentationState.Released, [], 0);
        InvokeUi(ClearInlineProbeDisplay);
        RefreshDailyMasterRequirementCore(productRemovalConfirmed: true);
        RefreshFaults();
        State = ReadyStateForCurrentModel();
        RaiseCenterPresentation();
        RaiseActiveFault();
        }
        finally
        {
            Interlocked.Exchange(ref _fullCycleResetInProgress, 0);
        }
    }

    private Task InvokeUiAsync(Action action)
    {
        if (Application.Current?.Dispatcher is null || Application.Current.Dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Application.Current.Dispatcher.InvokeAsync(action).Task;
    }

    private void OnBoardLog(object? sender, string text)
    {
        AppLogLevel level = text.StartsWith("RX frame", StringComparison.OrdinalIgnoreCase) ||
                            text.StartsWith("TX ", StringComparison.OrdinalIgnoreCase)
            ? AppLogLevel.Diagnostic
            : AppLogLevel.Normal;
        AsyncFileLogService.Current.Board(text, level);
    }

    private void OnWaterProofLog(object? sender, string text)
    {
        AsyncFileLogService.Current.Board($"WATERPROOF {text}", AppLogLevel.Normal);
        AddLog($"[WATERPROOF] {text}");
        int connected = _waterProof.IsConnected ? 1 : 0;
        if (Interlocked.Exchange(ref _homeLeakConnectionState, connected) != connected)
            InvokeUi(() => Raise(nameof(HomeLeakStatusText)));
    }

    private static bool IsContinuityPreviewFrame(ScanFrame frame) =>
        frame.Mode == BoardScanMode.Production &&
        !frame.Complete &&
        frame.UnknownBytes == 0 &&
        frame.SourceCount == 1 &&
        frame.Connections.Count == 1 &&
        frame.EndMarkerCode is null &&
        !frame.TerminatorKnown;

    private bool IsWaterProofRetestConnectionPresentation =>
        CurrentProductionPhase == ProductionPhase.WaterProof &&
        (WaterProofRetestConnectorState)Volatile.Read(ref _waterProofRetestConnectorState) is
            WaterProofRetestConnectorState.AwaitingConnectorRemoval or
            WaterProofRetestConnectorState.AwaitingConnectorReconnect or
            WaterProofRetestConnectorState.Running;

    private bool TryHandleContinuityPreviewFrame(ScanFrame frame)
    {
        if (!IsContinuityPreviewFrame(frame))
            return false;

        // The sentinel frame is presentation-only. Always consume it here so it
        // can never reach discard/startup/probe/PASS/FAIL/relay logic below.
        if (!_board.IsScanning ||
            !IsRuntimeMode(RuntimeMode.Production) ||
            Volatile.Read(ref _probeSessionActive) != 0 ||
            (!MasterApproved && !IsMasterInstallationPresentation) ||
            IsIoMappingMode ||
            (CurrentProductionPhase is not (ProductionPhase.Continuity or ProductionPhase.WaterProof or ProductionPhase.WaitingProductRemoval) &&
             !IsWaterProofRetestConnectionPresentation && !IsMasterInstallationPresentation))
        {
            return true;
        }

        var relation = frame.Connections.First();
        int sourceIo = relation.Key;

        IReadOnlyCollection<int> targets = relation.Value.ToArray();
        if (_model is { DiscardContactIo.Count: > 0 } discardModel)
        {
            if (discardModel.DiscardContactIo.Contains(sourceIo))
                return true;

            targets = targets
                .Where(io => !discardModel.DiscardContactIo.Contains(io))
                .ToArray();
        }

        if (!_engine.ApplyContinuityPreviewSource(sourceIo, targets, frame.Sequence))
            return true;

        long generation = Volatile.Read(ref _runtimeGeneration);
        bool realtimeProductActivity = _engine.HasRealtimePresentationProductActivity;
        if ((CurrentProductionPhase == ProductionPhase.Continuity || IsMasterInstallationPresentation) &&
            !IsProbeOwningProductionPresentation() &&
            _presentationCycleStarted != realtimeProductActivity)
        {
            // Không chờ C0 của toàn bộ dải 4/10 card để ẩn/hiện chữ giữa màn
            // hình. Preview chỉ đổi presentation; PASS/FAIL/counter/relay và
            // ProductRemoved vẫn dùng snapshot authoritative hoàn chỉnh.
            long cycleEpoch = Volatile.Read(ref _productionUiCycleEpoch);
            InvokeUi(() =>
            {
                if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                    cycleEpoch != Volatile.Read(ref _productionUiCycleEpoch) ||
                    (CurrentProductionPhase != ProductionPhase.Continuity && !IsMasterInstallationPresentation) ||
                    IsProbeOwningProductionPresentation() ||
                    IsProductRemovalPending ||
                    _engine.HasRealtimePresentationProductActivity != realtimeProductActivity)
                {
                    return;
                }

                _presentationCycleStarted = realtimeProductActivity;
                RaiseCenterPresentation();
                if (MasterApproved)
                    State = realtimeProductActivity
                        ? "ĐANG KIỂM TRA"
                        : "LẮP SẢN PHẨM";
            });
        }
        QueueContinuityPreviewUi(generation);
        return true;
    }

    private void QueueContinuityPreviewUi(long generation)
    {
        Volatile.Write(ref _continuityPreviewUiGeneration, generation);
        Volatile.Write(ref _continuityPreviewUiCycleEpoch, Volatile.Read(ref _productionUiCycleEpoch));
        Volatile.Write(ref _continuityPreviewUiSequence, _engine.ContinuityPreviewSequence);
        Interlocked.Increment(ref _continuityPreviewUiRevision);
        if (Interlocked.CompareExchange(ref _continuityPreviewUiQueued, 1, 0) != 0)
            return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            ProcessContinuityPreviewUi();
        else
            dispatcher.BeginInvoke(ProcessContinuityPreviewUi, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ProcessContinuityPreviewUi()
    {
        long revision = Volatile.Read(ref _continuityPreviewUiRevision);
        long generation = Volatile.Read(ref _continuityPreviewUiGeneration);
        long cycleEpoch = Volatile.Read(ref _continuityPreviewUiCycleEpoch);
        long sequence = Volatile.Read(ref _continuityPreviewUiSequence);
        try
        {
            if (IsRuntimeContext(RuntimeMode.Production, generation) &&
                cycleEpoch == Volatile.Read(ref _productionUiCycleEpoch) &&
                (sequence <= 0 || _engine.LastFrameSequence <= 0 ||
                 sequence >= _engine.LastFrameSequence) &&
                Volatile.Read(ref _probeSessionActive) == 0 &&
                !IsIoMappingMode &&
                (_presentationCycleStarted || IsMasterInstallationPresentation) &&
                (CurrentProductionPhase is ProductionPhase.Continuity or ProductionPhase.WaterProof or ProductionPhase.WaitingProductRemoval ||
                 IsWaterProofRetestConnectionPresentation || IsMasterInstallationPresentation))
            {
                // RefreshFaults only synchronizes presentation rows. It does not
                // evaluate TestEngine state or trigger result/relay side effects.
                RefreshFaults();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _continuityPreviewUiQueued, 0);
            if (Volatile.Read(ref _continuityPreviewUiRevision) != revision &&
                Interlocked.CompareExchange(ref _continuityPreviewUiQueued, 1, 0) == 0)
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null || dispatcher.CheckAccess())
                    ProcessContinuityPreviewUi();
                else
                    dispatcher.BeginInvoke(ProcessContinuityPreviewUi, System.Windows.Threading.DispatcherPriority.Background);
            }
        }
    }

    private sealed record BoardFrameWorkItem(
        ScanFrame Frame,
        RuntimeMode RuntimeMode,
        long RuntimeGeneration);

    private void OnBoardFrameReceived(object? sender, ScanFrame frame)
    {
        if (IsDeviceFault || _lifetimeCts.IsCancellationRequested)
            return;

        if (_processBoardFramesInline)
        {
            ProcessBoardFrameReceived(frame);
            return;
        }

        _boardFrameQueue.Enqueue(new BoardFrameWorkItem(
            frame,
            CurrentRuntimeMode,
            Volatile.Read(ref _runtimeGeneration)));
        long depth = Interlocked.Increment(ref _boardFrameQueueDepth);
        WarnBoardFrameBacklogIfDue(depth);
        long previousHigh = Volatile.Read(ref _boardFrameQueueHighWatermark);
        while (depth > previousHigh &&
               Interlocked.CompareExchange(
                   ref _boardFrameQueueHighWatermark,
                   depth,
                   previousHigh) != previousHigh)
        {
            previousHigh = Volatile.Read(ref _boardFrameQueueHighWatermark);
        }

        try
        {
            _boardFrameSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Shutdown race: an event was already in flight when lifetime ended.
        }
    }

    private void WarnBoardFrameBacklogIfDue(long depth)
    {
        // Do not coalesce: every authoritative frame participates in removal
        // confirmation and sequence/generation gates. Diagnose backlog only.
        if (depth < 128) return;
        long now = Stopwatch.GetTimestamp();
        long previous = Volatile.Read(ref _boardFrameQueueWarningTimestamp);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(5)) return;
        if (Interlocked.CompareExchange(ref _boardFrameQueueWarningTimestamp, now, previous) != previous) return;
        AsyncFileLogService.Current.Error(
            $"BOARD_FRAME_BACKLOG_WARNING depth={depth} generation={Volatile.Read(ref _runtimeGeneration)}; frames_preserved=true");
    }

    private async Task BoardFrameWorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await _boardFrameSignal.WaitAsync(ct);
                if (!_boardFrameQueue.TryDequeue(out BoardFrameWorkItem? item))
                    continue;

                Interlocked.Decrement(ref _boardFrameQueueDepth);
                if (item.RuntimeGeneration != Volatile.Read(ref _runtimeGeneration) ||
                    item.RuntimeMode != CurrentRuntimeMode)
                {
                    Interlocked.Increment(ref _productionFramesDropped);
                    continue;
                }

                try
                {
                    ProcessBoardFrameReceived(item.Frame);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Match transport semantics: one bad observer/frame must not
                    // kill the permanent production frame consumer.
                    AsyncFileLogService.Current.Error(
                        $"BOARD_FRAME_WORKER_ERROR seq={item.Frame.Sequence} generation={item.Frame.ScanGeneration}: {ex}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void ProcessBoardFrameReceived(ScanFrame frame)
    {
        // The raw transport/scan supervisor still receives verification frames.
        // Product/probe evaluation resumes only after route recovery owns no IO.
        if (IsDeviceFault || !_board.IsConnected || Volatile.Read(ref _deferredResistanceRecoveryActive) != 0)
            return;

        if (HandleBoardRestartRemoval(frame)) return;
        if (TryHandleContinuityPreviewFrame(frame))
            return;

        bool restoreBoardPresentation = false;

        // BoardFrameActivity chỉ là telemetry cho UI LED. Subscriber presentation
        // không được phép làm gián đoạn hot path nhận/giải mã frame của bo.
        try
        {
            BoardFrameActivity?.Invoke(this, frame);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"BoardFrameActivity observer error: {ex}");
        }

        try
        {
            RuntimeMode mode = CurrentRuntimeMode;
            long generation = Volatile.Read(ref _runtimeGeneration);
            if (mode == RuntimeMode.Production &&
                frame.Mode == BoardScanMode.Production &&
                Interlocked.CompareExchange(ref _firstFrameReceivedLogged, 1, 0) == 0)
            {
                AsyncFileLogService.Current.Performance(
                    $"FIRST_FRAME_RECEIVED seq={frame.Sequence} complete={frame.Complete}");
            }

            if (frame.Mode == BoardScanMode.Production &&
                frame.Complete &&
                frame.UnknownBytes == 0 &&
                frame.Sequence > 0)
            {
                Volatile.Write(ref _lastObservedProductionFrameSequence, frame.Sequence);
                Volatile.Write(ref _lastObservedProductionScanGeneration, frame.ScanGeneration);
                restoreBoardPresentation =
                    Interlocked.Exchange(ref _boardUnavailablePresentationApplied, 0) != 0;
            }

            // _Interlock là cặp tiếp điểm thùng hàng lỗi, không phải topology sản
            // phẩm. Quan sát frame raw để phát âm/UI/interlock, rồi loại hai I/O
            // cảm biến này trước mọi startup/probe/continuity/fault engine.
            bool discardBlocksProduction = false;
            if (frame.Mode == BoardScanMode.Production &&
                _model is { DiscardContactIo.Count: > 0 } discardModel)
            {
                if (discardModel.HasDiscardInterlock && Volatile.Read(ref _topologyLearningActive) == 0)
                    discardBlocksProduction = ProcessDiscardContactFrame(
                        frame,
                        discardModel,
                        generation,
                        mode);
                frame = DiscardContactInterlock.RemoveDiscardIo(
                    frame,
                    discardModel.DiscardContactIo);
            }

            // Một lần đưa hàng qua _Interlock ngoài chu trình FAIL khóa scan logic
            // trong lúc cảm biến đang tác động. Khi cảm biến nhả, lượt 1/1 hoàn tất
            // và Production được mở khóa lại.
            ObserveHomeExitTableFrame(frame);
            if (discardBlocksProduction)
                return;

            // MainWindow vẫn giữ scan D2XX chạy nền. Dùng snapshot hoàn chỉnh này
            // để khóa chọn mã/START nếu còn bất kỳ tiếp điểm sản phẩm hoặc pin kẹt,
            // nhưng tuyệt đối không đưa frame nền vào fault engine hay relay flow.
            if (mode == RuntimeMode.Background && frame.Mode == BoardScanMode.Production)
            {
                // Cửa sổ QUÉT/HỌC MÃ là observer riêng của cùng stream. Không
                // diễn giải frame chạm GND ở đây lần thứ hai thành các cặp sản phẩm.
                if (Volatile.Read(ref _topologyLearningActive) == 0)
                {
                    ObserveElectricalFaultAlarmFrame(frame, generation);
                    HandleBackgroundProductRemovalInterlock(frame, generation);
                }
                return;
            }

            // V12.9.2: router duy nhất + cập nhật Probe theo snapshot/event hiện tại.
            // Không Task.Delay, không DispatcherTimer và không TTL để giữ contact cũ.
            if (mode == RuntimeMode.Probe)
            {
                if (Volatile.Read(ref _probeSessionActive) != 0 &&
                    frame.Mode == BoardScanMode.Probe && frame.UnknownBytes == 0)
                {
                    int[] probeIos = frame.ActiveIo
                        .Where(_board.Capacity.ContainsGlobalIo)
                        .Distinct()
                        .Take(2)
                        .OrderBy(value => value)
                        .ToArray();

                    bool hadTrackedContacts = _probeStateTracker.HasTrackedContacts;
                    bool changed = probeIos.Length > 0
                        ? UpdateInlineProbeContacts(probeIos, authoritative: true)
                        : ClearInlineProbeContactsState();
                    long probeRevision = (!hadTrackedContacts || changed)
                        ? Interlocked.Increment(ref _inlineProbeUiRevision)
                        : Volatile.Read(ref _inlineProbeUiRevision);

                    if (changed)
                    {
                        DateTime requestedAt = DateTime.Now;
                        InvokeUi(() =>
                        {
                            if (!IsRuntimeContext(RuntimeMode.Probe, generation) ||
                                Volatile.Read(ref _probeSessionActive) == 0 ||
                                probeRevision != Volatile.Read(ref _inlineProbeUiRevision))
                            {
                                return;
                            }

                            if (probeIos.Length > 0)
                                ShowInlineProbeContacts(probeIos);
                            else
                                ClearInlineProbeDisplay();

                            TestViewDiagnostics.LogProbeLatency(frame, requestedAt, probeIos);
                        });
                    }

                    ScanFrameReceived?.Invoke(this, frame);
                }

                return;
            }

            if (mode == RuntimeMode.Production &&
                Volatile.Read(ref _probeSessionActive) == 0 &&
                frame.Mode == BoardScanMode.Production)
            {
                Interlocked.Increment(ref _productionFramesReceived);

                if (Volatile.Read(ref _freshFrameGateActive) != 0)
                {
                    long cycleStartSequence = Volatile.Read(ref _cycleStartFrameSequence);
                    long cycleStartGeneration = Volatile.Read(ref _cycleStartScanGeneration);
                    bool sameScanSession = cycleStartGeneration == 0 ||
                                           frame.ScanGeneration == 0 ||
                                           frame.ScanGeneration == cycleStartGeneration;
                    bool authoritativeFrame = frame.Complete &&
                                              frame.UnknownBytes == 0 &&
                                              frame.TerminatorKnown &&
                                              ((frame.ExpectedIoCount == 0 && frame.ScanUnitCount == 0) ||
                                               (frame.ExpectedIoCount == _board.Capacity.TotalIoCapacity &&
                                                frame.ScanUnitCount == _board.Capacity.ScanCardCount));
                    if (!authoritativeFrame)
                    {
                        Interlocked.Increment(ref _productionFramesDropped);
                        LogContinuousScanMetricsIfDue();
                        return;
                    }
                    if (cycleStartSequence > 0 &&
                        sameScanSession &&
                        frame.Sequence > 0 &&
                        frame.Sequence <= cycleStartSequence)
                    {
                        if (Interlocked.CompareExchange(ref _stalePreCycleFrameLogged, 1, 0) == 0)
                        {
                            AsyncFileLogService.Current.Performance(
                                $"PASS_GATE seq={frame.Sequence} cycleStartSeq={cycleStartSequence} " +
                                $"generation={frame.ScanGeneration}/{cycleStartGeneration} scanMode={frame.Mode} " +
                                $"frameComplete={frame.Complete} reason=STALE_PRE_CYCLE_FRAME action=ignored");
                        }

                        Interlocked.Increment(ref _productionFramesDropped);
                        LogContinuousScanMetricsIfDue();
                        return;
                    }

                    Interlocked.Exchange(ref _freshFrameGateActive, 0);
                    AsyncFileLogService.Current.Performance(
                        $"FRESH_FRAME_ACCEPTED seq={frame.Sequence} cycleStartSeq={cycleStartSequence} " +
                        $"generation={frame.ScanGeneration}/{cycleStartGeneration}");
                }

                ObserveElectricalFaultAlarmFrame(frame, generation);

                // Probe classification phải hoàn tất trước mọi ProductEvidence,
                // startup product interlock và wiring evaluator. Preview candidate
                // cùng sequence/generation cũng được quarantine tại đây.
                bool frameClassifiedAsProbe =
                    TryDetectInlineProbeContacts(frame, out int[] touchedIos);
                bool probeTransitionPendingAtFrameStart =
                    _probeStateTracker.HasTrackedContacts;

                // Không có eligible expected network là LiveTopology mode, không
                // phụ thuộc tên file/kích thước hay cờ parser của một biến thể THT.
                if (IsIoMappingMode)
                {
                    ProcessIoMappingFrame(
                        frame,
                        generation,
                        frameClassifiedAsProbe ? touchedIos : Array.Empty<int>());
                    Interlocked.Increment(ref _productionFramesProcessed);
                    LogContinuousScanMetricsIfDue();
                    return;
                }

                if (!frameClassifiedAsProbe &&
                    !probeTransitionPendingAtFrameStart &&
                    !HandleStartupIoInterlock(frame, generation))
                {
                    LogContinuousScanMetricsIfDue();
                    return;
                }

                // Probe là lớp quan sát SONG SONG. Snapshot có chữ ký fan-in
                // mạnh được cô lập khỏi TestEngine; fault Production đã có
                // vẫn giữ nguyên. UI chỉ đổi khi tracker đổi state.
                bool probeChanged;
                bool preserveProductionFaultsForProbe = false;
                int[] displayedProbeIos;
                if (_manualProbeSession.IsActive)
                {
                    preserveProductionFaultsForProbe = ProcessManualProbeFrame(frame, generation);
                }
                else if (frameClassifiedAsProbe)
                {
                    Interlocked.Increment(ref _productionFramesRoutedToProbe);
                    preserveProductionFaultsForProbe = true;
                    bool hadTrackedContacts = _probeStateTracker.HasTrackedContacts;
                    probeChanged = UpdateInlineProbeContacts(touchedIos);
                    displayedProbeIos = SnapshotInlineProbeContacts();
                    bool probeTrackingStarted =
                        !hadTrackedContacts && _probeStateTracker.HasTrackedContacts;
                    if (probeTrackingStarted && !probeChanged)
                        SetProbePresentationState(ProbePresentationState.Candidate, touchedIos, frame.Sequence);
                    if (probeChanged && displayedProbeIos.Length > 0)
                        SetProbePresentationState(ProbePresentationState.Touch, displayedProbeIos, frame.Sequence);
                    long probeRevision = (probeTrackingStarted || probeChanged)
                        ? Interlocked.Increment(ref _inlineProbeUiRevision)
                        : Volatile.Read(ref _inlineProbeUiRevision);

                    // Nếu một frame đầu của cùng thao tác chạm đã kịp tạo candidate
                    // WRONG/SHORT trước khi đủ chữ ký classifier, xóa đúng các fault
                    // liên quan Pin đầu dò. Fault thật ở I/O khác vẫn được giữ nguyên.
                    _engine.SuppressProbeRelatedWiringFaults(touchedIos);
                    if (!_engine.HasWiringFault)
                    {
                        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
                        _sound.SetWiringFaultAlarm(false);
                    }

                    TestEnginePresentationSnapshot probeSnapshot =
                        _engine.CapturePresentationSnapshot(removal: false);
                    if (probeChanged)
                    {
                        DateTime requestedAt = DateTime.Now;
                        InvokeUi(() =>
                        {
                            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                                Volatile.Read(ref _probeSessionActive) != 0 ||
                                probeRevision != Volatile.Read(ref _inlineProbeUiRevision))
                            {
                                return;
                            }

                            ApplyProbePresentationSnapshot(
                                probeSnapshot,
                                displayedProbeIos,
                                released: false,
                                frame.Sequence);
                            TestViewDiagnostics.LogProbeLatency(frame, requestedAt, displayedProbeIos);
                        });
                    }
                }
                else
                {
                    // Một frame chuyển tiếp có thể tụt dưới ngưỡng fan-in trước
                    // khi contact biến mất hoàn toàn. Giữ cách ly cho tới khi
                    // tracker nhận đủ RELEASE frame, nếu không frame đuôi này sẽ
                    // lọt sang ProductDetect/WRONG_CANDIDATE.
                    bool probeTransitionPending = _probeStateTracker.HasTrackedContacts;
                    bool directConnectionEvidence =
                        ProbeContactClassifier.HasDirectConnectionEvidence(frame);
                    bool discardContactClosed =
                        Volatile.Read(ref _discardContactClosed) != 0 &&
                        _model is { HasDiscardInterlock: true };
                    probeChanged = discardContactClosed
                        ? false
                        : UpdateInlineProbeContacts(Array.Empty<int>());
                    // A preview may have been rejected by the authoritative
                    // complete frame before the tracker acquired any contacts.
                    // Update(empty) then returns false although Candidate still
                    // hides the waiting center. Release only that orphaned UI,
                    // leaving electrical faults and product-removal gates intact.
                    if (!discardContactClosed && frame.Complete && !_probeStateTracker.HasTrackedContacts &&
                        CurrentProbePresentationState is ProbePresentationState.Candidate or ProbePresentationState.Touch)
                    {
                        lock (_probePreviewGate)
                            probeChanged |= _pendingProductionProbePreview is null;
                    }
                    // Trace Htdrv: sau khi nhấc đầu dò, dây chập còn lại xuất hiện
                    // ngay thành cạnh low-fan-in (hit=1). Không được để debounce
                    // RELEASE nuốt các frame điện thật đầu tiên của thao tác ngắn.
                    preserveProductionFaultsForProbe =
                        probeTransitionPending && !directConnectionEvidence;
                    if (preserveProductionFaultsForProbe)
                        Interlocked.Increment(ref _productionFramesRoutedToProbe);

                    if (probeChanged)
                    {
                        SetProbePresentationState(
                            ProbePresentationState.Released,
                            Array.Empty<int>(),
                            frame.Sequence);
                        long probeRevision = Interlocked.Increment(ref _inlineProbeUiRevision);
                        TestEnginePresentationSnapshot probeSnapshot =
                            _engine.CapturePresentationSnapshot(removal: false);
                        DateTime requestedAt = DateTime.Now;
                        InvokeUi(() =>
                        {
                            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                                Volatile.Read(ref _probeSessionActive) != 0 ||
                                probeRevision != Volatile.Read(ref _inlineProbeUiRevision))
                            {
                                return;
                            }

                            ApplyProbePresentationSnapshot(
                                probeSnapshot,
                                Array.Empty<int>(),
                                released: true,
                                frame.Sequence);
                            TestViewDiagnostics.LogProbeLatency(frame, requestedAt, Array.Empty<int>());
                        });
                    }
                }

                long processStarted = Stopwatch.GetTimestamp();
                // Drop only the presentation overlay immediately before the
                // authoritative C0 snapshot is evaluated. PASS/FAIL state itself
                // has never been changed by the preview path.
                bool continuityPreviewCleared = false;
                bool engineChanged = false;
                if (preserveProductionFaultsForProbe)
                    _productPresenceStability.Reset();
                // Product presence comes only from model-aware connectivity in
                // the complete engine snapshot. Raw/self-edge activity cannot
                // move the operator UI into the Testing state.
                // Chữ ký Probe mạnh chỉ là lớp quan sát. Không được
                // đổi LẮP SẢN PHẨM -> ĐANG TEST chỉ vì target đầu dò.
                if (!preserveProductionFaultsForProbe)
                {
                    _engine.ClearProbeEvidenceExclusions();
                    continuityPreviewCleared = _engine.ClearContinuityPreview();
                    if (MasterApproved)
                        _productPresenceStability.PrepareFrameContext(
                            generation, Volatile.Read(ref _productionUiCycleEpoch), frame.ScanGeneration);
                    engineChanged = _engine.ProcessFrame(frame, false);
                    ObserveWaterProofRemovalDuringRun();
                    bool presenceConfirmedNow = ObserveProductPresenceForCompletion(frame, generation, processStarted);
                    if (presenceConfirmedNow)
                        OnEngineChanged(_engine, EventArgs.Empty);

                    // ProductRemoved after a committed FAIL must be driven by the
                    // authoritative frame stream itself, not by whether TestEngine
                    // happened to raise Changed/UI presentation for that frame.
                    // This fixes Leak FAIL when the operator removes the product
                    // while D2XX is stopped: the restarted scan sees only empty
                    // frames and must return to CHỜ LẮP after two clean frames.
                    if (engineChanged)
                        ObserveLiveWiringFaultsDuringRemoval(generation);
                    ObserveFaultProductRemovalFrame(frame, generation);
                    ObservePassProductRemovalFrame(frame, generation);
                    ObserveMasterSampleRemovalFrame(frame, generation);
                }

                // Confirmed WRONG/SHORT is a production safety decision, not a
                // presentation decision. Start stop/commit immediately on the
                // serialized frame worker; Dispatcher rendering may follow later.
                if (engineChanged)
                    TryBeginConfirmedWiringFaultHandling(generation);

                Interlocked.Increment(ref _productionFramesProcessed);
                if (continuityPreviewCleared && !engineChanged)
                    QueueContinuityPreviewUi(generation);
                if (!preserveProductionFaultsForProbe && restoreBoardPresentation && !engineChanged)
                {
                    // UI đã xóa snapshot lúc đổi lifecycle. Frame đầu tiên của phiên mới
                    // phải dựng lại presentation kể cả topology vật lý không đổi.
                    OnEngineChanged(_engine, EventArgs.Empty);
                }
                // Retry a failed presentation on the next authoritative frame,
                // even when its topology did not change. Never spin on the same request.
                if (Interlocked.Exchange(ref _enginePresentationRecoveryPending, 0) != 0)
                    OnEngineChanged(_engine, EventArgs.Empty);
                PlayProductStartSoundOnce(generation, preserveProductionFaultsForProbe);
                if (preserveProductionFaultsForProbe)
                    LogProbeProductEvidence(frame);
                double processMs = Stopwatch.GetElapsedTime(processStarted).TotalMilliseconds;
                // Diagnostic topology có thể lớn hàng trăm network. Chỉ dựng khi
                // trạng thái logic đổi; frame giống hệt vẫn đi qua debounce engine.
                if (engineChanged)
                    LogPassGateAfterProductionFrame(frame, processMs);
                LogContinuousScanMetricsIfDue();
                if (processMs > 50)
                    AsyncFileLogService.Current.Performance(
                        $"HOT_PATH_WARNING phase=TestEngine.ProcessFrame seq={frame.Sequence} duration_ms={processMs:0.###}");
                if (Interlocked.CompareExchange(ref _firstLogicalStateLogged, 1, 0) == 0)
                {
                    AsyncFileLogService.Current.Performance(
                        $"FIRST_LOGICAL_STATE_READY seq={frame.Sequence} duration_ms={processMs:0.###}");
                }
            }

            // Background/ShuttingDown: chỉ quét nền, không test và không tạo lỗi.
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // This synchronous observer evaluates snapshots/presentation, not
            // D2XX I/O. Hardware operations have their own fault boundaries.
            ReportSoftwareObserverError(ex, "BoardFrameReceived");
        }
        finally
        {
            TryReleaseElectricalFaultAlarmAfterRemoval();
        }
    }

    private void OnProductionProbePreviewReceived(
        object? sender,
        ProductionProbePreview preview)
    {
        if (IsDeviceFault ||
            !_board.IsScanning ||
            !IsRuntimeMode(RuntimeMode.Production) ||
            Volatile.Read(ref _probeSessionActive) != 0)
        {
            return;
        }

        int[] probeIos = preview.ActiveIo
            .Where(_board.Capacity.ContainsGlobalIo)
            .Distinct()
            .Take(2)
            .OrderBy(value => value)
            .ToArray();
        if (probeIos.Length == 0)
            return;

        // Preview trước C0 vừa quarantine complete frame sắp tới, vừa sở hữu
        // presentation ngay. Đây chỉ là UI; Product state/engine/sound giữ nguyên.
        lock (_probePreviewGate)
            _pendingProductionProbePreview = preview with { ActiveIo = probeIos };
        long contactRevision = Volatile.Read(ref _inlineProbeUiRevision);
        long previewRevision = Interlocked.Increment(ref _productionProbePreviewUiRevision);
        SetProbePresentationState(
            ProbePresentationState.Candidate,
            probeIos,
            preview.Sequence);
        long generation = Volatile.Read(ref _runtimeGeneration);
        InvokeUi(() =>
        {
            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                Volatile.Read(ref _probeSessionActive) != 0 ||
                contactRevision != Volatile.Read(ref _inlineProbeUiRevision) ||
                previewRevision != Volatile.Read(ref _productionProbePreviewUiRevision) ||
                CurrentProbePresentationState == ProbePresentationState.Touch ||
                Volatile.Read(ref _inlineProbeContactIo) != 0)
            {
                return;
            }

            ShowProductionProbePreview(probeIos, preview.Sequence);
        });
        AsyncFileLogService.Current.Performance(
            $"PROBE_PREVIEW candidate={string.Join(",", probeIos.Select(io => $"IO{io}"))} " +
            $"seq={preview.Sequence} hits={preview.PeakHitCount}/{preview.RequiredHitCount}",
            AppLogLevel.Diagnostic);
    }

    private void ArmFaultProductRemoval(ProductModel model)
    {
        _waitForFaultProductRemoval = true;
        Interlocked.Exchange(ref _faultProductRemoved, 0);
        Interlocked.Exchange(ref _faultRemovalClearFrames, 0);
        SetProductRemovalPending(true);
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        SetProductionPhase(ProductionPhase.WaitingProductRemoval);

        if (model.HasDiscardInterlock)
        {
            Interlocked.Exchange(ref _discardRequiredForFault, 1);
            bool currentlyClosed = Volatile.Read(ref _discardContactClosed) != 0;
            _discardInterlock.Arm(currentlyClosed);
            AddLog(
                $"[DISCARD] Đã ARM cặp IO({model.DiscardContactIo[0]})-IO({model.DiscardContactIo[1]}); " +
                (currentlyClosed
                    ? "cảm biến đang tác động khi ARM; chờ nhả làm baseline rồi đưa hàng qua 1 lần."
                    : "chờ đưa hàng qua cảm biến 1 lần (tác động rồi nhả)."));
        }
        else
        {
            Interlocked.Exchange(ref _discardRequiredForFault, 0);
            _discardInterlock.Reset();
        }
    }

    private void ShowFaultConfirmationDialog(
        IReadOnlyList<FaultDetail> faults,
        ProductModel model,
        Window? owner = null)
    {
        bool missingConnection = faults.Any(fault => fault.Type == ProductFaultType.OpenCircuit) &&
            _productionSettings.MissingConnectionConfirmationEnabled;
        var dialog = new JBZUniversalTester.Views.FaultConfirmationWindow(
            faults,
            missingConnection
                ? "Vui lòng kiểm tra lại sản phẩm xem có đứt dây / tuột tuýt không. Bấm XÁC NHẬN để xử lý hàng lỗi, mở JIG và tháo sản phẩm." +
                  (model.HasDiscardInterlock ? " Đưa hàng lỗi qua cảm biến thùng NG 1 lần." : "")
                : model.HasDiscardInterlock
                ? "Bấm XÁC NHẬN để mở JIG. Sau đó đưa hàng lỗi qua cảm biến thùng NG 1 lần."
                : "Bấm XÁC NHẬN để mở đầu gá và tháo sản phẩm.",
            model: model, language: TestViewLanguage);
        Window? resolvedOwner = owner ?? ResolveOperatorDialogOwner();
        if (resolvedOwner is not null)
            dialog.Owner = resolvedOwner;
        dialog.ShowDialog();
    }

    private async Task ArmFaultRemovalWithoutConfirmationAsync(
        ProductModel model,
        string reason,
        bool retainFaultState = false)
    {
        string faultState = State;
        AddLog(
            $"[FAIL-NO-DIALOG] Reason={reason}; kết quả FAIL đã ghi History; " +
            "không mở FaultConfirmationWindow, không kích relay.");
        ArmFaultProductRemoval(model);
        await StartProductionScanAndVerifyFrameAsync(
            CurrentCycleToken(),
            $"{reason}_NO_CONFIRMATION");
        State = _waitForFaultProductRemoval
            ? (retainFaultState ? faultState : FaultRemovalWaitingText(model))
            : "LẮP SẢN PHẨM";
    }

    private static string FaultRemovalWaitingText(ProductModel model) =>
        model.HasDiscardInterlock
            ? "CHỜ XÁC NHẬN THÙNG LỖI"
            : "CHỜ THÁO SẢN PHẨM";

    private static (int First, int Second) WiringPairKey(int source, int target) =>
        (Math.Min(source, target), Math.Max(source, target));

    private void ObserveLiveWiringFaultsDuringRemoval(long generation)
    {
        if (!IsProductionFaultContext(generation) ||
            (!_waitForFaultProductRemoval &&
             CurrentProductionPhase != ProductionPhase.WaitingFaultConfirmation) ||
            Volatile.Read(ref _wiringFaultHandlingStarted) == 0)
        {
            return;
        }

        FaultRow[] currentRows = _engine.BuildRows()
            .Where(row => row.ProductFaultType != ProductFaultType.None &&
                          row.ActualSourceIo.HasValue && row.ActualTargetIo.HasValue)
            .ToArray();
        FaultRow[] previousRows = _latchedWiringFaultRows;
        if (previousRows.Select(row => row.PresentationKey)
            .SequenceEqual(currentRows.Select(row => row.PresentationKey), StringComparer.Ordinal))
            return;

        HashSet<(int First, int Second)> previousPairs = previousRows
            .Where(row => row.ActualSourceIo.HasValue && row.ActualTargetIo.HasValue)
            .Select(row => WiringPairKey(row.ActualSourceIo!.Value, row.ActualTargetIo!.Value))
            .ToHashSet();
        HashSet<(int First, int Second)> currentPairs = currentRows
            .Select(row => WiringPairKey(row.ActualSourceIo!.Value, row.ActualTargetIo!.Value))
            .ToHashSet();
        _latchedWiringFaultRows = currentRows;
        _latchedWiringFaultDetails = _engine.WiringFaults
            .OrderBy(pair => previousPairs.Contains(WiringPairKey(pair.SourceIo, pair.TargetIo)) ? 1 : 0)
            .ThenBy(pair => pair.SourceIo)
            .ThenBy(pair => pair.TargetIo)
            .Select(BuildWiringFaultDetail)
            .ToArray();
        AddLog($"[FAIL-LIVE] added={string.Join(", ", currentPairs.Except(previousPairs))} " +
               $"removed={string.Join(", ", previousPairs.Except(currentPairs))}");
        InvokeUi(() =>
        {
            if (IsProductionFaultContext(generation) &&
                (_waitForFaultProductRemoval ||
                 CurrentProductionPhase == ProductionPhase.WaitingFaultConfirmation))
                RefreshFaults();
        });
    }

    private void ObserveFaultProductRemovalFrame(ScanFrame frame, long generation)
    {
        if (!_waitForFaultProductRemoval ||
            Volatile.Read(ref _faultProductRemoved) != 0 ||
            !IsProductionFaultContext(generation) ||
            !frame.Complete ||
            frame.UnknownBytes != 0 ||
            !frame.TerminatorKnown)
        {
            return;
        }

        // A short entirely outside the THT is still an occupied JIG. Require
        // every real connection to clear before re-arming the next cycle.
        if (!_engine.IsFaultConnectionReleased)
        {
            Interlocked.Exchange(ref _faultRemovalClearFrames, 0);
            return;
        }

        int clearFrames = Interlocked.Increment(ref _faultRemovalClearFrames);
        AsyncFileLogService.Current.Performance(
            $"FAULT_REMOVAL_CLEAR_FRAME seq={frame.Sequence} generation={frame.ScanGeneration} " +
            $"count={Math.Min(clearFrames, ProductReleaseConfirmationFrames)}/{ProductReleaseConfirmationFrames}");

        if (clearFrames < ProductReleaseConfirmationFrames ||
            Interlocked.CompareExchange(ref _faultProductRemoved, 1, 0) != 0)
        {
            return;
        }

        MarkProductRemoved();
        AsyncFileLogService.Current.Performance(
            $"FAULT_REMOVAL_CONFIRMED seq={frame.Sequence} generation={frame.ScanGeneration} source=FRAME_STREAM");

        // Completion mutates WPF-bound state. Queue exactly one UI completion;
        // the Interlocked gate above also makes the legacy Changed/UI path safe
        // if it arrives for the same frame.
        InvokeUi(() =>
        {
            if (!_waitForFaultProductRemoval)
                return;

            TryCompleteFaultProductRemoval();
        });
    }

    private void ObservePassProductRemovalFrame(ScanFrame frame, long generation)
    {
        if (!_waitForProductRelease ||
            Volatile.Read(ref _passRemovalArmed) == 0 ||
            _waterProofEquipmentErrorAwaitingRemoval ||
            _waitForFaultProductRemoval ||
            Volatile.Read(ref _passProductRemoved) != 0 ||
            !IsProductionFaultContext(generation) ||
            !frame.Complete ||
            frame.UnknownBytes != 0 ||
            !frame.TerminatorKnown)
        {
            return;
        }

        bool fullPassedTopology = _engine.ContinuityPassed && !_engine.HasWiringFault;

        // Sau relay/JIG, scan mới có thể cho vài frame rỗng tạm thời. Khi
        // topology PASS xuất hiện lại, đây là baseline chắc chắn rằng sản phẩm
        // vẫn còn nguyên trên JIG. Trong trạng thái này UI phải tiếp tục PASS.
        if (fullPassedTopology &&
            Volatile.Read(ref _passRemovalStarted) == 0)
        {
            if (Interlocked.Exchange(ref _passRemovalBaselineSeen, 1) == 0)
            {
                AsyncFileLogService.Current.Performance(
                    $"PASS_REMOVAL_BASELINE_READY seq={frame.Sequence} generation={frame.ScanGeneration}");
            }

            Interlocked.Exchange(ref _passRemovalClearFrames, 0);
            return;
        }

        if (Volatile.Read(ref _passRemovalStarted) == 0)
        {
            // Chỉ một topology PASS đã reacquire sau restart mới là baseline
            // hợp lệ để quan sát cạnh tháo. Frame rỗng lúc scan/relay vừa khởi
            // động lại không chứng minh expected connection đã từng quay lại.
            if (Volatile.Read(ref _passRemovalBaselineSeen) == 0)
                return;

            if (Interlocked.CompareExchange(ref _passRemovalStarted, 1, 0) == 0)
            {
                AsyncFileLogService.Current.Performance(
                    $"PASS_REMOVAL_STARTED seq={frame.Sequence} generation={frame.ScanGeneration} " +
                    "reason=EXPECTED_CONNECTION_LOST");

                InvokeUi(() =>
                {
                    if (!_waitForProductRelease ||
                        Volatile.Read(ref _passProductRemoved) != 0)
                    {
                        return;
                    }

                    State = "THÁO SẢN PHẨM";
                    RaiseCenterPresentation();
                    RefreshFaults();
                });
            }
        }

        // Từ khi operator đã bắt đầu tháo, nếu vẫn còn bất kỳ connectivity nào
        // thì giữ trạng thái THÁO SẢN PHẨM và hiện các connection còn trên JIG.
        if (!_engine.IsProductReleased)
        {
            Interlocked.Exchange(ref _passRemovalClearFrames, 0);
            return;
        }

        int clearFrames = Interlocked.Increment(ref _passRemovalClearFrames);
        AsyncFileLogService.Current.Performance(
            $"PASS_REMOVAL_CLEAR_FRAME seq={frame.Sequence} generation={frame.ScanGeneration} " +
            $"count={Math.Min(clearFrames, ProductReleaseConfirmationFrames)}/{ProductReleaseConfirmationFrames}");

        if (clearFrames < ProductReleaseConfirmationFrames ||
            Interlocked.CompareExchange(ref _passProductRemoved, 1, 0) != 0)
        {
            return;
        }

        MarkProductRemoved();
        AsyncFileLogService.Current.Performance(
            $"PASS_REMOVAL_CONFIRMED seq={frame.Sequence} generation={frame.ScanGeneration} source=FRAME_STREAM");

        InvokeUi(TryCompletePassProductRemoval);
    }

    private void ObserveHomeExitTableFrame(ScanFrame frame)
    {
        if (frame.Mode != BoardScanMode.Production || !frame.Complete ||
            frame.UnknownBytes != 0 || !frame.TerminatorKnown ||
            (frame.ExpectedIoCount != 0 && frame.ExpectedIoCount != _board.Capacity.TotalIoCapacity) ||
            (frame.ScanUnitCount != 0 && frame.ScanUnitCount != _board.Capacity.ScanCardCount))
        {
            Interlocked.Exchange(ref _homeExitClearFrames, 0);
            return;
        }
        long previousGeneration = Volatile.Read(ref _homeExitScanGeneration);
        if (frame.ScanGeneration < previousGeneration) return;
        if (frame.ScanGeneration == previousGeneration && frame.Sequence <= Volatile.Read(ref _homeExitFrameSequence)) return;
        if (frame.ScanGeneration != previousGeneration) Interlocked.Exchange(ref _homeExitClearFrames, 0);
        Volatile.Write(ref _homeExitScanGeneration, frame.ScanGeneration);
        Volatile.Write(ref _homeExitFrameSequence, frame.Sequence);
        bool empty = frame.ActiveIo.Count == 0 && !frame.Connections.Any(source => source.Value.Any(target => target != source.Key));
        Interlocked.Exchange(ref _homeExitClearFrames, empty
            ? Math.Min(ProductReleaseConfirmationFrames, Volatile.Read(ref _homeExitClearFrames) + 1) : 0);
    }

    private void TryCompletePassProductRemoval()
    {
        if (IsDeviceFault || !_waitForProductRelease ||
            Volatile.Read(ref _passRemovalArmed) == 0 ||
            Volatile.Read(ref _passProductRemoved) == 0)
        {
            return;
        }

        if (Volatile.Read(ref _deferredResistanceRecoveryActive) != 0)
            return;
        bool recoverInBackground = _engine.HasDeferredResistanceRecovery;
        string removedCycleId = _activeCycleId;
        TaskCompletionSource? recoveryCompletion = null;
        if (recoverInBackground)
        {
            recoveryCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _deferredResistanceRecoveryTask = recoveryCompletion.Task;
            Interlocked.Exchange(ref _deferredResistanceRecoveryActive, 1);
            _engine.SetFrameProcessingEnabled(false);
        }

        _waitForProductRelease = false;
        Interlocked.Exchange(ref _passRemovalArmed, 0);
        SetProductRemovalPending(false);
        bool returnedToMain =
            Interlocked.Exchange(ref _removalMonitoringFromMain, 0) != 0;
        bool rearmAfterRemoval =
            Interlocked.Exchange(ref _rearmAfterProductRemoval, 1) != 0;
        bool wasWaterProofEquipmentRecovery = _waterProofEquipmentErrorAwaitingRemoval;
        _waterProofEquipmentErrorAwaitingRemoval = false;

        ResetFullCycleAfterProductRemoved();

        if (returnedToMain || !rearmAfterRemoval)
        {
            _cycleActive = false;
            SetProductionPhase(ProductionPhase.WaitingProduct);
            _engine.SetFrameProcessingEnabled(false);
            if (returnedToMain)
                SwitchRuntimeMode(RuntimeMode.Background);
        }

        State = "CHỜ LẮP SẢN PHẨM";
        AddLog(wasWaterProofEquipmentRecovery
            ? "Đã tháo sản phẩm sau lỗi thiết bị leak - ARM lại chu kỳ, leak COM sẽ reconnect ở lần chạy kế tiếp."
            : "PASS đã tháo hoàn toàn: toàn bộ continuity sản phẩm đã mất -> ARM lượt test mới.");
        if (recoverInBackground)
            _ = RecoverResistanceAfterProductRemovalAsync(_model, removedCycleId, recoveryCompletion!);
    }

    private async Task WaitForResistanceRecoveryAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _deferredResistanceRecoveryActive) != 0)
            await _deferredResistanceRecoveryTask.WaitAsync(ct);
    }

    private async Task RecoverResistanceAfterProductRemovalAsync(ProductModel? model, string cycleId, TaskCompletionSource completion)
    {
        // Publish LẮP SẢN PHẨM and release the removed product first. Yield also
        // ensures the shared task is assigned before another hardware caller waits.
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        try
        {
            _scanSupervisor.Suspend("ResistanceRecoveryAfterRemoval");
            AddLog($"RESISTANCE_RECOVERY_AFTER_REMOVAL BEGIN cycle={cycleId}; nền, màn hình đã chờ lắp sản phẩm mới.");
            await _engine.CompleteDeferredResistanceRecoveryAsync();
            if (_lifetimeCts.IsCancellationRequested || IsDeviceFault || !ReferenceEquals(_model, model) ||
                IsManualModeActive || CurrentRuntimeMode is not (RuntimeMode.Production or RuntimeMode.Background))
                return;
            bool ready = await StartProductionScanAndVerifyFrameAsync(_lifetimeToken,
                "RESISTANCE_RECOVERY_AFTER_REMOVAL", recoveryOwner: true);
            AddLog($"RESISTANCE_RECOVERY_AFTER_REMOVAL END cycle={cycleId} ready={ready}.");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "ResistanceRecoveryAfterRemoval");
        }
        finally
        {
            Interlocked.Exchange(ref _deferredResistanceRecoveryActive, 0);
            if (!_lifetimeCts.IsCancellationRequested && !IsDeviceFault)
                _engine.SetFrameProcessingEnabled(CurrentRuntimeMode == RuntimeMode.Production && _cycleActive && !IsModelTransitionActive);
            completion.TrySetResult();
        }
    }

    private void TryCompleteFaultProductRemoval()
    {
        if (!_waitForFaultProductRemoval ||
            Volatile.Read(ref _faultProductRemoved) == 0)
        {
            return;
        }

        bool discardRequired = Volatile.Read(ref _discardRequiredForFault) != 0;
        if (discardRequired && !_discardInterlock.IsCompleted)
        {
            State = "CHỜ XÁC NHẬN THÙNG LỖI";
            return;
        }

        _waitForFaultProductRemoval = false;
        _sound.SetWiringFaultAlarm(false);
        Interlocked.Exchange(ref _faultRemovalClearFrames, 0);
        SetProductRemovalPending(false);
        bool returnedToMain =
            Interlocked.Exchange(ref _removalMonitoringFromMain, 0) != 0;
        _discardInterlock.Arm(Volatile.Read(ref _discardContactClosed) != 0);
        Interlocked.Exchange(ref _discardRequiredForFault, 0);
        ResetFullCycleAfterProductRemoved();
        if (returnedToMain)
        {
            _cycleActive = false;
            SetProductionPhase(ProductionPhase.WaitingProduct);
            SwitchRuntimeMode(RuntimeMode.Background);
            _engine.SetFrameProcessingEnabled(false);
        }

        State = "CHỜ LẮP SẢN PHẨM";
        AddLog(discardRequired
            ? "Đã tháo sản phẩm và xác nhận thùng hàng lỗi - mở khóa chu kỳ mới."
            : "Đã tháo sản phẩm lỗi - chờ lắp sản phẩm lại.");
    }

    private bool ProcessDiscardContactFrame(
        ScanFrame frame,
        ProductModel model,
        long generation,
        RuntimeMode mode)
    {
        if (!frame.Complete || frame.UnknownBytes != 0)
            return Volatile.Read(ref _discardStandaloneLocked) != 0;

        IReadOnlyList<int> activeDiscardIo = DiscardContactInterlock.GetActiveContactIo(
            frame,
            model.DiscardContactIo);
        bool closed = activeDiscardIo.Count > 0;
        int previous = Interlocked.Exchange(ref _discardContactClosed, closed ? 1 : 0);

        if (closed && previous == 0)
        {
            _sound.PlayDiscardContact();
            AddLog(
                $"[DISCARD] Cảm biến tác động: " +
                string.Join(", ", activeDiscardIo.Select(io => $"IO({io})")) + ".");
        }

        if (mode == RuntimeMode.Production && previous != (closed ? 1 : 0))
        {
            int[] displayIo = closed ? model.DiscardContactIo.ToArray() : [];
            InvokeUi(() =>
            {
                if (!IsRuntimeContext(RuntimeMode.Production, generation))
                    return;

                if (displayIo.Length > 0)
                    ShowDiscardContacts(displayIo);
                else
                    ClearInlineProbeDisplay();
            });
        }

        DiscardContactTransition transition = _discardInterlock.Observe(closed);
        if (transition == DiscardContactTransition.FirstPassDetected)
        {
            AddLog("[DISCARD] Đã nhận hàng qua cảm biến - chờ cảm biến nhả để hoàn tất 1/1.");
            if (_waitForFaultProductRemoval)
            {
                InvokeUi(() => State = "CHỜ XÁC NHẬN THÙNG LỖI");
            }
            else if (mode is RuntimeMode.Production or RuntimeMode.Background)
            {
                LockProductionForStandaloneDiscard(mode);
            }
        }
        else if (transition == DiscardContactTransition.Completed)
        {
            AddLog("[DISCARD] Cảm biến đã nhả sau một lần đưa hàng qua - xác nhận thùng NG 1/1 hoàn tất.");
            InvokeUi(() =>
            {
                if (_waitForFaultProductRemoval)
                {
                    State = "CHỜ XÁC NHẬN THÙNG LỖI";
                    TryCompleteFaultProductRemoval();
                    if (closed)
                        ShowDiscardContacts(model.DiscardContactIo);
                }
                else if (Interlocked.Exchange(ref _discardStandaloneLocked, 0) != 0)
                {
                    UnlockProductionAfterStandaloneDiscard(mode, closed, model.DiscardContactIo);
                }
            });
        }

        return Volatile.Read(ref _discardStandaloneLocked) != 0;
    }

    private void LockProductionForStandaloneDiscard(RuntimeMode mode)
    {
        if (Interlocked.Exchange(ref _discardStandaloneLocked, 1) != 0)
            return;

        CancelCycleOperations();
        _cycleActive = false;
        _waitForProductRelease = false;
        SetProductionPhase(ProductionPhase.WaitingProductRemoval);
        SetProductRemovalPending(true);
        _engine.SetFrameProcessingEnabled(false);
        ResetEngineWithoutChangedReentry();
        InvokeUi(() =>
        {
            State = "THÙNG LỖI ĐÃ KHÓA - CHỜ NHẢ CẢM BIẾN";
            RefreshFaults();
        });
        AddLog($"[DISCARD] Khóa Production độc lập khi đang ở chế độ {mode}.");
    }

    private void UnlockProductionAfterStandaloneDiscard(
        RuntimeMode mode,
        bool contactClosed,
        IReadOnlyList<int> displayIo)
    {
        SetProductRemovalPending(false);
        _discardInterlock.Arm(contactClosed);

        if (mode == RuntimeMode.Production)
        {
            BeginCycleOperations();
            ResetFullCycleAfterProductRemoved();
            _engine.SetFrameProcessingEnabled(!IsIoMappingMode);
            State = MasterApproved ? "CHỜ LẮP SẢN PHẨM" : "KIỂM TRA MASTER PASS";
            if (contactClosed)
                ShowDiscardContacts(displayIo);
        }
        else
        {
            _cycleActive = false;
            SetProductionPhase(ProductionPhase.WaitingProduct);
            _engine.SetFrameProcessingEnabled(false);
            State = ReadyStateForCurrentModel();
        }

        AddLog("[DISCARD] Đã mở khóa Production sau một lần đưa hàng qua cảm biến (tác động rồi nhả).");
    }

    private void PlayProductStartSoundOnce(
        long generation,
        bool frameClassifiedAsProbe)
    {
        if (frameClassifiedAsProbe ||
            !_cycleActive ||
            _waitForProductRelease ||
            _waitForFaultProductRemoval ||
            CurrentProductionPhase != ProductionPhase.Continuity ||
            !IsProductionFaultContext(generation) ||
            !_engine.GetProductionElectricalSnapshot().ProductEvidence ||
            Interlocked.CompareExchange(ref _productStartSoundPlayed, 1, 0) != 0)
        {
            return;
        }

        _sound.PlayProductStart();
    }

    private void ProcessIoMappingFrame(
        ScanFrame frame,
        long generation,
        IReadOnlyList<int> detectedProbeIos)
    {
        if (!frame.Complete || frame.UnknownBytes != 0 || !frame.TerminatorKnown)
            return;

        bool hadTrackedProbe = SnapshotInlineProbeContacts().Length > 0;
        if (detectedProbeIos.Count > 0)
        {
            int[] activeProbeIos = detectedProbeIos
                .Where(_board.Capacity.ContainsGlobalIo)
                .Distinct()
                .OrderBy(io => io)
                .ToArray();
            if (activeProbeIos.Length == 0)
                return;

            bool changed = !SnapshotInlineProbeContacts().SequenceEqual(activeProbeIos);
            lock (_inlineProbeGate)
                _inlineProbeContactIos = activeProbeIos;
            Volatile.Write(ref _inlineProbeContactIo, activeProbeIos[0]);
            Interlocked.Exchange(ref _inlineProbeLastSeenUtcTicks, DateTime.UtcNow.Ticks);
            _sound.SetTestPointContactSound(true);
            SetProbePresentationState(ProbePresentationState.Touch, activeProbeIos, frame.Sequence);
            if (!changed)
                return;
            long probeRevision = Interlocked.Increment(ref _inlineProbeUiRevision);
            FaultRow[] probeRows = BuildProbeDisplayRows(activeProbeIos).ToArray();
            InvokeUi(() =>
            {
                if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                    !IsIoMappingMode ||
                    probeRevision != Volatile.Read(ref _inlineProbeUiRevision))
                {
                    return;
                }

                ProbeContacts.Clear();
                foreach (FaultRow row in probeRows)
                    ProbeContacts.Add(row);
                SetProductionPresentationMode(
                    ProductionPresentationMode.Probe,
                    frame.Sequence,
                    "LIVE_TOPOLOGY_PROBE_TOUCH");
                SynchronizeFaultRows(probeRows);
                UpdateProbeCardActivity(activeProbeIos);
                Raise(nameof(HasInlineProbeContacts));
                RaiseTestStatistics();
                LogUiSnapshot(frame.Sequence, frame.ScanGeneration, probeRows.Length, "live-probe");
            });
            return;
        }

        if (hadTrackedProbe)
        {
            ClearInlineProbeContactsState();
            SetProbePresentationState(ProbePresentationState.Released, [], frame.Sequence);
            long releaseRevision = Interlocked.Increment(ref _inlineProbeUiRevision);
            bool physicalTopologyNow =
                ProbeContactClassifier.HasUnexpectedDirectConnectionEvidence(frame, _model);
            if (!physicalTopologyNow)
            {
                LiveTopologySnapshot restore = _lastLiveTopologySnapshot;
                _sound.SetTestPointContactSound(restore.Pairs.Count > 0);
                InvokeUi(() =>
                {
                    if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                        !IsIoMappingMode ||
                        releaseRevision != Volatile.Read(ref _inlineProbeUiRevision))
                    {
                        return;
                    }

                    ProbeContacts.Clear();
                    SetLiveTopologyProductState(restore, "PROBE_RELEASE_RESTORE");
                    SynchronizeFaultRows(restore.Rows);
                    UpdateProbeCardActivity(Array.Empty<int>());
                    Raise(nameof(HasInlineProbeContacts));
                    RaiseTestStatistics();
                    LogUiSnapshot(frame.Sequence, frame.ScanGeneration, restore.Rows.Count, "live-restore");
                });
                return;
            }

            // Nếu frame release đồng thời đã có cạnh điện thật, không restore
            // snapshot cũ rồi bỏ frame. Fall through để LiveTopology hiển thị
            // cặp CHẬP MẠCH ngay trong chính snapshot hiện tại.
        }

        SetProbePresentationState(ProbePresentationState.Inactive, [], frame.Sequence);
        LiveTopologySnapshot topology = LiveTopologyPresenter.Build(frame, _board.Capacity);
        LiveTopologySnapshot previousTopology = _lastLiveTopologySnapshot;
        bool sameGeneration = previousTopology.ScanGeneration == 0 ||
                              topology.ScanGeneration == 0 ||
                              previousTopology.ScanGeneration == topology.ScanGeneration;
        if (sameGeneration &&
            previousTopology.FrameSequence > 0 &&
            topology.FrameSequence > 0 &&
            topology.FrameSequence <= previousTopology.FrameSequence)
        {
            AsyncFileLogService.Current.Performance(
                $"UI_SNAPSHOT_REJECT mode=LiveTopology seq={topology.FrameSequence} " +
                $"rendered_seq={previousTopology.FrameSequence} generation={topology.ScanGeneration}");
            return;
        }
        if (topology.Pairs.Count > 0) LatchElectricalFaultAlarm();
        _sound.SetTestPointContactSound(topology.Pairs.Count > 0);
        if (string.Equals(topology.Signature, _lastIoMappingSignature, StringComparison.Ordinal))
            return;

        HashSet<LiveTopologyPair> previousPairs = previousTopology.Pairs.ToHashSet();
        HashSet<LiveTopologyPair> currentPairs = topology.Pairs.ToHashSet();
        int addedPairs = currentPairs.Count(pair => !previousPairs.Contains(pair));
        int removedPairs = previousPairs.Count(pair => !currentPairs.Contains(pair));
        _lastLiveTopologySnapshot = topology;
        _lastIoMappingSignature = topology.Signature;
        long mappingRevision = Interlocked.Increment(ref _ioMappingUiRevision);
        InvokeUi(() =>
        {
            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                !IsIoMappingMode ||
                mappingRevision != Volatile.Read(ref _ioMappingUiRevision))
            {
                return;
            }

            ProbeContacts.Clear();
            SetLiveTopologyProductState(topology, "LIVE_CONNECTIVITY");
            SynchronizeFaultRows(topology.Rows);
            RaiseTestStatistics();
            LogUiSnapshot(
                topology.FrameSequence,
                topology.ScanGeneration,
                topology.Rows.Count,
                "live-topology");
        });

        string components = string.Join(';', topology.Components.Select(component =>
            $"[{string.Join(',', component.Select(io => $"IO{io}"))}]"));
        AsyncFileLogService.Current.Performance(
            $"LIVE_TOPOLOGY seq={frame.Sequence} pairs={topology.Pairs.Count} " +
            $"components={components} stable=1 added={addedPairs} removed={removedPairs}");
    }

    private void SetLiveTopologyProductState(LiveTopologySnapshot topology, string reason)
    {
        _displayedLiveTopologyPairCount = topology.Pairs.Count;
        bool present = topology.Pairs.Count > 0;
        SetProductionRuntimeState(
            present
                ? ProductionRuntimeState.TestingRealtime
                : ProductionRuntimeState.WaitingForProduct,
            topology.FrameSequence,
            reason);
        SetProductionPresentationMode(
            present ? ProductionPresentationMode.LiveTopology : ProductionPresentationMode.Waiting,
            topology.FrameSequence,
            reason);
        State = present ? "ĐANG KIỂM TRA..." : "LẮP SẢN PHẨM";
    }

    private bool HandleStartupIoInterlock(ScanFrame frame, long generation)
    {
        if (!_requireStartupIoClear || Volatile.Read(ref _startupIoInterlockState) == 2)
            return true;

        if (!frame.Complete || frame.UnknownBytes > 0 ||
            Volatile.Read(ref _startupIoInterlockState) == 1)
        {
            return false;
        }

        IReadOnlyList<StartupIoContactPair> pairs = StartupIoInterlock.FindConnectedPairs(
            frame,
            _model,
            _board.Capacity);
        UpdateMainRemovalContacts(pairs, generation);
        if (pairs.Count > 0)
        {
            SetProductRemovalPending(true);
            string signature = string.Join('|', pairs.Select(pair => $"{pair.FirstIo}-{pair.SecondIo}"));
            if (!string.Equals(signature, _startupIoWarningSignature, StringComparison.Ordinal))
            {
                _startupIoWarningSignature = signature;
                AddLog(
                    "STARTUP IO INTERLOCK: chưa ARM vì đang có kết nối " +
                    string.Join(", ", pairs.Select(pair => $"IO{pair.FirstIo}<->IO{pair.SecondIo}")));
                InvokeUi(() => ShowStartupIoWarning(generation, pairs));
            }

            return false;
        }

        if (Interlocked.CompareExchange(ref _startupIoInterlockState, 1, 0) != 0)
            return false;

        _startupIoWarningSignature = string.Empty;
        InvokeUi(() => CompleteStartupIoInterlock(generation));
        return false;
    }

    private void ShowStartupIoWarning(
        long generation,
        IReadOnlyList<StartupIoContactPair> pairs)
    {
        if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
            Volatile.Read(ref _startupIoInterlockState) != 0)
        {
            return;
        }

        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingProduct);
        SelectedOperationTabIndex = 0;
        var rows = new List<FaultRow>(pairs.Count);
        foreach (StartupIoContactPair pair in pairs)
        {
            PinRecord? first = FindPinByIo(pair.FirstIo);

            rows.Add(new FaultRow
            {
                Kind = FaultKind.Info,
                ProductFaultType = ProductFaultType.None,
                FaultType = "CHỜ THÁO SẢN PHẨM",
                Io = pair.FirstIo,
                ActualSourceIo = pair.FirstIo,
                ActualTargetIo = pair.SecondIo,
                RelatedIos = [pair.FirstIo, pair.SecondIo],
                Connector = first?.Connector ?? string.Empty,
                Pin = first?.PinNumber ?? string.Empty,
                WireName = first?.WireName ?? string.Empty,
                Section = first?.Section ?? string.Empty,
                Color = first?.Color ?? string.Empty,
                Status = "SẢN PHẨM VẪN ĐANG LẮP — THÁO SẢN PHẨM"
            });
        }

        SynchronizeFaultRows(rows);

        State = "THÁO SẢN PHẨM";
    }

    private void CompleteStartupIoInterlock(long generation)
    {
        if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
            Volatile.Read(ref _startupIoInterlockState) != 1)
        {
            return;
        }

        Interlocked.Exchange(ref _startupIoInterlockState, 2);
        SetProductRemovalPending(false);
        bool returnedToMain =
            Interlocked.Exchange(ref _removalMonitoringFromMain, 0) != 0;

        RefreshFaults();
        if (returnedToMain)
        {
            _cycleActive = false;
            SetProductionPhase(ProductionPhase.WaitingProduct);
            SwitchRuntimeMode(RuntimeMode.Background);
            _engine.SetFrameProcessingEnabled(false);
            State = ReadyStateForCurrentModel();
            AddLog("STARTUP IO INTERLOCK: đã tháo hết sản phẩm; mở khóa màn hình chính.");
            return;
        }

        if (MasterApproved)
        {
            _cycleActive = true;
            SetProductionPhase(ProductionPhase.Continuity);
            State = "CHỜ LẮP SẢN PHẨM";
            AddLog("STARTUP IO INTERLOCK: frame sạch, Production đã được ARM.");
        }
        else
        {
            State = "KIỂM TRA MASTER PASS";
            AddLog("STARTUP IO INTERLOCK: frame sạch, bắt đầu chuỗi MASTER.");
            _ = ObserveDetachedTaskAsync(StartAutomaticMasterSequenceAsync(), "StartAutomaticMasterSequenceAsync");
        }

    }

    private void HandleBackgroundProductRemovalInterlock(ScanFrame frame, long generation)
    {
        if (!IsRuntimeContext(RuntimeMode.Background, generation) ||
            !frame.Complete ||
            frame.UnknownBytes > 0)
        {
            return;
        }

        IReadOnlyList<StartupIoContactPair> pairs = StartupIoInterlock.FindConnectedPairs(
            frame,
            _model,
            _board.Capacity);
        UpdateMainRemovalContacts(pairs, generation);

        // Khi người vận hành rời màn hình kiểm tra trong lúc đang chờ tháo,
        // luồng Background vẫn phải tiêu thụ frame để xác nhận ProductRemoved.
        // Không đưa frame này vào chu trình PASS/FAIL và không cần bấm START.
        if (Volatile.Read(ref _removalMonitoringFromMain) != 0 &&
            (_waitForProductRelease || _waitForFaultProductRemoval))
        {
            _engine.SetFrameProcessingEnabled(true);
            bool removalChanged = _engine.ProcessFrame(frame, false);
            if (!_engine.IsConfirmedProductRemoved)
            {
                if (removalChanged)
                {
                    TestEnginePresentationSnapshot removalSnapshot =
                        _engine.CapturePresentationSnapshot(removal: true);
                    InvokeUi(() => UpdateBackgroundRemovalPresentation(
                        generation,
                        removalSnapshot));
                }
                return;
            }

            InvokeUi(() => CompleteBackgroundProductRemoval(generation));
            return;
        }

        if (pairs.Count > 0)
        {
            Interlocked.Exchange(ref _startupIoInterlockState, 0);
            SetProductRemovalPending(true);

            string signature = string.Join('|', pairs.Select(pair => $"{pair.FirstIo}-{pair.SecondIo}"));
            if (!string.Equals(signature, _startupIoWarningSignature, StringComparison.Ordinal))
            {
                _startupIoWarningSignature = signature;
                AddLog(
                    "MAIN IO INTERLOCK: khóa chọn mã và START vì đang có kết nối " +
                    string.Join(", ", pairs.Select(pair => $"IO{pair.FirstIo}<->IO{pair.SecondIo}")));
            }

            InvokeUi(() =>
            {
                if (IsRuntimeContext(RuntimeMode.Background, generation) && IsProductRemovalPending)
                    State = "THÁO SẢN PHẨM";
            });
            return;
        }

        bool wasBlocked = IsProductRemovalPending ||
                          Volatile.Read(ref _startupIoInterlockState) != 2;
        Interlocked.Exchange(ref _startupIoInterlockState, 2);
        _startupIoWarningSignature = string.Empty;
        SetProductRemovalPending(false);

        if (wasBlocked)
        {
            InvokeUi(() =>
            {
                if (IsRuntimeContext(RuntimeMode.Background, generation) && !IsProductRemovalPending)
                    State = ReadyStateForCurrentModel();
            });
            AddLog("MAIN IO INTERLOCK: frame sạch, đã mở khóa chọn mã và START.");
        }
    }

    private void CompleteBackgroundProductRemoval(long generation)
    {
        if (!IsRuntimeContext(RuntimeMode.Background, generation) ||
            !_engine.IsConfirmedProductRemoved)
        {
            return;
        }

        if (_waitForFaultProductRemoval)
        {
            if (!_engine.IsFaultConnectionReleased)
                return;
            if (Interlocked.Exchange(ref _faultProductRemoved, 1) == 0)
                MarkProductRemoved();
            TryCompleteFaultProductRemoval();
            return;
        }

        if (!_waitForProductRelease)
            return;

        MarkProductRemoved();
        _waitForProductRelease = false;
        SetProductRemovalPending(false);
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        _waterProofEquipmentErrorAwaitingRemoval = false;
        ResetFullCycleAfterProductRemoved();
        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingProduct);
        _engine.SetFrameProcessingEnabled(false);
        State = ReadyStateForCurrentModel();
        AddLog("Đã tháo sản phẩm tại màn hình chính; xóa khóa ProductRemoved và trở về LẮP SẢN PHẨM.");
    }

    private void UpdateBackgroundRemovalPresentation(
        long generation,
        TestEnginePresentationSnapshot removalSnapshot)
    {
        if (!IsRuntimeContext(RuntimeMode.Background, generation) ||
            Volatile.Read(ref _removalMonitoringFromMain) == 0 ||
            (!_waitForProductRelease && !_waitForFaultProductRemoval) ||
            removalSnapshot.Removal is false)
        {
            return;
        }

        SelectedOperationTabIndex = 0;
        RefreshFaultsFromSnapshot(removalSnapshot);
        State = "THÁO SẢN PHẨM";
    }

    private void LogContinuousScanMetricsIfDue()
    {
        if (!_diagnostics.TryBeginScanMetrics())
            return;

        long received = Interlocked.Read(ref _productionFramesReceived);
        long processed = Interlocked.Read(ref _productionFramesProcessed);
        long dropped = Interlocked.Read(ref _productionFramesDropped);
        long probeRouted = Interlocked.Read(ref _productionFramesRoutedToProbe);
        long engineProcessed = _engine.FramesProcessed;
        long uiScheduled = Interlocked.Read(ref _engineUiUpdatesScheduled);
        long uiRendered = Interlocked.Read(ref _engineUiUpdatesRendered);
        long uiRequests = Interlocked.Read(ref _uiRequestCount);
        long dispatcherEnqueued = Interlocked.Read(ref _uiDispatcherEnqueueCount);
        long pipelineRendered = Interlocked.Read(ref _uiRenderedCount);

        _diagnostics.LogScanMetrics(new TestViewScanMetrics(
            received, processed, dropped, probeRouted, engineProcessed,
            uiScheduled, uiRendered, uiRequests, dispatcherEnqueued, pipelineRendered,
            _board.IsScanning, CurrentRuntimeMode.ToString(),
            Interlocked.Read(ref _boardFrameQueueDepth),
            Interlocked.Read(ref _boardFrameQueueHighWatermark)));
    }

    private void LogPassGateAfterProductionFrame(ScanFrame frame, double processMs)
    {
        // GetPassGateDiagnostics dựng snapshot của toàn bộ network. Không làm
        // việc đó trên mỗi thay đổi IO khi system log đang tắt; nhánh này chỉ
        // phục vụ chẩn đoán, không tham gia PASS/FAIL hay điều khiển relay.
        if (!AsyncFileLogService.Current.FileLoggingEnabled ||
            !frame.Complete ||
            frame.UnknownBytes > 0)
            return;

        PassGateDiagnostics gate = _engine.GetPassGateDiagnostics();
        LogProductEvidence(frame);
        LogPassLatencyMarkers(frame, gate, processMs);

        if (gate.ContinuityPassed &&
            _cycleActive &&
            MasterApproved &&
            Volatile.Read(ref _postContinuityStarted) == 0)
        {
            return;
        }

        string reason = ResolvePassGateReason(gate);
        // Sequence thay đổi ở mọi frame nên không được dùng làm chữ ký trạng thái.
        // Nếu có sequence ở đây, cùng một trạng thái logic vẫn ghi PASS_GATE liên
        // tục theo tốc độ scan và tạo I/O đĩa không cần thiết trên máy cấu hình yếu.
        string signature =
            $"{gate.ExpectedNetCount}|{gate.PassedNetCount}|" +
            $"{gate.WrongCandidateCount}|{gate.WrongConfirmedCount}|" +
            $"{gate.ShortCandidateCount}|{gate.ShortConfirmedCount}|" +
            $"{gate.HasProductActivity}|{MasterApproved}|{_cycleActive}|" +
            $"{Volatile.Read(ref _postContinuityStarted)}|{reason}";

        if (!string.Equals(signature, _lastPassGateSignature, StringComparison.Ordinal))
        {
            _lastPassGateSignature = signature;
            AsyncFileLogService.Current.Performance(
                $"PASS_GATE seq={frame.Sequence} cycle={_activeCycleId} scanMode={frame.Mode} " +
                $"frameComplete={frame.Complete} expected={gate.ExpectedNetCount} passed={gate.PassedNetCount} " +
                $"remaining={gate.RemainingNetworks.Count} wrongCandidates={gate.WrongCandidateCount} " +
                $"wrongConfirmed={gate.WrongConfirmedCount} shortCandidates={gate.ShortCandidateCount} " +
                $"shortConfirmed={gate.ShortConfirmedCount} hasWiringFault={gate.HasWiringFault} " +
                $"continuityPassed={gate.ContinuityPassed} productDetected={gate.HasProductActivity} " +
                $"sourceCoverage={gate.HasExpectedSourceCoverage} productStable={gate.ProductStable} " +
                $"readyToEvaluate={_engine.ReadyToEvaluateProductFaults} " +
                $"masterApproved={MasterApproved} cycleActive={_cycleActive} probeActive={Volatile.Read(ref _probeSessionActive) != 0} " +
                $"postContinuityStarted={Volatile.Read(ref _postContinuityStarted)} process_ms={processMs:0.###} reason={reason}");
        }

        if (gate.RemainingNetworks.Count > 0)
        {
            string remaining = string.Join(" | ", gate.RemainingNetworks.Select(item => item.Display));
            string remainingSignature = remaining;
            if (!string.Equals(remainingSignature, _lastPassRemainingSignature, StringComparison.Ordinal))
            {
                _lastPassRemainingSignature = remainingSignature;
                AsyncFileLogService.Current.Performance(
                    $"PASS_REMAINING seq={frame.Sequence} count={gate.RemainingNetworks.Count} nets={remaining}");
            }
        }
    }

    private void LogFaultGate(long generation)
    {
        // Tránh dựng PassGateDiagnostics lần thứ hai trên UI thread khi không
        // có nơi nhận log. Logic bắt lỗi đã hoàn tất trước khi vào hàm này.
        if (!AsyncFileLogService.Current.FileLoggingEnabled)
            return;

        PassGateDiagnostics gate = _engine.GetPassGateDiagnostics();
        ProductionPhase phase = CurrentProductionPhase;
        string signature =
            $"{generation}|{_cycleActive}|{phase}|{Volatile.Read(ref _waterProofRunning)}|" +
            $"{Volatile.Read(ref _postContinuityStarted)}|{_engine.ReadyToEvaluateProductFaults}|" +
            $"{_engine.LastFrameValid}|{_engine.HasWiringFault}|{gate.WrongConfirmedCount}|" +
            $"{gate.ShortConfirmedCount}";

        if (string.Equals(signature, _lastFaultGateSignature, StringComparison.Ordinal))
            return;

        _lastFaultGateSignature = signature;
        AsyncFileLogService.Current.Performance(
            "[FAULT-GATE] " +
            $"cycleActive={_cycleActive} phase={phase} waterProofRunning={Volatile.Read(ref _waterProofRunning)} " +
            $"postContinuityStarted={Volatile.Read(ref _postContinuityStarted)} " +
            $"readyToEvaluate={_engine.ReadyToEvaluateProductFaults} lastFrameValid={_engine.LastFrameValid} " +
            $"hasWiringFault={_engine.HasWiringFault} wrongConfirmed={gate.WrongConfirmedCount} " +
            $"shortConfirmed={gate.ShortConfirmedCount}");
    }

    private void AddFaultGateSuppressedLog(ProductionPhase phase)
    {
        if (!AsyncFileLogService.Current.FileLoggingEnabled)
            return;

        if (_cycleActive &&
            phase == ProductionPhase.Continuity &&
            _engine.ReadyToEvaluateProductFaults &&
            _engine.LastFrameValid)
        {
            return;
        }

        string reason = ResolveFaultGateSuppressReason(phase);
        string signature =
            $"{reason}|{_cycleActive}|{phase}|{Volatile.Read(ref _waterProofRunning)}|" +
            $"{Volatile.Read(ref _postContinuityStarted)}|{_engine.ReadyToEvaluateProductFaults}|" +
            $"{_engine.LastFrameValid}|{_engine.HasWiringFault}";

        if (string.Equals(signature, _lastFaultGateSuppressedSignature, StringComparison.Ordinal))
            return;

        _lastFaultGateSuppressedSignature = signature;
        AsyncFileLogService.Current.Performance(
            "[FAULT-GATE] SUPPRESSED " +
            $"reason={reason} cycleActive={_cycleActive} phase={phase} " +
            $"waterProofRunning={Volatile.Read(ref _waterProofRunning)} " +
            $"postContinuityStarted={Volatile.Read(ref _postContinuityStarted)} " +
            $"readyToEvaluate={_engine.ReadyToEvaluateProductFaults} lastFrameValid={_engine.LastFrameValid} " +
            $"hasWiringFault={_engine.HasWiringFault}");
    }

    private string ResolveFaultGateSuppressReason(ProductionPhase phase)
    {
        if (!_cycleActive)
            return "CYCLE_INACTIVE";
        if (phase != ProductionPhase.Continuity)
            return $"PHASE_{phase}";
        if (!_engine.ReadyToEvaluateProductFaults)
            return "NOT_READY_TO_EVALUATE";
        if (!_engine.LastFrameValid)
            return "LAST_FRAME_INVALID";
        return "HANDLER_ALREADY_RUNNING_OR_GUARD";
    }

    private void LogProductEvidence(ScanFrame frame)
    {
        ProductEvidenceSnapshot evidence = _engine.GetProductEvidenceSnapshot();
        _diagnostics.WriteProductEvidenceLog(frame, evidence);
    }

    private void LogProbeProductEvidence(ScanFrame frame)
    {
        if (!AsyncFileLogService.Current.FileLoggingEnabled)
            return;

        ProductEvidenceSnapshot current = _engine.GetProductEvidenceSnapshot();
        ProductEvidenceSnapshot probe = current with
        {
            FrameSequence = frame.Sequence,
            ScanGeneration = frame.ScanGeneration,
            RawActiveIoCount = frame.ActiveIo.Count,
            ProbeEvidence = true,
            Reason = current.ValidProductEvidence
                ? "PROBE_WITH_EXISTING_PRODUCT"
                : "PROBE_ONLY"
        };
        _diagnostics.WriteProductEvidenceLog(frame, probe);
    }

    private void LogPassLatencyMarkers(ScanFrame frame, PassGateDiagnostics gate, double processMs)
    {
        if (gate.ExpectedNetCount == 2 &&
            gate.PassedNetCount == 2 &&
            Interlocked.CompareExchange(ref _secondRequiredNetSeenLogged, 1, 0) == 0)
        {
            AsyncFileLogService.Current.Performance(
                $"PASS_LATENCY T_SECOND_REQUIRED_NET_SEEN seq={frame.Sequence} process_ms={processMs:0.###}");
        }

        if (gate.ContinuityPassed &&
            Interlocked.CompareExchange(ref _continuityPassedLogged, 1, 0) == 0)
        {
            AsyncFileLogService.Current.Performance(
                $"PASS_LATENCY T_CONTINUITY_PASSED seq={frame.Sequence} process_ms={processMs:0.###} expected={gate.ExpectedNetCount} passed={gate.PassedNetCount}");
        }
    }

    private string ResolvePassGateReason(PassGateDiagnostics gate)
    {
        if (!_cycleActive)
            return "CYCLE_INACTIVE";
        if (!MasterApproved)
            return "MASTER_LOCKED";
        if (Volatile.Read(ref _probeSessionActive) != 0 || IsProbeRelayInterlockActive())
            return "PROBE_INTERLOCK";
        if (gate.WrongConfirmedCount > 0)
            return "WRONG_CONFIRMED";
        if (gate.ShortConfirmedCount > 0)
            return "SHORT_CONFIRMED";
        if (gate.WrongCandidateCount > 0)
            return "WRONG_CANDIDATE";
        if (gate.ShortCandidateCount > 0)
            return "SHORT_CANDIDATE";
        if (gate.ExpectedNetCount <= 0)
            return "NO_EXPECTED_NET";
        if (gate.PassedNetCount != gate.ExpectedNetCount)
            return "MISSING_REQUIRED_NET";
        if (!gate.HasProductActivity)
            return "NO_PRODUCT_ACTIVITY";
        if (Volatile.Read(ref _postContinuityStarted) != 0)
            return "POST_CONTINUITY_ALREADY_STARTED";
        return "UNKNOWN";
    }

    private bool TryDetectInlineProbeContacts(ScanFrame frame, out int[] ios)
    {
        ios = Array.Empty<int>();
        if (frame.Mode != BoardScanMode.Production)
        {
            return false;
        }

        // Cạnh điện low-fan-in ngoài topology là bằng chứng vật lý authoritative.
        // Nó phải thắng preview Probe để IO9<->IO10 (hoặc bất kỳ cặp ngoài model)
        // vẫn đi vào TestEngine/LiveTopology và báo CHẬP MẠCH. Consume preview cùng
        // frame để candidate cũ không rò sang snapshot kế tiếp.
        int[] previewIos = TakeProbePreviewForFrame(frame);
        int changingFanInIo = _changingFanInProbeTracker.Observe(
            frame,
            _model,
            _board.Capacity);
        if (changingFanInIo > 0)
        {
            ios = [changingFanInIo];
            Interlocked.Exchange(ref _inlineProbeLastSeenUtcTicks, DateTime.UtcNow.Ticks);
            return true;
        }

        if (ProbeContactClassifier.HasUnexpectedDirectConnectionEvidence(frame, _model) &&
            (previewIos.Length == 0 ||
             ProbeContactClassifier.HasAuthoritativeDirectConnectionBeyondProbe(
                 frame,
                 _model,
                 previewIos)))
        {
            return false;
        }

        IReadOnlyList<int> classifiedIos = ProbeContactClassifier
            .DetectMany(
                frame,
                _model,
                maxContacts: _probeStateTracker.MaxContacts,
                boardCapacity: _board.Capacity)
            .Select(detection => detection.Io)
            .ToArray();
        int[] observedIos = previewIos
            .Concat(classifiedIos)
            .Where(_board.Capacity.ContainsGlobalIo)
            .Distinct()
            .OrderBy(value => value)
            .ToArray();

        if (observedIos.Length > 0)
        {
            ios = observedIos
                .Where(value => value > 0)
                .Distinct()
                .OrderBy(value => value)
                .ToArray();

            if (ios.Length > 0)
            {
                Interlocked.Exchange(ref _inlineProbeLastSeenUtcTicks, DateTime.UtcNow.Ticks);
                return true;
            }
        }

        // V12.9.2: không giữ contact cũ bằng TTL/quarantine. Frame hiện tại
        // không còn chữ ký Probe thì RELEASE được áp dụng ngay ở OnBoardFrameReceived.
        // Production có thể giữ stable-frame riêng trong TestEngine, nhưng Probe UI
        // không được chờ RequiredStableFrames hoặc timer 500-2000 ms.
        return false;
    }

    private int[] TakeProbePreviewForFrame(ScanFrame frame)
    {
        lock (_probePreviewGate)
        {
            ProductionProbePreview? preview = _pendingProductionProbePreview;
            if (preview is null)
                return [];

            bool sameGeneration = preview.ScanGeneration == 0 ||
                                  frame.ScanGeneration == 0 ||
                                  preview.ScanGeneration == frame.ScanGeneration;
            if (sameGeneration && preview.Sequence == frame.Sequence)
            {
                _pendingProductionProbePreview = null;
                return preview.ActiveIo.ToArray();
            }

            if (!sameGeneration || frame.Sequence >= preview.Sequence)
                _pendingProductionProbePreview = null;
            return [];
        }
    }

    private bool ProcessManualProbeFrame(ScanFrame frame, long generation)
    {
        bool hadTransientEvidence = _manualProbeSession.HasTransientContactEvidence;
        IReadOnlyList<ProbeContactClassifier.Detection> detections =
            ProbeContactClassifier.DetectMany(
                frame,
                _model,
                maxContacts: 4,
                boardCapacity: _board.Capacity);

        ManualProbeUpdate update = _manualProbeSession.Update(
            frame.Sequence,
            detections,
            _model,
            _board.Capacity);

        if (update.Transition == ManualProbeTransition.None)
        {
            return detections.Count > 0 ||
                   hadTransientEvidence ||
                   _manualProbeSession.HasTransientContactEvidence;
        }

        AsyncFileLogService.Current.Performance(
            $"MANUAL_PROBE transition={update.Transition} phase={update.Phase} " +
            $"tp=IO{update.ProbeIo} contact=IO{update.ContactIo} " +
            $"candidate=IO{update.CandidateIo} stable={update.StableFrames} seq={frame.Sequence}");

        if (update.Transition == ManualProbeTransition.PointerConfirmed)
        {
            AddLog($"TEST POINTER: đã khóa IO{update.ProbeIo}; bắt đầu CONNECTOR CHECK.");
            return true;
        }

        if (update.Transition is not (ManualProbeTransition.ConnectorChanged or
            ManualProbeTransition.ConnectorReleased))
        {
            return detections.Count > 0;
        }

        int contactIo = update.ContactIo;
        long probeRevision = Interlocked.Increment(ref _inlineProbeUiRevision);
        lock (_inlineProbeGate)
        {
            _inlineProbeContactIos = contactIo > 0 ? [contactIo] : Array.Empty<int>();
        }
        Volatile.Write(ref _inlineProbeContactIo, contactIo);
        _sound.SetTestPointContactSound(contactIo > 0);
        if (contactIo > 0)
            Interlocked.Exchange(ref _inlineProbeLastSeenUtcTicks, DateTime.UtcNow.Ticks);

        InvokeUi(() =>
        {
            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                !_manualProbeSession.IsActive ||
                probeRevision != Volatile.Read(ref _inlineProbeUiRevision))
            {
                return;
            }

            if (contactIo > 0)
                ShowInlineProbeContacts([contactIo]);
            else
                ClearInlineProbeDisplay();
        });

        return detections.Count > 0;
    }

    private void StartManualProbeSession(string reason)
    {
        ClearInlineProbeContactsState(clearLastSeen: true);
        InvokeUi(ClearInlineProbeDisplay);
        ManualProbeUpdate update = _manualProbeSession.Start();
        AsyncFileLogService.Current.Performance(
            $"MANUAL_PROBE transition={update.Transition} phase={update.Phase} reason={reason}");
    }

    private void ResetManualProbeSession(string reason)
    {
        ManualProbeUpdate update = _manualProbeSession.Reset();
        ClearInlineProbeContactsState(clearLastSeen: true);
        InvokeUi(ClearInlineProbeDisplay);
        if (update.Transition != ManualProbeTransition.None)
        {
            AsyncFileLogService.Current.Performance(
                $"MANUAL_PROBE transition={update.Transition} phase={update.Phase} reason={reason}");
        }
    }

    private int[] SnapshotInlineProbeContacts()
    {
        lock (_inlineProbeGate)
            return _inlineProbeContactIos.ToArray();
    }

    private bool UpdateInlineProbeContacts(IReadOnlyList<int> ios, bool authoritative = false)
    {
        BoardCapacity capacity = _board.Capacity;
        int[] normalized = ios
            .Where(value => capacity.ContainsGlobalIo(value))
            .Distinct()
            .OrderBy(value => value)
            .ToArray();

        bool changed = authoritative
            ? _probeStateTracker.UpdateAuthoritative(normalized)
            : _probeStateTracker.Update(normalized);
        int[] active = _probeStateTracker.ActiveIos.ToArray();
        lock (_inlineProbeGate)
        {
            _inlineProbeContactIos = active;
        }

        Volatile.Write(ref _inlineProbeContactIo, active.FirstOrDefault());
        if (active.Length > 0)
        {
            Interlocked.Exchange(ref _inlineProbeLastSeenUtcTicks, DateTime.UtcNow.Ticks);
            if (changed)
                _sound.SetTestPointContactSound(true);
        }
        else if (changed)
        {
            _sound.SetTestPointContactSound(false);
        }
        return changed;
    }

    private bool ClearInlineProbeContactsState(bool clearLastSeen = false)
    {
        bool changed = _probeStateTracker.Clear();
        _changingFanInProbeTracker.Reset();
        if (clearLastSeen)
            Interlocked.Increment(ref _inlineProbeUiRevision);
        _sound.SetTestPointContactSound(false);
        lock (_inlineProbeGate)
        {
            _inlineProbeContactIos = Array.Empty<int>();
        }

        Volatile.Write(ref _inlineProbeContactIo, 0);

        // RELEASE xóa UI ngay; lastSeen chỉ được giữ cho interlock relay 40 ms
        // chống rung rất ngắn. Reset timestamp hoàn toàn khi đổi phiên/chu kỳ.
        if (clearLastSeen)
            Interlocked.Exchange(ref _inlineProbeLastSeenUtcTicks, 0);

        return changed;
    }

    private void ApplyProbePresentationSnapshot(
        TestEnginePresentationSnapshot productSnapshot,
        IReadOnlyList<int> probeIos,
        bool released,
        long frameSequence)
    {
        IReadOnlyList<FaultRow> desiredRows;
        if (!released && probeIos.Count > 0)
        {
            desiredRows = BuildProbeDisplayRows(probeIos);
            ProbeContacts.Clear();
            foreach (FaultRow row in desiredRows)
                ProbeContacts.Add(row);
            SetProductionPresentationMode(
                ProductionPresentationMode.Probe,
                frameSequence,
                "PROBE_TOUCH");
        }
        else
        {
            _sound.SetTestPointContactSound(false);
            ProbeContacts.Clear();

            // Restore Product truth first. Probe is presentation-only and must not
            // manufacture ProductEvidence or repopulate model rows while waiting.
            ApplyAuthoritativeProductionState(productSnapshot.Electrical);

            bool waitingForProduct =
                CurrentProductionRuntimeState == ProductionRuntimeState.WaitingForProduct;
            bool presentationCycleStarted = CurrentProductionPhase == ProductionPhase.Continuity
                ? _engine.HasRealtimePresentationProductActivity
                : productSnapshot.Electrical.ProductEvidence;
            if (_presentationCycleStarted != presentationCycleStarted)
            {
                _presentationCycleStarted = presentationCycleStarted;
                RaiseCenterPresentation();
            }
            desiredRows = waitingForProduct && !presentationCycleStarted
                ? Array.Empty<FaultRow>()
                : productSnapshot.Rows;

            if (waitingForProduct &&
                CurrentProductionPhase == ProductionPhase.Continuity &&
                !presentationCycleStarted)
            {
                State = "LẮP SẢN PHẨM";
            }

            SetProductionPresentationMode(
                waitingForProduct && !presentationCycleStarted
                    ? ProductionPresentationMode.Waiting
                    : ProductionPresentationMode.Product,
                frameSequence,
                "PROBE_RELEASE_RESTORE");
        }

        // Faults is the collection bound by FaultGrid. Apply exactly one
        // reducer result so Probe and Product callbacks cannot overwrite each
        // other through separate Clear/Insert/restore operations.
        SynchronizeFaultRows(desiredRows);
        UpdateProbeCardActivity(probeIos);
        Raise(nameof(HasInlineProbeContacts));
        Raise(nameof(ProbeModeText));
        Raise(nameof(ProbeBarText));
        Raise(nameof(ProbeBarBackground));
        RaiseTestStatistics();
        LogUiSnapshot(
            productSnapshot.Electrical.FrameSequence,
            productSnapshot.Electrical.ScanGeneration,
            desiredRows.Count,
            "probe-reducer");
    }


    private bool IsProbeRelayInterlockActive()
    {
        // ALWAYS_PROBE_2026-09-05: interlock que dò luôn có hiệu lực.
        if (Volatile.Read(ref _probeSessionActive) != 0 ||
            Volatile.Read(ref _inlineProbeContactIo) != 0)
        {
            return true;
        }

        long lastTicks = Interlocked.Read(ref _inlineProbeLastSeenUtcTicks);
        if (lastTicks <= 0)
            return false;

        long elapsedTicks = Math.Max(0, DateTime.UtcNow.Ticks - lastTicks);
        return elapsedTicks < TimeSpan.FromMilliseconds(ProbeRelayReleaseDebounceMs).Ticks;
    }

    private async Task WaitForProbeRelayInterlockAsync(CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        int requestedMs = 0;
        if (!IsProbeRelayInterlockActive())
        {
            AsyncFileLogService.Current.Performance("PROBE_INTERLOCK_WAIT requested_ms=0 actual_ms=0");
            return;
        }

        bool logged = false;
        while (IsProbeRelayInterlockActive())
        {
            ct.ThrowIfCancellationRequested();
            if (!logged)
            {
                logged = true;
                AddLog("Khóa relay an toàn: chờ debounce RELEASE đầu dò rất ngắn trước khi cho phép chuỗi PASS.");
            }

            int delayMs = 5;
            long lastTicks = Interlocked.Read(ref _inlineProbeLastSeenUtcTicks);
            if (lastTicks > 0 && Volatile.Read(ref _inlineProbeContactIo) == 0)
            {
                double elapsedMs = Math.Max(0, TimeSpan.FromTicks(DateTime.UtcNow.Ticks - lastTicks).TotalMilliseconds);
                double remainingMs = ProbeRelayReleaseDebounceMs - elapsedMs;
                delayMs = (int)Math.Clamp(Math.Ceiling(remainingMs), 1, 10);
            }

            requestedMs += delayMs;
            await Task.Delay(delayMs, ct);
        }

        double actualMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        AsyncFileLogService.Current.Performance(
            $"PROBE_INTERLOCK_WAIT requested_ms={requestedMs} actual_ms={actualMs:0.###}");
    }

    private IReadOnlyList<FaultRow> BuildProbeDisplayRows(IEnumerable<int> ios)
    {
        return ios
            .Where(io => io > 0)
            .Distinct()
            .SelectMany(BuildProbeDisplayRows)
            .ToArray();
    }

    private IReadOnlyList<FaultRow> BuildProbeDisplayRows(int io)
    {
        ProductModel? model = _model;
        if (model is null)
            return BuildUnmappedProbeRow(io);

        // Htdrv hiển thị đúng row TP của chính I/O đang chạm, không bung các
        // endpoint còn lại cùng network. Giữ đủ duplicate mapping nếu một
        // Global IO được khai báo tại nhiều connector/pin trong THT.
        PinRecord[] pins = model.Pins
            .Where(pin => pin.IoNumber == io)
            .Distinct()
            .OrderBy(pin => pin.OriginalOrder > 0 ? pin.OriginalOrder : int.MaxValue)
            .ThenBy(pin => pin.Connector, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pin => pin.PinNumber, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (pins.Length == 0)
            return BuildUnmappedProbeRow(io);

        return pins
            .Select(pin => new FaultRow
            {
                Kind = FaultKind.Probe,
                FaultType = "TP",
                Io = pin.IoNumber,
                // Pin vẫn thuộc bảng Pin của THT nên giữ Connector/Pin. Khi
                // chưa đặt tên dây, đánh dấu IO vật lý ngay tại cột IO thay vì
                // đưa chuỗi IO sang cột Connector hoặc Tên dây.
                IoTextOverride = string.IsNullOrWhiteSpace(pin.WireName)
                    ? $"IO ({pin.IoNumber})"
                    : string.Empty,
                RelatedIos = [io],
                Connector = pin.Connector,
                Pin = pin.PinNumber,
                WireName = pin.WireName,
                Splice = pin.SpliceName,
                Section = pin.Section,
                Color = pin.Color,
                Status = $"TP - IO({pin.IoNumber})",
                DisplayOrder = pin.OriginalOrder > 0
                    ? pin.OriginalOrder
                    : pin.IoNumber
            })
            .ToArray();
    }

    private static IReadOnlyList<FaultRow> BuildUnmappedProbeRow(int io) =>
    [
        new FaultRow
        {
            Kind = FaultKind.Probe,
            FaultType = "TP",
            // Không có PinRecord trong THT: vẫn giữ IO vật lý do đầu dò phát
            // hiện để cột IO chỉ đúng vị trí đang chạm. Các cột metadata THT
            // tiếp tục để trống; không suy diễn Connector/Pin.
            Io = io,
            IoTextOverride = $"IO ({io})",
            RelatedIos = [io],
            Status = $"TP - IO({io})",
            DisplayOrder = io
        }
    ];

    private void ShowDiscardContacts(IReadOnlyList<int> ios)
    {
        FaultRow[] rows = ios
            .Where(io => io > 0)
            .Distinct()
            .Take(2)
            .Select(io => new FaultRow
            {
                Kind = FaultKind.Probe,
                Io = io,
                RelatedIos = [io],
                WireName = $"_Interlock IO({io})",
                DisplayOrder = io
            })
            .ToArray();

        ProbeContacts.Clear();
        foreach (FaultRow row in rows)
            ProbeContacts.Add(row);
        SynchronizeFaultRows(rows);
        UpdateProbeCardActivity(ios);
        Raise(nameof(HasInlineProbeContacts));
        Raise(nameof(ProbeModeText));
        Raise(nameof(ProbeBarText));
        Raise(nameof(ProbeBarBackground));
    }

    private void ShowInlineProbeContacts(IReadOnlyList<int> ios)
    {
        IReadOnlyList<FaultRow> rows = BuildProbeDisplayRows(ios);

        ProbeContacts.Clear();
        foreach (FaultRow row in rows)
            ProbeContacts.Add(row);
        // Probe Pin luôn hiển thị độc lập với latch sản phẩm. Nó không bật
        // production cycle và không đưa metadata dây vào fault presentation.
        SynchronizeInlineProbeFaultRows(rows);

        UpdateProbeCardActivity(ios);
        Raise(nameof(HasInlineProbeContacts));
        Raise(nameof(ProbeModeText));
        Raise(nameof(ProbeBarText));
        Raise(nameof(ProbeBarBackground));

        string display = string.Join(", ", ios.Select(io => $"IO({io})"));
        AddLog($"Đầu dò phát hiện {display}; hiển thị song song và bỏ qua logic chập của frame probe.");
    }

    private void ShowProductionProbePreview(IReadOnlyList<int> ios, long frameSequence)
    {
        IReadOnlyList<FaultRow> rows = BuildProbeDisplayRows(ios);
        ProbeContacts.Clear();
        foreach (FaultRow row in rows)
            ProbeContacts.Add(row);

        SetProductionPresentationMode(
            ProductionPresentationMode.Probe,
            frameSequence,
            "PROBE_PREVIEW");
        SynchronizeFaultRows(rows);
        UpdateProbeCardActivity(ios);
        Raise(nameof(HasInlineProbeContacts));
        Raise(nameof(ProbeModeText));
        Raise(nameof(ProbeBarText));
        Raise(nameof(ProbeBarBackground));
        RaiseTestStatistics();
    }

    private void ClearInlineProbeDisplay()
    {
        _sound.SetTestPointContactSound(false);
        if (ProbeContacts.Count > 0)
            ProbeContacts.Clear();
        SynchronizeFaultRows(Faults.Where(row => row.Kind != FaultKind.Probe).ToArray());

        UpdateProbeCardActivity(Array.Empty<int>());
        Raise(nameof(HasInlineProbeContacts));
        Raise(nameof(ProbeModeText));
        Raise(nameof(ProbeBarText));
        Raise(nameof(ProbeBarBackground));
    }

    private void SynchronizeInlineProbeFaultRows(IReadOnlyList<FaultRow> rows)
    {
        SynchronizeFaultRows(rows);
        RaiseTestStatistics();
    }

    private void RebuildActiveCards()
    {
        BoardCapacity capacity = _board.Capacity;
        int[] currentProbe = SnapshotInlineProbeContacts();

        Cards.Clear();
        for (int cardNumber = 1; cardNumber <= BoardCapacity.MaxExpansionCardCount; cardNumber++)
        {
            bool enabled = cardNumber >= capacity.StartCardNumber &&
                           cardNumber <= capacity.ScanCardCount;
            int logicalCardIndex = cardNumber - capacity.StartCardNumber;
            int firstIo = enabled
                ? (logicalCardIndex * BoardCapacity.IoPerExpansionCard) + 1
                : 0;
            int lastIo = enabled
                ? firstIo + BoardCapacity.IoPerExpansionCard - 1
                : 0;

            Cards.Add(new BoardCardState
            {
                CardNumber = cardNumber,
                ExpansionCardNumber = cardNumber,
                FirstGlobalIo = firstIo,
                LastGlobalIo = lastIo,
                IsEnabled = enabled,
                IsScanning = enabled && _board.IsScanning,
                HasProbeActivity = enabled &&
                    currentProbe.Any(io => io >= firstIo && io <= lastIo)
            });
        }

        Raise(nameof(BoardCapacity));
        Raise(nameof(BoardCapacityText));
        Raise(nameof(HomeScanRangeText));
    }

    private void UpdateProbeCardActivity(IReadOnlyList<int> ios)
    {
        foreach (BoardCardState card in Cards)
        {
            card.HasProbeActivity = card.IsEnabled && ios.Any(io =>
                io >= card.FirstGlobalIo && io <= card.LastGlobalIo);
        }
    }

    private void UpdateCardScanningState()
    {
        bool scanning = _board.IsScanning;
        foreach (BoardCardState card in Cards)
            card.IsScanning = card.IsEnabled && scanning;
    }

    public IReadOnlyList<FaultRow> GetProbeRows(int io) => BuildProbeDisplayRows(io);

    private async Task ConnectBoardAsync()
    {
        if (IsDeviceFault || _lifetimeCts.IsCancellationRequested)
            return;

        try
        {
            if (_board.IsConnected)
            {
                BoardConnectionMessage = string.Empty;
                HardwareStatus = "Bo: đã kết nối";
                State = ReadyStateForCurrentModel();
                Raise(nameof(IsBoardConnected));
                await EnsureContinuousProductionScanAsync();
                return;
            }

            State = "ĐANG KẾT NỐI BO";
            StartupPerformanceTrace.Mark("T4 D2XX open started");

            var info = await _board.ConnectAsync(_lifetimeToken);
            StartupPerformanceTrace.Mark("T5 D2XX open completed");
            StartupPerformanceTrace.Mark("T6 Handshake completed");

            if (_lifetimeCts.IsCancellationRequested)
                return;

            // MainWindow có thể đã chốt startup timeout trong lúc driver còn
            // mở handle. Không cho kết nối hoàn tất muộn hồi sinh phiên đã lỗi.
            if (IsDeviceFault || IsBoardStartupUnavailable)
            {
                await _board.DisconnectAsync();
                return;
            }

            BoardConnectionMessage = string.Empty;
            HardwareStatus =
                $"Bo: {info.Description} [{info.SerialNumber}] - ĐÃ KẾT NỐI";

            AddLog(
                $"Đã kết nối bo: {info.Description} [{info.SerialNumber}]");

            State = ReadyStateForCurrentModel();
            Raise(nameof(IsBoardConnected));

            // Kết nối thành công là START SCAN ngay. Không chờ mở TestView.
            await EnsureContinuousProductionScanAsync();
            StartupPerformanceTrace.Mark("T7 SCANNER_READY");
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Ứng dụng đang thoát; không cập nhật UI và không báo lỗi kết nối.
            return;
        }
        catch (Exception ex)
        {
            EnterBoardStartupUnavailable(ex, "BoardStartup");
        }
    }

    public void ReportBoardUnavailableForOperatorAction(string source)
    {
        const string message = TesterConnectionNotice.Message;
        if (!IsDeviceFault)
            State = TesterConnectionNotice.Message;
        BoardConnectionMessage = message;
        HardwareStatus = TesterConnectionNotice.Message;
        MasterStatus = TesterConnectionNotice.Message;
        AddLog($"Bỏ qua thao tác phần cứng [{source}]: chưa kết nối bo D2XX.");
        // An unavailable operator action is not a fatal hardware session error.
        // Keep device faults raised by the running scan/monitor on their safety path.
        if (Application.Current?.Dispatcher is not null)
            InvokeUi(() => LocalizedMessageBox.Show(TestViewLanguage,
                ResolveOperatorDialogOwner(), message, TesterConnectionNotice.Message,
                MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    public void ReportStartupBoardTimeout() =>
        EnterBoardStartupUnavailable(
            new TimeoutException("Khởi tạo bo vượt quá thời gian cho phép."),
            "BoardStartupTimeout");

    private async Task ConnectKeysightAsync()
    {
        // Giữ command để tương thích binding cũ, nhưng việc kết nối thực tế là tự động
        // và chỉ xảy ra khi model có bước đo điện trở sau continuity PASS.
        await EnsureKeysightConnectedAsync();
    }

    private async Task EnsureKeysightConnectedAsync()
    {
        if (_visa.IsConnected) return;

        State = "ĐANG CHUẨN BỊ ĐO ĐIỆN TRỞ";
        AddLog("[AUTO-R] Keysight connecting");
        string idn;
        try
        {
            idn = await Task.Run(() => _visa.ConnectAutomatic(_settings.Keysight.Resource));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RequestKeysightReconnect();
            throw new KeysightEquipmentException("Không kết nối được đồng hồ Keysight.", ex);
        }
        AddLog($"[AUTO-R] Keysight connected: {idn}");
        AddLog($"Đã tự kết nối Keysight: {idn}");
    }

    private void RequestKeysightReconnect()
    {
        // Headless simulations never open real VISA/COM devices.
        if (Application.Current is not null && !IsDeviceFault)
            _keysightReconnect.Request();
    }

    private void RequestLeakReconnect(WaterProofMachineSettings machine)
    {
        if (Application.Current is null || IsDeviceFault) return;
        Volatile.Write(ref _leakReconnectSettings, new WaterProofMachineSettings
        {
            PortName = machine.PortName, BaudRate = machine.BaudRate,
            ReadTimeoutMs = machine.ReadTimeoutMs, WriteTimeoutMs = machine.WriteTimeoutMs,
            AutoConnect = machine.AutoConnect
        });
        _leakReconnect.Request();
    }

    /// <summary>
    /// Chỉ dừng TestView khi snapshot Production đã xác nhận bàn test sạch.
    /// Nếu còn sản phẩm hoặc đang chờ ProductRemoved thì trả false và giữ nguyên
    /// TestView; khi được phép vẫn giữ scan nền cho lần mở tiếp theo.
    /// </summary>
    public async Task<bool> StopViewAsync()
    {
        if (HasProductOnTestTable)
            return false;

        // An already-started measurement owns the Leak COM until RESULT.
        // Leaving an empty table must not truncate that result/history either.
        while (!IsEquipmentErrorExit && Volatile.Read(ref _waterProofRunning) != 0)
        {
            await Task.Delay(20, _lifetimeToken);
            if (HasProductOnTestTable) return false;
        }

        if (IsEquipmentErrorTableConfirmedClear)
        {
            CancelCycleOperations();
            _cycleActive = false;
            _waitForProductRelease = false;
            _waitForFaultProductRemoval = false;
            Interlocked.Exchange(ref _passRemovalArmed, 0);
            SetProductRemovalPending(false);
            SwitchRuntimeMode(RuntimeMode.Background);
            _engine.SetFrameProcessingEnabled(false);
            CloseWaterProofWindow("RETURN_MAIN_EQUIPMENT_ERROR_TABLE_CLEAR");
            AddLog("Về trang chính: đã xác nhận bàn test sạch; giữ nguyên trạng thái lỗi thiết bị, không gửi lệnh bo.");
            return true;
        }

        await StopTestAsync();
        return !HasProductOnTestTable;
    }

    /// <summary>
    /// Shutdown cuối cùng của ứng dụng. Idempotent: chỉ chạy một lần.
    /// Dừng scan -> relay OFF -> reset -> disconnect FTDI -> đóng VISA ->
    /// bỏ toàn bộ event subscription.
    /// </summary>
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        await _deviceFaultPersistenceTask;
        SwitchRuntimeMode(RuntimeMode.ShuttingDown);
        _scanSupervisor.Suspend("Shutdown");
        Interlocked.Increment(ref _modelLoadGeneration);
        Interlocked.Increment(ref _statisticsLoadGeneration);

        // Stop accepting new transport callbacks before cancelling the frame
        // worker; otherwise a still-scanning board could fill a queue that no
        // consumer will drain while shutdown waits for persistence cleanup.
        _board.FrameReceived -= OnBoardFrameReceived;
        _board.ProductionProbePreviewReceived -= OnProductionProbePreviewReceived;
        _lifetimeCts.Cancel();
        CancelCycleOperations();
        await Task.WhenAll(_keysightReconnect.Completion, _leakReconnect.Completion);
        ResetManualProbeSession("shutdown");

        if (_hardwareMonitorTask is not null)
        {
            try { await _hardwareMonitorTask; } catch { }
        }

        try { await _boardFrameWorkerTask; } catch { }
        await _deferredResistanceRecoveryTask;
        await _leakFailureCommitTask;
        await _productionResultCommitTask;

        // Các commit đã nhận trước thời điểm shutdown phải hoàn tất trước khi
        // đóng store/service. Mỗi trường là task mới nhất của một hàng đợi có
        // semaphore tuần tự, nên chờ task cuối cũng chờ toàn bộ task trước đó.
        try { await _modelPersistenceTask; } catch { }
        try { await _probePersistenceTask; } catch { }
        try { await _removalPersistenceTask; } catch { }
        try { await _masterPersistenceTask; } catch { }
        try { await _statisticsLoadTask; } catch { }

        _cycleActive = false;
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        _productDetectedThisCycle = false;
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _probeSessionActive, 0);

        _sound.SetWiringFaultAlarm(false);
        _sound.StopAll(force: true);
        _engine.SetFrameProcessingEnabled(false);

        try
        {
            // DisconnectAsync V10.8 tự chạy đúng sequence cuối của Htdrv:
            // STOP -> RESET -> INIT1 -> INIT2 -> STOP -> FT_Close.
            // Không gửi cleanup trùng lặp từ ViewModel nữa.
            await _board.DisconnectAsync();
        }
        catch (Exception ex)
        {
            AddLog($"Cleanup board khi thoát chưa hoàn chỉnh: {ex.Message}");
        }

        try
        {
            await Task.Run(_visa.Dispose);
        }
        catch
        {
        }

        try
        {
            await _labelPrintService.DisposeAsync();
        }
        catch (Exception ex)
        {
            AddLog($"Cleanup máy in tem khi thoát chưa hoàn chỉnh: {ex.Message}");
        }

        ProductionPersistenceService? persistence;
        lock (_historyStoreGate)
            persistence = _productionPersistence;
        if (persistence is not null)
        {
            try
            {
                await persistence.DisposeAsync();
            }
            catch (Exception ex)
            {
                AddLog($"Không thể đóng phiên lưu dữ liệu production hoàn chỉnh: {ex.Message}");
            }
        }

        _engine.Changed -= OnEngineChanged;
        _engine.ResistanceChannelMeasurementStarted -= OnResistanceChannelMeasurementStarted;
        _board.Log -= OnBoardLog;
        _board.FrameReceived -= OnBoardFrameReceived;
        _board.ProductionProbePreviewReceived -= OnProductionProbePreviewReceived;
        _waterProof.Log -= OnWaterProofLog;
        CloseWaterProofWindow("CANCEL");
        WaterProofWindowOpenRequested = null;
        WaterProofWindowCloseRequested = null;
        _lifetimeCts.Dispose();
    }

    public async Task<LabelPrinterConnectionResult> ConnectLabelPrinterAsync(
        LabelSettings settings,
        CancellationToken ct = default)
    {
        string leakPort = _waterProof.ConnectedPort;
        LabelPrinterConnectionResult result = !string.IsNullOrWhiteSpace(leakPort) &&
            string.Equals(settings.PrinterCom?.Trim(), leakPort, StringComparison.OrdinalIgnoreCase)
            ? new LabelPrinterConnectionResult(false, "Cổng COM này đang được máy Leak sử dụng. Hãy chọn cổng riêng cho máy in.")
            : await _labelPrintService.ConnectAsync(settings, ct);
        ct.ThrowIfCancellationRequested();
        InvokeUi(() =>
        {
            if (ct.IsCancellationRequested) return;
            LabelStatusText = $"TEM: {result.Message}";
            Raise(nameof(IsLabelPrinterConnected));
            Raise(nameof(LabelPrinterConnectedPort));
        });
        AddLog($"LABEL PRINTER: {result.Message}");
        return result;
    }

    public async Task AutoConnectLabelPrinterAsync()
    {
        if (string.IsNullOrWhiteSpace(_productionSettings.Label.PrinterCom) &&
            string.IsNullOrWhiteSpace(_productionSettings.Label.PrinterName))
        {
            InvokeUi(() => LabelStatusText = "TEM: CHƯA CHỌN CỔNG IN");
            return;
        }

        try
        {
            await ConnectLabelPrinterAsync(_productionSettings.Label, _lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
    }

    public async Task DisconnectLabelPrinterAsync(CancellationToken ct = default)
    {
        await _labelPrintService.DisconnectAsync(ct);
        InvokeUi(() =>
        {
            LabelStatusText = "TEM: ĐÃ NGẮT KẾT NỐI MÁY IN";
            Raise(nameof(IsLabelPrinterConnected));
            Raise(nameof(LabelPrinterConnectedPort));
        });
        AddLog("LABEL PRINTER: đã đóng kết nối máy in.");
    }

    public Task<LabelPrintTransportResult> PrintSettingsLabelAsync(
        LabelPrintRequest request,
        CancellationToken ct = default, bool explicitBcwReprint = false) =>
        _labelPrintService.PrintPassLabelAsync(request, ct, explicitReprint: explicitBcwReprint);

    public async Task StartProbeScanAsync()
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        if (!_board.IsConnected || IsDeviceFault)
        {
            ReportBoardUnavailableForOperatorAction("ProbeScan.NoBoard");
            return;
        }
        PrepareProbeUiMode();
        try
        {
            if (!_board.IsConnected)
                throw new InvalidOperationException(TesterConnectionNotice.Message);

            bool started = await _scanSupervisor.EnsureProductionScanAsync(
                _model?.MaxIo ?? 0,
                _lifetimeToken);
            if (started)
            {
                InvokeUi(UpdateCardScanningState);
            }

            StartManualProbeSession("manual-start");
            AddLog("TESTPIN/Probe observer ON - dùng stream Production, không reset chu kỳ/engine/relay.");
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "ProbeScan");
        }
    }

    public async Task StopProbeScanAsync()
    {
        // Probe Pin là observer bắt buộc của TestWindow, không còn trạng thái
        // OFF trong production. API legacy được giữ để caller cũ không lỗi,
        // nhưng chỉ bảo đảm stream Production vẫn chạy.
        await EnsureContinuousProductionScanAsync();
        if (IsDeviceFault)
            return;
        ResetManualProbeSession("manual-stop");
        ClearInlineProbeContactsState(clearLastSeen: true);
        InvokeUi(ClearInlineProbeDisplay);
        AddLog("TESTPIN/Probe session OFF; stream Production vẫn tiếp tục.");
    }

    /// <summary>
    /// Learning chỉ được chạy từ MainWindow/background. ScanSupervisor vẫn là
    /// owner duy nhất; maxIo=0 yêu cầu toàn bộ số card operator đã cấu hình.
    /// </summary>
    public async Task StartTopologyLearningAsync()
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        if (IsDeviceFault || !_board.IsConnected)
        {
            ReportBoardUnavailableForOperatorAction("TopologyLearning.NoBoard");
            return;
        }
        if (CurrentRuntimeMode != RuntimeMode.Background ||
            _cycleActive || _waitForProductRelease || _waitForFaultProductRemoval ||
            Volatile.Read(ref _resultRecordedThisCycle) != 0)
        {
            throw new InvalidOperationException(
                "Chỉ được học topology ở MainWindow khi không có chu kỳ Production đang chờ xử lý.");
        }

        try
        {
            Volatile.Write(ref _topologyLearningActive, 1);
            bool started = await _scanSupervisor.EnsureProductionScanAsync(0, _lifetimeToken);
            if (started)
                InvokeUi(UpdateCardScanningState);
            AddLog("TOPOLOGY LEARNING ON - quét toàn bộ card đã cấu hình, không ARM Production.");
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _topologyLearningActive, 0);
            EnterDeviceFault(ex, "TopologyLearning");
        }
    }

    public async Task StopTopologyLearningAsync()
    {
        if (IsDeviceFault || !_board.IsConnected || CurrentRuntimeMode != RuntimeMode.Background)
        {
            Volatile.Write(ref _topologyLearningActive, 0);
            return;
        }

        try
        {
            await EnsureContinuousProductionScanAsync();
            AddLog("TOPOLOGY LEARNING OFF - khôi phục dải scan nền của mã hiện tại.");
        }
        finally
        {
            Volatile.Write(ref _topologyLearningActive, 0);
        }
    }

    /// <summary>
    /// Được TestWindow gọi tự động ngay sau khi người vận hành bấm
    /// "BẮT ĐẦU KIỂM TRA" tại MainWindow. Không còn nút Start I/O thứ hai.
    /// </summary>
    public async Task StartProductionTestAsync(CancellationToken cancellationToken = default)
    {
        await WaitForResistanceRecoveryAsync(cancellationToken);
        await StartTestAsync(cancellationToken);
    }

    private bool IsProductionScanReadyForArm()
    {
        ScanHealthSnapshot health = _scanSupervisor.HealthSnapshot;
        BoardCapacity requested = _board.Capacity;
        BoardCapacity? applied = _board.AppliedScanCapacity;
        bool capacityReady = applied is not null &&
                             applied.StartScanParameter == requested.StartScanParameter &&
                             applied.TotalIoCapacity == requested.TotalIoCapacity;

        return Volatile.Read(ref _hardwareReconfigurationActive) == 0 &&
               capacityReady &&
               _board.IsConnected &&
               _board.IsScanning &&
               _board.CurrentScanMode == BoardScanMode.Production &&
               health.State == ScanHealthState.Monitoring;
    }

    private async Task<bool> WaitForProductionScanReadyForArmAsync(CancellationToken ct)
    {
        int timeoutMs = Math.Max(
            1500,
            ScanSupervisor.ResolveFirstFrameTimeoutMs(_board.Capacity) + 1000);
        long started = Environment.TickCount64;

        while (!ct.IsCancellationRequested &&
               Environment.TickCount64 - started < timeoutMs)
        {
            if (IsProductionScanReadyForArm())
                return true;

            ScanHealthSnapshot health = _scanSupervisor.HealthSnapshot;
            bool transitionExpected =
                Volatile.Read(ref _hardwareReconfigurationActive) != 0 ||
                health.State is ScanHealthState.Starting or
                    ScanHealthState.Recovering or
                    ScanHealthState.Suspended;

            if (!transitionExpected && (!_board.IsConnected || !_board.IsScanning))
                break;

            await Task.Delay(50, ct);
        }

        return IsProductionScanReadyForArm();
    }

    private async Task StartTestAsync(CancellationToken cancellationToken = default)
    {
        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeToken,
            cancellationToken);
        CancellationToken startToken = startCts.Token;

        AsyncFileLogService.Current.Performance("TEST_START_CLICK");

        // Chế độ giao diện khi bo không có từ lúc khởi động: không đi qua bất kỳ
        // preflight/ARM/scan/relay nào. TestWindow vẫn hiển thị model đã chọn và
        // bốn LED giữ tắt vì không có BoardFrameActivity.
        if (!_board.IsConnected)
        {
            ReportBoardUnavailableForOperatorAction("StartProduction.NoBoard");
            return;
        }

        // Sản phẩm do scan nền phát hiện chỉ khóa thao tác ĐỔI MÃ. Khi process
        // vừa mở lại và vẫn giữ model cuối, chuyển thẳng sang Production để
        // frame kế tiếp nhận diện continuity đang có. Gate sau kết quả đã commit
        // hoặc gate thuộc runtime Production vẫn giữ nguyên để tránh test trùng.
        bool resumeCurrentStartupModel =
            IsProductRemovalPending &&
            !_waitForProductRelease &&
            !_waitForFaultProductRemoval &&
            Volatile.Read(ref _discardStandaloneLocked) == 0 &&
            !_requireStartupIoClear &&
            CurrentRuntimeMode == RuntimeMode.Background &&
            Volatile.Read(ref _resultRecordedThisCycle) == 0;

        if (IsProductRemovalPending && !resumeCurrentStartupModel)
        {
            bool discardLocked = Volatile.Read(ref _discardStandaloneLocked) != 0;
            SelectedOperationTabIndex = 0;
            RefreshFaults();
            State = discardLocked
                ? "THÙNG LỖI ĐÃ KHÓA - CHỜ NHẢ CẢM BIẾN"
                : "THÁO SẢN PHẨM";
            AddLog(discardLocked
                ? "START WAIT: _Interlock đã nhận hàng; tự ARM sau khi cảm biến nhả và frame sạch được xác nhận."
                : "START WAIT: còn khóa ProductRemoved; tự ARM ngay khi frame Production xác nhận đã tháo hoàn toàn sản phẩm.");

            // TestWindow auto-start chỉ được gọi một lần. Trước đây nếu cửa sổ mở
            // đúng lúc còn ProductRemoved gate thì Start trả về vĩnh viễn và người
            // vận hành phải đóng/mở TestWindow lại. Giữ lệnh START pending thay vì
            // ARM sai trạng thái; Background scan vẫn là nguồn duy nhất gỡ gate.
            try
            {
                while (IsProductRemovalPending &&
                       !IsDeviceFault &&
                       !startToken.IsCancellationRequested)
                {
                    await Task.Delay(50, startToken);
                }
            }
            catch (OperationCanceledException) when (startToken.IsCancellationRequested)
            {
                return;
            }

            if (IsDeviceFault || startToken.IsCancellationRequested)
                return;

            AddLog("START WAIT hoàn tất: ProductRemoved gate đã sạch; tiếp tục kiểm tra trạng thái scan.");
        }

        if (resumeCurrentStartupModel)
        {
            SetProductRemovalPending(false);
            Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
            Interlocked.Exchange(ref _startupIoInterlockState, 2);
            _startupIoWarningSignature = string.Empty;
            AddLog("START: giữ mã hiện tại và nhận tiếp sản phẩm đang lắp; removal gate vẫn khóa thao tác đổi mã.");
        }

        if (IsDeviceFault)
        {
            AddLog("Không thể bắt đầu chu kỳ mới vì TestWindow đang khóa DeviceFault.");
            return;
        }

        if (IsManualModeActive)
        {
            State = "MANUAL";
            AddLog("Không thể bắt đầu Production Test vì Manual Mode đang bật.");
            return;
        }

        if (_model is null)
        {
            throw new InvalidOperationException(
                "Chưa tải model .tht.");
        }

        bool ioMappingMode = IsIoMappingMode;

        if (!ioMappingMode && ProductionConfigService.NeedsResistanceSetup(_productionSettings, _model))
        {
            State = "CHƯA XÁC NHẬN CẤU HÌNH ĐIỆN TRỞ";
            await InvokeUiAsync(() => LocalizedMessageBox.Show(TestViewLanguage, Application.Current?.MainWindow,
                "Mã hàng này chưa có cấu hình điện trở riêng. Mở Cài đặt, kiểm tra R1–R10 và lưu. Nếu không cần đo, lưu với tất cả kênh đã tắt.",
                "KIỂM TRA ĐIỆN TRỞ", MessageBoxButton.OK, MessageBoxImage.Warning));
            return;
        }

        // Production result phải có SQLite writable trước khi ARM. IO Mapping
        // không ghi kết quả production nên vẫn được phép dùng để chẩn đoán bo.
        if (!ioMappingMode && !await EnsureProductionPersistenceReadyAsync("StartProduction.Preflight"))
            return;

        if (!ioMappingMode)
        {
            RefreshProductionCounterPeriod();
            // LOTNO phải được đối chiếu với SQLite của đúng mã hàng trước khi
            // cycle mới có thể reserve LOT. Điều này phục hồi an toàn các máy
            // từng chạy bản cũ đã commit PASS nhưng chưa cập nhật LOT config.
            try
            {
                await _statisticsLoadTask;
            }
            catch
            {
                // LoadStatisticsForModelAsync tự route lỗi sang persistence fault.
            }

            if (IsPersistenceFault)
            {
                State = "LỖI LƯU DỮ LIỆU - KHÔNG BẮT ĐẦU TEST";
                AddLog("Không thể ARM Production vì LOT/Statistics chưa đồng bộ an toàn với SQLite.");
                return;
            }
        }

        if (!_board.IsConnected)
        {
            ReportBoardUnavailableForOperatorAction("StartProduction.NoBoard");
            return;
        }

        // Model selection returns before the in-place capacity switch so TestWindow
        // can render immediately. ARM, however, must wait for that exact model's
        // reconciliation task to finish; otherwise a previous scan generation can
        // briefly own State/presentation.
        if (IsModelTransitionActive)
        {
            State = "BO ĐANG CHUẨN BỊ";
            AsyncFileLogService.Current.Performance(
                $"TEST_ARM_WAIT_MODEL_TRANSITION generation={Volatile.Read(ref _modelTransitionGeneration)}");
            Task? reconcile = _modelScanReconcileTask;
            if (reconcile is not null)
            {
                try
                {
                    await reconcile.WaitAsync(startToken);
                }
                catch (OperationCanceledException) when (startToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        if (!IsProductionScanReadyForArm())
        {
            State = "BO ĐANG CHUẨN BỊ";
            AddLog("START đang chờ scan Production đạt Monitoring; không ARM trên stream đang reconfigure/recovery.");
            bool ready;
            try
            {
                ready = await WaitForProductionScanReadyForArmAsync(startToken);
            }
            catch (OperationCanceledException) when (startToken.IsCancellationRequested)
            {
                return;
            }
            if (!ready)
            {
                AddLog("Chưa thể ARM kiểm tra vì luồng quét nền chưa đạt trạng thái Monitoring.");
                return;
            }
        }

        if (startToken.IsCancellationRequested)
            return;

        // Production và TestPin loại trừ lẫn nhau. Đổi generation trước khi
        // ARM engine để callback Probe/Background cũ không thể lọt sang test.
        Interlocked.Exchange(ref _probeSessionActive, 0);
        SwitchRuntimeMode(RuntimeMode.Production);
        ResetManualProbeSession("new-test");
        AsyncFileLogService.Current.Performance("TEST_ARM_BEGIN");

        // Chu kỳ mới có CancellationToken riêng. Khi đóng TestView/thoát app,
        // mọi delay/relay/đo còn chạy của chu kỳ cũ sẽ bị hủy trước cleanup board.
        CancellationToken cycleToken = BeginCycleOperations();

        // New Production cycle owns a new presentation epoch. Any model-loading
        // or Background snapshot queued before ARM is stale by definition.
        AdvanceProductionUiCycleEpoch();
        Volatile.Write(ref _latestEngineUiUpdateRequest, null);

        // Chu kỳ mới bắt đầu với trạng thái cảnh báo sạch.
        _cycleActive = !ioMappingMode && !_requireStartupIoClear && MasterApproved;
        SetProductionPhase(_cycleActive ? ProductionPhase.Continuity : ProductionPhase.WaitingProduct);
        Interlocked.Exchange(
            ref _startupIoInterlockState,
            !ioMappingMode && _requireStartupIoClear ? 0 : 2);
        _startupIoWarningSignature = string.Empty;
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        Interlocked.Exchange(ref _waterProofRunning, 0);
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _firstFrameReceivedLogged, 0);
        Interlocked.Exchange(ref _firstLogicalStateLogged, 0);
        Interlocked.Exchange(ref _firstUiUpdateRenderedLogged, 0);
        Interlocked.Exchange(ref _stalePreCycleFrameLogged, 0);
        Interlocked.Exchange(ref _secondRequiredNetSeenLogged, 0);
        Interlocked.Exchange(ref _continuityPassedLogged, 0);
        Interlocked.Exchange(ref _productionFramesReceived, 0);
        Interlocked.Exchange(ref _productionFramesProcessed, 0);
        Interlocked.Exchange(ref _productionFramesDropped, 0);
        Interlocked.Exchange(ref _productionFramesRoutedToProbe, 0);
        Interlocked.Exchange(ref _engineUiUpdatesScheduled, 0);
        Interlocked.Exchange(ref _engineUiUpdatesRendered, 0);
        Interlocked.Exchange(ref _uiRequestCount, 0);
        Interlocked.Exchange(ref _uiDispatcherEnqueueCount, 0);
        Interlocked.Exchange(ref _uiRenderedCount, 0);
        Interlocked.Exchange(ref _boardFrameQueueHighWatermark, Interlocked.Read(ref _boardFrameQueueDepth));
        _diagnostics.ResetScanMetrics();
        _lastPassGateSignature = string.Empty;
        _lastPassRemainingSignature = string.Empty;
        _diagnostics.ResetProductEvidence();
        _lastIoMappingSignature = string.Empty;
        _lastLiveTopologySnapshot = LiveTopologySnapshot.Empty();
        lock (_probePreviewGate)
            _pendingProductionProbePreview = null;
        Interlocked.Exchange(ref _probePresentationState, (int)ProbePresentationState.Inactive);
        Interlocked.Increment(ref _ioMappingUiRevision);
        ClearInlineProbeContactsState(clearLastSeen: true);
        InvokeUi(ClearInlineProbeDisplay);
        _sound.SetWiringFaultAlarm(false);
        // V12.9.5: engine phải chạy cả khi Master Gate đang khóa để state machine
        // tự xác nhận Good/Bad Master. Context Master không được ghi production result.
        _engine.SetFrameProcessingEnabled(!ioMappingMode);
        _engine.Reset();
        SetProductionRuntimeState(
            ProductionRuntimeState.WaitingForProduct,
            frameSequence: 0,
            reason: "NEW_CYCLE_ARM");
        SetProductionPresentationMode(
            ProductionPresentationMode.Waiting,
            frameSequence: 0,
            reason: "NEW_CYCLE_ARM");
        if (ioMappingMode)
        {
            MasterApproved = true;
            MasterState = MasterSequenceState.Completed;
            MasterStatus = "IO MAPPING MODE • KHÔNG PASS/FAIL";
        }
        _productDetectedThisCycle = false;
        ResetProductPresentationCycle();
        Interlocked.Exchange(ref _productStartSoundPlayed, 0);
        Interlocked.Exchange(ref _resultRecordedThisCycle, 0);
        Interlocked.Exchange(ref _probeCycleRecordedThisCycle, 0);
        _activeCycleId = Guid.NewGuid().ToString("N");
        _lastFaultRejectSignature = string.Empty;
        _cycleStartedAt = DateTime.Now;
        if (!ioMappingMode)
            _ = PersistActiveCycleStageAsync("ARMED");
        _cycleTestStartedAt = null;
        _cycleRemovalStartedAt = null;
        ResetCycleInspectionTrace();
        _recordedHistoryCycleId = string.Empty;
        _recordedHistoryStore = null;
        UpdateDailyLotDisplay();

        Resistance.Clear();
        ResistanceDisplayRows.Clear();
        RefreshFaults();

        RaiseTestStatistics();
        SelectedOperationTabIndex = 0;

        long cycleStartSequence = Volatile.Read(ref _lastObservedProductionFrameSequence);
        long cycleStartGeneration = Volatile.Read(ref _lastObservedProductionScanGeneration);
        Volatile.Write(ref _cycleStartFrameSequence, cycleStartSequence);
        Volatile.Write(ref _cycleStartScanGeneration, cycleStartGeneration);
        Interlocked.Exchange(ref _freshFrameGateActive, cycleStartSequence > 0 ? 1 : 0);
        AsyncFileLogService.Current.Performance("TEST_START_SCAN_REUSED");
        AsyncFileLogService.Current.Performance(
            $"FRESH_FRAME_GATE_ARMED active={cycleStartSequence > 0} cycleStartSeq={cycleStartSequence} " +
            $"generation={cycleStartGeneration}");
        AddLog("Tái sử dụng scan nền Production đang chạy; ARM không gửi lệnh phần cứng.");
        InvokeUi(UpdateCardScanningState);

        if (ioMappingMode)
        {
            State = "LẮP SẢN PHẨM";
            AddLog(
                "THT trống: đã bật chế độ lập bản đồ IO. Đầu dò và các cặp IO thông nhau " +
                "chỉ hiển thị trên bảng; không PASS/FAIL, không cộng sản lượng và không kích relay.");
            return;
        }

        if (_requireStartupIoClear)
        {
            State = "ĐANG ĐỒNG BỘ DỮ LIỆU BO...";
            AddLog("Đang chờ một frame hoàn chỉnh và sạch trước khi ARM Production/Master.");
            return;
        }

        if (!MasterApproved)
        {
            await StartAutomaticMasterSequenceAsync();
            return;
        }

        // Scan nền có thể phát frame ngay trong lúc StartTestAsync đang ARM.
        // Tuyệt đối không suy trạng thái UI từ _engine.HasProductActivity ở đây:
        // snapshot engine có thể vẫn chứa activity của model/generation trước,
        // làm TestWindow nháy "ĐANG KIỂM TRA..." rồi mới trở về "CHỜ LẮP".
        //
        // ApplyAuthoritativeProductionState là chủ sở hữu duy nhất của lifecycle
        // WaitingForProduct <-> TestingRealtime sau khi một FRESH frame của đúng
        // generation hiện tại đã được chấp nhận. Nếu callback fresh-frame đã
        // chuyển sang TestingRealtime thì không ghi đè State; còn nếu runtime
        // vẫn WaitingForProduct thì ép đúng trạng thái chờ.
        if (CurrentProductionPhase == ProductionPhase.Continuity &&
            Volatile.Read(ref _postContinuityStarted) == 0 &&
            CurrentProductionRuntimeState == ProductionRuntimeState.WaitingForProduct)
        {
            State = "CHỜ LẮP SẢN PHẨM";
        }

        AsyncFileLogService.Current.Performance(
            $"TEST_ARM_UI_STATE runtime={CurrentProductionRuntimeState} " +
            $"state=\"{State}\" fresh_gate={Volatile.Read(ref _freshFrameGateActive) != 0} " +
            $"cycle_start_seq={Volatile.Read(ref _cycleStartFrameSequence)} " +
            $"cycle_start_generation={Volatile.Read(ref _cycleStartScanGeneration)}");
        AddLog("Đã ARM chu kỳ production trên luồng scan I/O đang chạy liên tục.");
        AsyncFileLogService.Current.Performance("TEST_ARM_READY");
    }

    private async Task StopTestAsync()
    {
        ResetManualProbeSession("leave-test-view");
        if (Volatile.Read(ref _deferredResistanceRecoveryActive) != 0 && !HasProductOnTestTable)
        {
            _cycleActive = false;
            SetProductionPhase(ProductionPhase.WaitingProduct);
            SwitchRuntimeMode(RuntimeMode.Background);
            CancelCycleOperations();
            _engine.SetFrameProcessingEnabled(false);
            State = "CHỜ LẮP SẢN PHẨM";
            AddLog("Đã rời TestView; khôi phục điện trở tiếp tục nền, không còn sản phẩm trên bàn.");
            return;
        }
        if (Volatile.Read(ref _discardStandaloneLocked) != 0)
        {
            CancelCycleOperations();
            Interlocked.Exchange(ref _removalMonitoringFromMain, 1);
            _cycleActive = false;
            SetProductionPhase(ProductionPhase.WaitingProductRemoval);
            SwitchRuntimeMode(RuntimeMode.Background);
            _engine.SetFrameProcessingEnabled(false);
            State = "THÙNG LỖI ĐÃ KHÓA - CHỜ NHẢ CẢM BIẾN";

            if (_board.IsConnected && !_board.IsScanning)
                await EnsureContinuousProductionScanAsync();

            AddLog("Đã về màn hình chính nhưng vẫn giữ khóa _Interlock và chờ cảm biến nhả để hoàn tất 1/1.");
            return;
        }

        // Nếu người vận hành quay về Main khi sản phẩm đang lắp dở, chuyển sang
        // cùng removal gate với PASS/FAIL. Reset snapshot để frame mới xác nhận
        // việc tháo hoàn toàn; không suy diễn một cạnh vừa mất là ProductRemoved.
        if (!IsProductRemovalPending && _engine.HasProductActivity)
        {
            ResetEngineWithoutChangedReentry(preserveProductPresence: true);
            _engine.SetFrameProcessingEnabled(true);
            Interlocked.Exchange(ref _passRemovalArmed, 0);
            _waitForProductRelease = true;
            SetProductRemovalPending(true);
        }

        // Khóa/cancel workflow TRƯỚC khi gửi lệnh board. Mọi trạng thái đang
        // chờ tháo phải tiếp tục được giám sát sau khi TestWindow đã đóng.
        if (IsProductRemovalPending)
        {
            if (!_waitForProductRelease && !_waitForFaultProductRemoval)
            {
                ResetEngineWithoutChangedReentry(preserveProductPresence: true);
                _engine.SetFrameProcessingEnabled(true);
                Interlocked.Exchange(ref _passRemovalArmed, 0);
                _waitForProductRelease = true;
            }

            CancelCycleOperations();
            Interlocked.Exchange(ref _removalMonitoringFromMain, 1);
            _cycleActive = true;
            SetProductionPhase(ProductionPhase.WaitingProductRemoval);
            SwitchRuntimeMode(RuntimeMode.Background);
            _engine.SetFrameProcessingEnabled(true);
            Interlocked.Exchange(ref _postContinuityStarted, 0);
            Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
            _sound.SetTestPointContactSound(false);
            _sound.SetWiringFaultAlarm(false);
            State = "THÁO SẢN PHẨM";

            if (_board.IsConnected && !_board.IsScanning)
                await EnsureContinuousProductionScanAsync();

            AddLog("Đã về màn hình chính nhưng vẫn giữ khóa ProductRemoved và tiếp tục giám sát IO.");
            return;
        }

        _cycleActive = false;
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        SetProductionPhase(ProductionPhase.WaitingProduct);
        SwitchRuntimeMode(RuntimeMode.Background);
        CancelCycleOperations();

        try
        {
            // Đóng TestView không dừng phần cứng. Bo tiếp tục quét I/O nền để
            // lần mở TestView sau không có độ trễ START/INIT.
            _engine.SetFrameProcessingEnabled(false);
            _engine.Reset();
            if (_board.IsConnected && !_board.IsScanning)
                await EnsureContinuousProductionScanAsync();
        }
        finally
        {
            _waitForProductRelease = false;
            _waitForFaultProductRemoval = false;
            SetProductRemovalPending(false);
            _productDetectedThisCycle = false;
            Interlocked.Exchange(ref _postContinuityStarted, 0);
            Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
            _sound.SetTestPointContactSound(false);
            _sound.SetWiringFaultAlarm(false);
            State = ReadyStateForCurrentModel();
            AddLog("Đã rời TestView; scan I/O nền vẫn chạy liên tục.");
        }
    }

    private bool IsProbeSessionActive =>
        IsRuntimeMode(RuntimeMode.Probe) &&
        Volatile.Read(ref _probeSessionActive) != 0;

    private bool IsManualForbiddenWorkActive =>
        _cycleActive ||
        _waitForProductRelease ||
        _waitForFaultProductRemoval ||
        Volatile.Read(ref _probeSessionActive) != 0 ||
        Volatile.Read(ref _postContinuityStarted) != 0 ||
        Volatile.Read(ref _wiringFaultHandlingStarted) != 0 ||
        Volatile.Read(ref _masterPostStarted) != 0 ||
        Volatile.Read(ref _masterEjectStarted) != 0 ||
        CurrentRuntimeMode == RuntimeMode.Probe;

    private void AbortProductionFaultForProbe()
    {
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        _latchedWiringFaultRows = [];
        _latchedWiringFaultDetails = [];
        _sound.SetWiringFaultAlarm(false);
    }

    private bool TryBeginConfirmedWiringFaultHandling(long generation)
    {
        if (!_cycleActive ||
            CurrentProductionPhase != ProductionPhase.Continuity ||
            !_engine.LastFrameValid ||
            !_engine.HasWiringFault ||
            !IsProductionFaultContext(generation) ||
            Interlocked.CompareExchange(ref _wiringFaultHandlingStarted, 1, 0) != 0)
        {
            return false;
        }

        // Chập hoàn toàn ngoài topology không có ProductEvidence của model.
        // Chốt thời điểm test ngay tại frame xác nhận lỗi, trước khi async dừng
        // scan/relay, để History vẫn có đủ mốc thời gian của sản phẩm FAIL.
        CaptureProductTestStartedAt();

        IReadOnlyCollection<WiringFaultPair> wiringFaults = _engine.WiringFaults;
        int faultCount = wiringFaults.Count;
        string faultType = FaultTypeCatalog.Code(
            wiringFaults.FirstOrDefault()?.FaultType ?? ProductFaultType.WrongWiring);
        double cycleFaultMs = Math.Max(0, (DateTime.Now - _cycleStartedAt).TotalMilliseconds);
        AsyncFileLogService.Current.Performance(
            $"FAULT_CONFIRMATION_LATENCY type={faultType} cycle_elapsed_ms={cycleFaultMs:0.###} " +
            $"frame={_engine.LastFrameSequence} count={faultCount}");
        AddLog(
            "[FAIL-AUDIT] " +
            $"CycleId={_activeCycleId} Generation={generation} Mode=Production State={State} " +
            $"ReadyToTest={_engine.ReadyToEvaluateProductFaults} FrameValid={_engine.LastFrameValid} " +
            $"FrameId={_engine.LastFrameSequence} FaultType={faultType} FaultCount={faultCount} " +
            $"ResultCommitted={Volatile.Read(ref _resultRecordedThisCycle) != 0} Reason=ConfirmedProductFault");

        _ = ObserveDetachedTaskAsync(HandleWiringFaultAsync(
            generation,
            wiringFaults.ToArray(),
            _engine.BuildRows().ToArray()), "HandleWiringFaultAsync");
        return true;
    }

    public void CheckMissingConnectionTimeout() => ObserveMissingConnectionTimeout(Volatile.Read(ref _runtimeGeneration));

    private void ObserveMissingConnectionTimeout(long generation)
    {
        ScanHealthSnapshot health = _scanSupervisor.HealthSnapshot;
        bool eligible = IsProductionFaultContext(generation) && _cycleActive && MasterApproved &&
            !IsMasterSequenceActive && !IsManualModeActive && !IsIoMappingMode &&
            CurrentProductionPhase == ProductionPhase.Continuity &&
            !IsProductRemovalPending && _board.IsConnected && _board.IsScanning &&
            health.State == ScanHealthState.Monitoring &&
            health.CompleteFrameAgeMilliseconds < ScanSupervisor.ResolveProductionStallTimeoutMs(_board.Capacity) &&
            _engine.LastFrameValid && !_engine.HasWiringFault && !_engine.HasContactInstability &&
            !_engine.ContinuityPassed;
        IReadOnlyList<FaultDetail> confirmed = _missingConnectionConfirmation.Observe(
            eligible ? _engine.GetMissingConnectionFaults() : [],
            _productionSettings.MissingConnectionConfirmationEnabled,
            _productionSettings.MissingConnectionConfirmationSeconds, eligible);
        if (confirmed.Count == 0 ||
            Interlocked.CompareExchange(ref _wiringFaultHandlingStarted, 1, 0) != 0) return;
        AddLog($"[OPEN-CONFIRM] Missing pairs={confirmed.Count}; timeout={_productionSettings.MissingConnectionConfirmationSeconds}s");
        var pairs = confirmed.Select(fault => new WiringFaultPair(
            fault.ExpectedSourceIo!.Value, fault.ExpectedTargetIo!.Value,
            "ĐỨT DÂY / TUỘT TUÝT", ProductFaultType.OpenCircuit,
            fault.ExpectedSourceIo, fault.ExpectedTargetIo)).ToArray();
        _ = ObserveDetachedTaskAsync(HandleWiringFaultAsync(generation, pairs, _engine.BuildRows().ToArray(), confirmed), "HandleWiringFaultAsync");
    }

    private string? WrongWiringRemovalStatusText
    {
        get
        {
            long started = Interlocked.Read(ref _wrongWiringStatusStartedTimestamp);
            if (started == 0 || !MasterApproved || IsMasterSequenceActive ||
                IsDeviceFault || IsPersistenceFault || IsDiscardFaultConfirmationPresentation ||
                !string.Equals(_wrongWiringStatusCycleId, _activeCycleId, StringComparison.Ordinal) ||
                !IsRuntimeMode(RuntimeMode.Production) ||
                !(CurrentProductionPhase == ProductionPhase.WaitingFaultConfirmation ||
                  (CurrentProductionPhase == ProductionPhase.WaitingProductRemoval && _waitForFaultProductRemoval)))
                return null;
            return Stopwatch.GetElapsedTime(started) >= WrongWiringRemovalStatusDelay
                ? "THÁO SẢN PHẨM LỖI"
                : FaultDisplayFormatter.OperatorInstruction(ProductFaultType.WrongWiring);
        }
    }

    private void BeginWrongWiringRemovalStatus(long generation)
    {
        long started = Stopwatch.GetTimestamp();
        string cycleId = _activeCycleId;
        _wrongWiringStatusCycleId = cycleId;
        Interlocked.Exchange(ref _wrongWiringStatusStartedTimestamp, started);
        _ = ObserveDetachedTaskAsync(RefreshWrongWiringRemovalStatusAsync(generation, cycleId, started), "RefreshWrongWiringRemovalStatusAsync");
    }

    private async Task RefreshWrongWiringRemovalStatusAsync(long generation, string cycleId, long started)
    {
        try
        {
            await Task.Delay(WrongWiringRemovalStatusDelay, _lifetimeToken);
            await InvokeUiAsync(() =>
            {
                if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                    !string.Equals(cycleId, _activeCycleId, StringComparison.Ordinal) ||
                    Interlocked.Read(ref _wrongWiringStatusStartedTimestamp) != started ||
                    WrongWiringRemovalStatusText is null)
                    return;
                Raise(nameof(ResultStatusText));
                Raise(nameof(StateBackground));
                Raise(nameof(StateForeground));
            });
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
    }

    private async Task HandleWiringFaultAsync(
        long generation,
        WiringFaultPair[] confirmedPairs,
        FaultRow[] confirmedRows,
        IReadOnlyList<FaultDetail>? missingConnectionFaults = null)
    {
        // Callback production cũ có thể đã được schedule ngay trước khi mở
        // TestPin. Probe mode tuyệt đối không được hiện popup chập/đấu sai.
        if (!IsProductionFaultContext(generation))
        {
            AbortProductionFaultForProbe();
            SetProductionPhase(ProductionPhase.Continuity);
            return;
        }

        if (_model is null)
            return;

        ProductModel cycleModel = _model;
        CancellationToken cycleToken = CurrentCycleToken();
        ProductFaultType primaryType = confirmedPairs
            .Select(fault => fault.FaultType)
            .OrderBy(FaultTypeCatalog.Priority)
            .First();
        if (primaryType == ProductFaultType.WrongWiring)
            BeginWrongWiringRemovalStatus(generation);
        WiringFaultPair[] wiringPairs = confirmedPairs
            .OrderBy(pair => pair.SourceIo)
            .ThenBy(pair => pair.TargetIo)
            .ToArray();
        bool requiresConfirmation = missingConnectionFaults is not null || _productionSettings.WiringFaultConfirmationEnabled;
        FaultDetail[] dialogFaults = (missingConnectionFaults is null
            ? wiringPairs.Select(BuildWiringFaultDetail)
            : missingConnectionFaults.Select(EnrichFaultDetail))
            .GroupBy(fault => new
            {
                fault.Type,
                fault.ExpectedSourceIo,
                fault.ExpectedTargetIo,
                fault.ActualSourceIo,
                fault.ActualTargetIo,
                fault.WireName
            })
            .Select(group => group.First())
            .ToArray();

        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingFaultConfirmation);
        _latchedWiringFaultRows = missingConnectionFaults is null
            ? confirmedRows.Where(row => row.ProductFaultType != ProductFaultType.None &&
                row.ActualSourceIo.HasValue && row.ActualTargetIo.HasValue).ToArray()
            : dialogFaults.Select(fault => new FaultRow
            {
                Kind = FaultKind.Open, ProductFaultType = ProductFaultType.OpenCircuit,
                Io = fault.ExpectedSourceIo ?? 0, ExpectedSourceIo = fault.ExpectedSourceIo,
                ExpectedTargetIo = fault.ExpectedTargetIo, RelatedIos = fault.RelatedIos,
                WireName = fault.WireName, FaultType = "ĐỨT DÂY / TUỘT TUÝT",
                Status = "ĐỨT DÂY / TUỘT TUÝT"
            }).ToArray();
        _latchedWiringFaultDetails = dialogFaults;
        State = FaultDisplayFormatter.OperatorInstruction(primaryType);
        SelectedOperationTabIndex = 0;

        // Chập hoàn toàn ngoài THT không có ProductEvidence của model nhưng
        // TestEngine đã có hai FaultRow authoritative cho hai đầu IO. Hiển thị
        // ngay trước khi dừng scan/mở popup để bảng không còn trống.
        InvokeUi(RefreshFaults);

        // TESTPOINT survives confirmation until clean removal and ready state.
        LatchElectricalFaultAlarm();

        try
        {
            if (_board.IsConnected)
            {
                if (requiresConfirmation)
                    await StopScanIntentionallyAsync("WiringFaultConfirmation");
                await _board.AllRelaysOffAsync();
            }
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "WiringFault.StopBoard");
            return;
        }

        // TestPin có thể được mở trong lúc handler production đang await
        // StopScan. Phải kiểm tra LẠI sau await; nếu không callback cũ vẫn
        // có thể bật popup chập dù transport đã chuyển sang Probe.
        if (!IsProductionFaultContext(generation))
        {
            AbortProductionFaultForProbe();
            return;
        }

        if (dialogFaults.Length == 0)
        {
            AbortProductionFaultForProbe();
            SetProductionPhase(ProductionPhase.Continuity);
            State = "ĐANG KIỂM TRA...";
            return;
        }

        string primaryName = FaultTypeCatalog.DisplayName(primaryType);
        State = FaultDisplayFormatter.OperatorInstruction(primaryType);

        AddLog(
            $"DỪNG TEST do {primaryName}: " +
            string.Join(", ", dialogFaults.Select(fault =>
                $"{fault.Code} {fault.ExpectedText} {fault.ActualText}".Trim())));

        // Chốt cuối ngay trước UI modal. Từ thời điểm Probe bật, tuyệt đối
        // không được phép hiện popup production.
        if (!IsProductionFaultContext(generation))
        {
            AbortProductionFaultForProbe();
            SetProductionPhase(ProductionPhase.Continuity);
            return;
        }

        // Popup NG chỉ được mở sau khi result FAIL đã commit thành công.
        bool committed = await RecordCompletedProductAsync(
            false, primaryName, cycleModel, generation, cycleToken, dialogFaults);
        if (!committed)
        {
            if (!IsPersistenceFault)
            {
                AbortProductionFaultForProbe();
                await RecoverAfterUncommittedFailAsync(
                    cycleModel,
                    generation,
                    cycleToken,
                    "WIRING_FAIL");
            }
            return;
        }

        if (!requiresConfirmation)
        {
            try
            {
                await ArmFaultRemovalWithoutConfirmationAsync(
                    cycleModel,
                    "WIRING_FAIL",
                    retainFaultState: true);
            }
            catch (Exception ex)
            {
                EnterDeviceFault(ex, "WiringFault.NoConfirmationRemoval");
            }
            return;
        }

        AddLog(
            "[NG-DIALOG] " +
            $"CycleId={_activeCycleId} Reason=Committed{FaultTypeCatalog.Code(primaryType)} " +
            $"State={State} ReadyToTest={_engine.ReadyToEvaluateProductFaults} FrameValid={_engine.LastFrameValid}");

        await InvokeUiAsync(() =>
            ShowFaultConfirmationDialog(dialogFaults, cycleModel, ResolveOperatorDialogOwner()));
        SelectedOperationTabIndex = 0;

        // Sau xác nhận FAIL chỉ relay đã được người cài đặt thử và chọn là
        // relay mở JIG được pulse. Không chạy chuỗi MARKING của PASS.
        _sound.SetWiringFaultAlarm(false);

        try
        {
            State = "ĐANG MỞ JIG HÀNG LỖI";
            await _engine.EjectFaultProductAsync();
            AddLog($"Lỗi đã xác nhận: {FaultJigRelayText()} pulse đúng 1 lần rồi OFF; không chạy MARKING PASS.");

            ArmFaultProductRemoval(cycleModel);
            await StartProductionScanAndVerifyFrameAsync(
                CurrentCycleToken(),
                "FAIL_CONFIRM_RELAY");
            State = _waitForFaultProductRemoval
                ? (cycleModel.HasDiscardInterlock
                    ? FaultRemovalWaitingText(cycleModel)
                    : FaultDisplayFormatter.OperatorInstruction(primaryType))
                : "LẮP SẢN PHẨM";
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "WiringFault.EjectOrScan");
        }
    }

    private FaultDetail BuildWiringFaultDetail(WiringFaultPair pair)
    {
        int? expectedSource = pair.ExpectedSourceIo;
        int? expectedTarget = pair.ExpectedTargetIo;
        if ((!expectedSource.HasValue || !expectedTarget.HasValue) &&
            _engine.TryResolveExpectedWiringRelation(
                pair, out int resolvedSource, out int resolvedTarget))
        {
            expectedSource = resolvedSource;
            expectedTarget = resolvedTarget;
        }

        return EnrichFaultDetail(new FaultDetail
        {
            Type = pair.FaultType,
            ExpectedSourceIo = expectedSource,
            ExpectedTargetIo = expectedTarget,
            ActualSourceIo = pair.SourceIo,
            ActualTargetIo = pair.TargetIo,
            RelatedIos = [pair.SourceIo, pair.TargetIo],
            Message = pair.Reason
        });
    }

    private string DescribeIoCompact(int io)
    {
        PinRecord? pin = FindPinByIo(io);
        if (pin is null)
            return $"IO {io}";

        string connector = EmptyAsDash(pin.Connector);
        string pinNumber = EmptyAsDash(pin.PinNumber);
        return $"IO {io} / {connector}-PIN{pinNumber}";
    }

    private IReadOnlyList<FaultDetail> CaptureFaultDetails(bool includeMasterDisplay = true, bool masterEvidence = false)
    {
        IEnumerable<WiringFaultPair> wiringFaults = masterEvidence ? _engine.GetMasterWiringFaults() : _engine.WiringFaults;
        var details = wiringFaults
            .Select(pair =>
            {
                var detail = new FaultDetail
                {
                    Type = pair.FaultType,
                    ExpectedSourceIo = pair.ExpectedSourceIo,
                    ExpectedTargetIo = pair.ExpectedTargetIo,
                    ActualSourceIo = pair.SourceIo,
                    ActualTargetIo = pair.TargetIo,
                    RelatedIos = new[] { pair.SourceIo, pair.TargetIo },
                    Message = pair.Reason
                };

                PinRecord? fromPin = FindPinByIo(pair.ExpectedSourceIo ?? pair.SourceIo);
                PinRecord? toPin = FindPinByIo(pair.ExpectedTargetIo ?? pair.TargetIo);
                PinRecord? actualFromPin = FindPinByIo(pair.SourceIo);
                PinRecord? actualToPin = FindPinByIo(pair.TargetIo);
                if (fromPin is not null)
                {
                    detail.ConnectorFrom = fromPin.Connector;
                    detail.PinFrom = fromPin.PinNumber;
                    detail.WireName = fromPin.WireName;
                    detail.WireColor = fromPin.Color;
                }
                if (toPin is not null)
                {
                    detail.ConnectorTo = toPin.Connector;
                    detail.PinTo = toPin.PinNumber;
                }
                if (actualFromPin is not null)
                {
                    detail.ActualConnectorFrom = actualFromPin.Connector;
                    detail.ActualPinFrom = actualFromPin.PinNumber;
                }
                if (actualToPin is not null)
                {
                    detail.ActualConnectorTo = actualToPin.Connector;
                    detail.ActualPinTo = actualToPin.PinNumber;
                }
                if (detail.Type == ProductFaultType.WrongWiring)
                {
                    detail.ExpectedTargetWireName = pair.ExpectedTargetIo.HasValue ? toPin?.WireName ?? string.Empty : string.Empty;
                    detail.ActualSourceWireName = actualFromPin?.WireName ?? string.Empty;
                    detail.ActualTargetWireName = actualToPin?.WireName ?? string.Empty;
                }
                return detail;
            })
            .ToList();

        if (includeMasterDisplay && !MasterApproved && IsMasterBadPhase)
        {
            // Master BAD giữ semantics evidence riêng, không phải product FAIL.
            details.AddRange(_engine.BuildRows()
                .Where(row => row.ProductFaultType != ProductFaultType.None &&
                              row.ProductFaultType != ProductFaultType.SystemDeviceError)
                .Select(row => EnrichFaultDetail(row.ToFaultDetail())));
        }
        else
        {
            // OPEN/missing expected connections are not product faults in current Production flow.
        }

        foreach (ResistanceResult resistance in Resistance.Where(item => !item.Passed))
            details.Add(CreateResistanceFaultDetail(resistance));

        foreach (WaterProofChannelResult channel in WaterProofChannels
                     .Where(item => item.Enabled && item.IsMeasured && !item.Passed))
        {
            details.Add(CreateWaterProofFaultDetail(channel));
        }

        return details
            .GroupBy(fault => new
            {
                fault.Type,
                fault.ExpectedSourceIo,
                fault.ExpectedTargetIo,
                fault.ActualSourceIo,
                fault.ActualTargetIo,
                fault.WireName,
                fault.MeasuredResistance
            })
            .Select(group => group.First())
            .OrderBy(fault => FaultTypeCatalog.Priority(fault.Type))
            .ToArray();
    }

    private FaultDetail EnrichFaultDetail(FaultDetail detail)
    {
        int? fromIo = detail.ExpectedSourceIo
            ?? detail.ActualSourceIo
            ?? detail.RelatedIos.ElementAtOrDefault(0);
        int? toIo = detail.ExpectedTargetIo
            ?? detail.ActualTargetIo
            ?? detail.RelatedIos.ElementAtOrDefault(1);

        if (fromIo is int source && source > 0)
        {
            PinRecord? fromPin = FindPinByIo(source);
            if (fromPin is not null)
            {
                detail.ConnectorFrom = fromPin.Connector;
                detail.PinFrom = fromPin.PinNumber;
                if (string.IsNullOrWhiteSpace(detail.WireName))
                    detail.WireName = fromPin.WireName;
                if (string.IsNullOrWhiteSpace(detail.WireColor))
                    detail.WireColor = fromPin.Color;
            }
        }

        if (toIo is int target && target > 0)
        {
            PinRecord? toPin = FindPinByIo(target);
            if (toPin is not null)
            {
                detail.ConnectorTo = toPin.Connector;
                detail.PinTo = toPin.PinNumber;
            }
        }

        if (detail.ActualSourceIo is int actualSource)
        {
            PinRecord? actualFromPin = FindPinByIo(actualSource);
            if (actualFromPin is not null)
            {
                detail.ActualConnectorFrom = actualFromPin.Connector;
                detail.ActualPinFrom = actualFromPin.PinNumber;
            }
        }

        if (detail.ActualTargetIo is int actualTarget)
        {
            PinRecord? actualToPin = FindPinByIo(actualTarget);
            if (actualToPin is not null)
            {
                detail.ActualConnectorTo = actualToPin.Connector;
                detail.ActualPinTo = actualToPin.PinNumber;
            }
        }

        if (detail.Type == ProductFaultType.WrongWiring)
        {
            detail.ExpectedTargetWireName = detail.ExpectedTargetIo is int expectedWireIo
                ? FindPinByIo(expectedWireIo)?.WireName ?? string.Empty : string.Empty;
            detail.ActualSourceWireName = detail.ActualSourceIo is int actualFromWireIo
                ? FindPinByIo(actualFromWireIo)?.WireName ?? string.Empty : string.Empty;
            detail.ActualTargetWireName = detail.ActualTargetIo is int actualToWireIo
                ? FindPinByIo(actualToWireIo)?.WireName ?? string.Empty : string.Empty;
        }

        return detail;
    }

    private static FaultDetail CreateResistanceFaultDetail(ResistanceResult resistance) => new()
    {
        Type = ProductFaultType.ResistanceOutOfRange,
        MeasuredResistance = resistance.ValueOhm,
        ResistanceMin = resistance.MinOhm,
        ResistanceMax = resistance.MaxOhm,
        WireName = resistance.Name,
        Message = $"{resistance.ChannelText} {resistance.Name}: MIN {resistance.MinDisplayText}; Đo {resistance.Display}; MAX {resistance.MaxDisplayText}"
    };

    private FaultDetail? GetVisiblePrimaryFault()
    {
        if (_visiblePrimaryFaultSnapshotValid)
            return _visiblePrimaryFaultSnapshot;

        if (Volatile.Read(ref _wiringFaultHandlingStarted) != 0 &&
            (_waitForFaultProductRemoval ||
             CurrentProductionPhase == ProductionPhase.WaitingFaultConfirmation))
        {
            _visiblePrimaryFaultSnapshot = _latchedWiringFaultDetails.FirstOrDefault();
            _visiblePrimaryFaultSnapshotValid = true;
            return _visiblePrimaryFaultSnapshot;
        }

        bool stateIsFault =
            State.Contains("LỖI", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("CHẬP", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("SAI KẾT NỐI", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("HỞ MẠCH", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("ĐẤU SAI", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("DÂY CHƯA", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("ĐIỆN TRỞ KHÔNG ĐẠT", StringComparison.OrdinalIgnoreCase) ||
            State.Contains("KÍN NƯỚC", StringComparison.OrdinalIgnoreCase);

        if (!_productDetectedThisCycle && !_waitForFaultProductRemoval && !stateIsFault)
        {
            _visiblePrimaryFaultSnapshot = null;
            _visiblePrimaryFaultSnapshotValid = true;
            return null;
        }

        _visiblePrimaryFaultSnapshot = CaptureFaultDetails().FirstOrDefault();
        _visiblePrimaryFaultSnapshotValid = true;
        return _visiblePrimaryFaultSnapshot;
    }

    private static string EmptyAsDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value.Trim();

    private void ResetMasterGateForModel()
    {
        ResetMasterSampleRemovalObservation();
        _masterSelectedFaultSamples = _model is null ? _productionSettings.MasterSelectedFaultSamples
            : ProductionConfigService.GetMasterSelectedFaultSamples(_productionSettings, _model);
        _requiredMasterFaultSamples = MasterSampleCatalog.SelectedFaultSamples(_masterSelectedFaultSamples);
        _validatedMasterFaultSamples.Clear();
        _masterValidationProductionDay = MasterSampleCatalog.ProductionDay(DateTime.Now);
        _masterApprovedProductionDay = null;
        _masterValidationSessionId = Guid.NewGuid().ToString("N");
        _dailyMasterAwaitingRemoval = false;
        _masterSampleType = MasterSampleType.WrongWiring;
        MasterApproved = false;
        _masterGoodVerified = false;
        _masterBadVerified = false;
        _masterFaultCollectionLocked = false;
        _masterDetectedFaultKeys.Clear();
        _masterDetectedFaultDetails.Clear();
        MasterFaults.Clear();
        _masterRequiredFaultCount = _model is null
            ? Math.Clamp(_productionSettings.MasterFaultRequiredCount, 0, 99)
            : ProductionConfigService.GetMasterSampleRequiredCount(_productionSettings, _model);
        _masterWrongWiringRequiredCount = _masterRequiredFaultCount;
        _masterOpenRequiredCount = _model is null ? _productionSettings.MasterOpenFaultRequiredCount
            : ProductionConfigService.GetMasterOpenFaultRequiredCount(_productionSettings, _model);
        _masterOpenExpectedTotal = _engine.GetMasterExpectedConnectionCount();
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _masterEjectStarted, 0);
        Interlocked.Exchange(ref _masterWaterProofSequenceActive, 0);
        Interlocked.Exchange(ref _masterWaterProofPassedChannelsMask, 0);
        Interlocked.Exchange(ref _legacyGoodMasterRecorded, 0);
        Interlocked.Exchange(ref _legacyBadMasterRecorded, 0);
        Interlocked.Exchange(ref _masterBadCollectNotBeforeUtcTicks, 0);
        ResetMasterHistoryTracking();

        if (_masterRequiredFaultCount <= 0)
        {
            MasterApproved = true;
            MasterState = MasterSequenceState.Completed;
            MasterStatus = "MASTER DISABLED";
            State = ReadyStateForCurrentModel();
            AddLog("MASTER DISABLED - cấu hình Số lỗi Master tối thiểu = 0, vào Production trực tiếp.");
            RaiseMasterState();
            return;
        }

        MasterState = MasterSequenceState.WaitingGoodMaster;
        MasterStatus = "KIỂM TRA MASTER PASS";
        State = "KIỂM TRA MASTER PASS";
        RaiseMasterState();
    }

    private void RaiseMasterState()
    {
        Raise(nameof(IsOpenMasterSample));
        Raise(nameof(IsOpenMasterSampleAccepted));
        Raise(nameof(MasterOpenProgressText));
        Raise(nameof(IsMasterSampleAccepted));
        Raise(nameof(MasterSampleProgressText));
        Raise(nameof(MasterSampleRequestText));
        Raise(nameof(ResultStatusText));
        RaiseCenterPresentation();
        Raise(nameof(MasterRequiredFaultCount));
        Raise(nameof(MasterDetectedFaultCount));
        Raise(nameof(WrongCountText));
        Raise(nameof(NetworkProgress));
        Raise(nameof(IsMasterBadPhase));
        Raise(nameof(IsMasterSequenceActive));
        Raise(nameof(ProductionEnabled));
        RaiseActiveFault();
    }

    public void RefreshDailyMasterRequirement()
    {
        RefreshProductionCounterPeriod();
        RefreshDailyMasterRequirementCore(false);
    }

    private void RefreshProductionCounterPeriod(bool forceReload = false)
    {
        ProductModel? model = _model;
        if (model is null || _lifetimeCts.IsCancellationRequested)
            return;
        string batchKey = _lotSequence.HistoryBatchKey;
        if (!forceReload && string.Equals(batchKey, _statisticsBatchKey, StringComparison.Ordinal))
            return;

        Total = Pass = Fail = 0;
        DailyTestCount = 0;
        UpdateDailyLotDisplay();
        AddLog($"PRODUCTION COUNTER {(forceReload ? "RELOAD" : "DATE CHANGED")} batch={batchKey}; đang nạp sản lượng và LOT của ngày được chọn.");
        ScheduleStatisticsLoadForModel(model);
    }

    private void RefreshDailyMasterRequirementCore(bool productRemovalConfirmed)
    {
        if (_model is null || !MasterApproved || IsDeviceFault || IsPersistenceFault ||
            CurrentRuntimeMode != RuntimeMode.Production ||
            IsManualModeActive || IsProbeOwningProductionPresentation() ||
            _masterRequiredFaultCount <= 0 ||
            _masterApprovedProductionDay == MasterSampleCatalog.ProductionDay(DateTime.Now))
            return;

        // Finish an in-flight cycle. Never treat one contact disappearing as full removal.
        if (!productRemovalConfirmed &&
            (!_engine.LastFrameValid || _productDetectedThisCycle ||
             IsProductRemovalPending || _waitForProductRelease || _waitForFaultProductRemoval ||
             Volatile.Read(ref _postContinuityStarted) != 0 ||
             Volatile.Read(ref _wiringFaultHandlingStarted) != 0))
            return;

        _cycleActive = false;
        bool productPresent = !productRemovalConfirmed && _engine.HasProductActivity;
        ResetMasterGateForModel();
        _dailyMasterAwaitingRemoval = productPresent;
        if (productPresent)
        {
            State = "THÁO SẢN PHẨM - CHỜ KIỂM TRA MASTER ĐẦU CA";
            MasterStatus = State;
        }
        AddLog("ĐẦU CA 07:00: yêu cầu kiểm tra MASTER ĐẠT và mẫu NG đã chọn trước sản xuất.");
    }

    private async Task StartAutomaticMasterSequenceAsync()
    {
        if (_model is null || MasterApproved)
            return;

        if (MasterRequiredFaultCount <= 0)
        {
            MasterApproved = true;
            MasterState = MasterSequenceState.Completed;
            MasterStatus = "MASTER DISABLED";
            State = "CHỜ LẮP SẢN PHẨM";
            RaiseMasterState();
            return;
        }

        if (!_board.IsConnected)
        {
            ReportBoardUnavailableForOperatorAction("MasterSequence.NoBoard");
            return;
        }

        _productionSettings.AutoMasterSequence = true;
        _masterSelectedFaultSamples = ProductionConfigService.GetMasterSelectedFaultSamples(_productionSettings, _model);
        _requiredMasterFaultSamples = MasterSampleCatalog.SelectedFaultSamples(_masterSelectedFaultSamples);
        AddLog($"MASTER SELECTED SAMPLES mask={(int)_masterSelectedFaultSamples}: ĐẠT → " +
            string.Join(" → ", _requiredMasterFaultSamples.Select(MasterSampleCatalog.Name)));
        _cycleActive = false;
        _productDetectedThisCycle = false;
        Interlocked.Exchange(ref _productStartSoundPlayed, 0);
        Interlocked.Exchange(ref _resultRecordedThisCycle, 0);
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        _masterGoodVerified = false;
        _masterBadVerified = false;
        _masterFaultCollectionLocked = false;
        _validatedMasterFaultSamples.Clear();
        _masterSampleType = MasterSampleType.WrongWiring;
        _masterRequiredFaultCount = _masterWrongWiringRequiredCount;
        _masterDetectedFaultKeys.Clear();
        _masterDetectedFaultDetails.Clear();
        MasterFaults.Clear();
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _masterEjectStarted, 0);
        Interlocked.Exchange(ref _legacyGoodMasterRecorded, 0);
        Interlocked.Exchange(ref _legacyBadMasterRecorded, 0);
        Interlocked.Exchange(ref _masterBadCollectNotBeforeUtcTicks, 0);
        ResetMasterHistoryTracking();

        _engine.SetFrameProcessingEnabled(true);
        ResetEngineWithoutChangedReentry();
        RefreshFaults();

        MasterState = MasterSequenceState.WaitingGoodMaster;
        State = "KIỂM TRA MASTER PASS";
        MasterStatus = "KIỂM TRA MASTER PASS";
        AddLog("MASTER GOOD START - production gate LOCKED; không cộng LOT/Pass/Fail.");

        await EnsureContinuousProductionScanAsync();
        if (IsDeviceFault)
            return;

        RaiseMasterState();
    }

    private void ProcessMasterEngineChangedOnUi(long generation)
    {
        if (IsDeviceFault || IsPersistenceFault ||
            !IsRuntimeContext(RuntimeMode.Production, generation) || MasterApproved)
            return;
        if (Volatile.Read(ref _masterEjectInProgress) != 0)
            return;
        if (_requiredMasterFaultSamples.Length == 0)
            return;

        if (_dailyMasterAwaitingRemoval)
        {
            if (!_engine.IsConfirmedProductRemoved)
                return;
            _dailyMasterAwaitingRemoval = false;
            ResetMasterProductCycleAfterRemoval();
            State = "LẮP MẪU MASTER ĐẠT ĐẦU CA";
            MasterStatus = "KIỂM TRA MASTER PASS";
            return;
        }

        RefreshFaults();

        // Trong lúc MASTER đang chạy Leak hoặc chờ tháo/lắp lại connector Leak,
        // frame D2XX chỉ dùng để quan sát connector. Không cho frame thiếu tạm thời
        // reset state MASTER hay ghi/eject trước khi Leak PASS.
        ObservePassedMasterWaterProofConnectorRemoval();
        bool unfinishedSampleRemoved = (MasterState is MasterSequenceState.TestingGoodMaster or MasterSequenceState.TestingBadMaster) &&
            IsIncompleteMasterRemovalConfirmed();
        if (Volatile.Read(ref _masterWaterProofSequenceActive) != 0 && !unfinishedSampleRemoved)
            return;

        switch (MasterState)
        {
            case MasterSequenceState.WaitingGoodMaster:
                if (_engine.HasProductActivity || (IsWaterProofEnabledForCurrentModel() &&
                    _engine.LastFrameValid && SelectReadyMasterWaterProofChannel() != 0))
                {
                    _masterValidationProductionDay = MasterSampleCatalog.ProductionDay(DateTime.Now);
                    BeginMasterHistoryCycle(HistoryInspectionType.MasterGood);
                    MasterState = MasterSequenceState.TestingGoodMaster;
                    State = "KIỂM TRA MASTER PASS";
                    MasterStatus = "KIỂM TRA MASTER PASS";
                    AddLog("MASTER GOOD: phát hiện mẫu, bắt đầu kiểm tra tự động.");
                    TryBeginMasterWaterProofOnConnector(generation);
                }
                break;

            case MasterSequenceState.TestingGoodMaster:
                if (IsIncompleteMasterRemovalConfirmed())
                {
                    RecordMasterHistory(HistoryInspectionType.MasterGood, passed: false,
                        CaptureFaultDetails(includeMasterDisplay: false));
                    MarkMasterRemoved();
                    Interlocked.Exchange(ref _masterPostStarted, 0);
                    MasterState = MasterSequenceState.WaitingGoodMaster;
                    SelectedOperationTabIndex = 0;
                    ResetMasterProductCycleAfterRemoval();
                    ResetProductPresentationCycle();
                    RefreshFaults();
                    State = "KIỂM TRA MASTER PASS";
                    MasterStatus = "KIỂM TRA MASTER PASS";
                    AddLog("MASTER GOOD chưa PASS và đã tháo; giữ gate LOCKED, chờ kiểm tra lại.");
                    break;
                }

                if (_engine.HasWiringFault)
                {
                    State = "MASTER PASS - FAIL";
                    MasterStatus = "MẪU MASTER PASS ĐANG CÓ LỖI DÂY - KIỂM TRA / THÁO MẪU";
                    // RefreshFaults drives TESTPOINT for a rejected good sample.
                    // Good master only ejects after a real PASS, never via Product FAIL.
                    if (Interlocked.CompareExchange(ref _masterPostStarted, 1, 0) == 0)
                    {
                        CaptureMasterTestStartedAt();
                        RecordMasterHistory(
                            HistoryInspectionType.MasterGood,
                            passed: false,
                            CaptureFaultDetails());
                        MarkMasterRemovalStarted();
                    }
                    break;
                }

                if (TryBeginMasterWaterProofOnConnector(generation))
                    break;

                if (_engine.ContinuityPassed && AreMasterWaterProofChannelsPassed() &&
                    Interlocked.CompareExchange(ref _masterPostStarted, 1, 0) == 0)
                {
                    CaptureMasterTestStartedAt();
                    _ = ObserveDetachedTaskAsync(CompleteGoodMasterAsync(generation), "CompleteGoodMasterAsync");
                }
                break;

            case MasterSequenceState.EjectingGoodMaster:
                if (IsMasterSampleRemovalConfirmed())
                {
                    MarkMasterRemoved();
                    TransitionToBadMaster();
                }
                break;

            case MasterSequenceState.WaitingBadMaster:
                if (_engine.HasProductActivity)
                {
                    BeginMasterHistoryCycle(HistoryInspectionType.MasterBad);
                    _presentationCycleStarted = true;
                    RaiseCenterPresentation();
                    MasterState = MasterSequenceState.TestingBadMaster;
                    State = SelectedMasterStatus;
                    MasterStatus = State;
                    Interlocked.Exchange(
                        ref _masterBadCollectNotBeforeUtcTicks,
                        DateTime.UtcNow.AddMilliseconds(MasterBadSettleMs).Ticks);
                    AddLog($"MASTER BAD START - cần {MasterRequiredFaultCount} fault dây duy nhất.");
                    _ = ObserveDetachedTaskAsync(CollectMasterFaultsAfterSettleAsync(generation), "CollectMasterFaultsAfterSettleAsync");
                }
                break;

            case MasterSequenceState.TestingBadMaster:
                if (IsIncompleteMasterRemovalConfirmed())
                {
                    RecordMasterHistory(HistoryInspectionType.MasterBad, passed: false,
                        _masterDetectedFaultDetails.Count > 0
                            ? _masterDetectedFaultDetails.Values.ToArray()
                            : CaptureFaultDetails(includeMasterDisplay: false));
                    MarkMasterRemoved();
                    // Full removal ends this sample; never combine faults from different installations.
                    _masterDetectedFaultKeys.Clear();
                    _masterDetectedFaultDetails.Clear();
                    MasterFaults.Clear();
                    Interlocked.Exchange(ref _masterBadCollectNotBeforeUtcTicks, 0);
                    MasterState = MasterSequenceState.WaitingBadMaster;
                    ResetMasterProductCycleAfterRemoval();
                    ResetProductPresentationCycle();
                    RefreshFaults();
                    State = "LẮP SẢN PHẨM";
                    MasterStatus = SelectedMasterStatus;
                    AddLog($"MASTER BAD released khi mới {MasterDetectedFaultCount}/{MasterRequiredFaultCount}; không mở Production.");
                    RaiseMasterState();
                    break;
                }

                CollectCurrentMasterFaults(generation);
                break;

            case MasterSequenceState.EjectingBadMaster:
                if (IsMasterSampleRemovalConfirmed())
                {
                    MarkMasterRemoved();
                    _validatedMasterFaultSamples.Add(_masterSampleType);
                    if (_validatedMasterFaultSamples.Count < _requiredMasterFaultSamples.Length)
                        TransitionToBadMaster();
                    else
                        CompleteMasterValidation();
                }
                break;
        }
    }

    private async Task CollectMasterFaultsAfterSettleAsync(long generation)
    {
        try
        {
            await Task.Delay(MasterBadSettleMs, CurrentCycleToken());
        }
        catch (OperationCanceledException)
        {
            return;
        }

        InvokeUi(() => CollectCurrentMasterFaults(generation));
    }

    private void CollectCurrentMasterFaults(long generation)
    {
        if (IsDeviceFault || IsPersistenceFault || IsProbeOwningProductionPresentation() ||
            !_engine.LastFrameValid || !IsRuntimeContext(RuntimeMode.Production, generation) ||
            MasterApproved ||
            MasterState != MasterSequenceState.TestingBadMaster ||
            _masterFaultCollectionLocked ||
            !_requiredMasterFaultSamples.Contains(_masterSampleType))
        {
            return;
        }

        long notBeforeTicks = Interlocked.Read(ref _masterBadCollectNotBeforeUtcTicks);
        if (notBeforeTicks > 0 && DateTime.UtcNow.Ticks < notBeforeTicks)
            return;

        CaptureMasterTestStartedAt();

        // Use engine classification, never the explanatory Wrong/Short/Open display rows.
        IEnumerable<FaultDetail> evidence = _masterSampleType == MasterSampleType.OpenCircuit
            ? _engine.GetOpenMasterFaults().Select(EnrichFaultDetail)
            : CaptureFaultDetails(includeMasterDisplay: false, masterEvidence: true);
        FaultDetail[] candidates = evidence
            .Where(fault => fault.Type == MasterSampleCatalog.FaultType(_masterSampleType))
            .OrderBy(fault => FaultTypeCatalog.Priority(fault.Type))
            .ThenBy(fault => fault.ExpectedSourceIo ?? fault.ActualSourceIo ?? 0)
            .ThenBy(fault => fault.ExpectedTargetIo ?? fault.ActualTargetIo ?? 0)
            .ToArray();

        // All NG counts describe one live complete frame. Never retain an error
        // that disappeared and combine it with another error from a later frame.
        HashSet<MasterFaultKey> previousKeys = new(_masterDetectedFaultKeys);
        _masterDetectedFaultKeys.Clear();
        _masterDetectedFaultDetails.Clear();
        foreach (FaultDetail fault in candidates)
        {
            MasterFaultKey key = MasterFaultKey.From(fault);
            _masterDetectedFaultKeys.Add(key);
            if (!_masterDetectedFaultDetails.TryGetValue(key, out FaultDetail? existing) ||
                ShouldReplaceMasterFaultDetail(existing, fault))
                _masterDetectedFaultDetails[key] = fault;
        }
        RebuildMasterFaultDisplayRows();
        RefreshFaults();
        if (!previousKeys.SetEquals(_masterDetectedFaultKeys))
            AddLog($"MASTER LIVE FAULTS type={MasterSampleCatalog.Name(_masterSampleType)} detected={MasterDetectedFaultCount}/{MasterRequiredFaultCount} removed={previousKeys.Except(_masterDetectedFaultKeys).Count()}");
        RaiseMasterState();

        if (_masterSampleType == MasterSampleType.OpenCircuit)
        {
            MasterStatus = $"MẪU TUỘT TUÝT / ĐỨT DÂY: KẾT NỐI {NetworkProgress}; THIẾU {MasterDetectedFaultCount}/{MasterRequiredFaultCount}";
            State = MasterStatus;
            // Exact configured count, complete source coverage and clean current
            // topology are required. More missing connections cannot qualify.
            if (_engine.CanConfirmOpenMasterSample(MasterRequiredFaultCount))
            {
                _masterFaultCollectionLocked = true;
                _masterBadVerified = true;
                RaiseMasterState();
                _ = ObserveDetachedTaskAsync(CompleteBadMasterAsync(generation), "CompleteBadMasterAsync");
            }
            return;
        }

        if (candidates.Length == 0)
        {
            MasterStatus = _engine.HasWiringFault
                ? $"CHƯA ĐÚNG MẪU MASTER {MasterSampleCatalog.Name(_masterSampleType)}"
                : $"CHƯA PHÁT HIỆN LỖI MASTER {MasterSampleCatalog.Name(_masterSampleType)}";
            State = MasterStatus;
            return;
        }

        MasterStatus = SelectedMasterStatus;
        State = MasterStatus;
        if (MasterDetectedFaultCount >= MasterRequiredFaultCount)
        {
            _masterFaultCollectionLocked = true;
            _masterBadVerified = true;
            _ = ObserveDetachedTaskAsync(CompleteBadMasterAsync(generation), "CompleteBadMasterAsync");
        }
    }

    /// <summary>
    /// V12.10.1: FaultGrid là vùng hiển thị chính cho cả MasterBad và Production.
    /// MasterBad chỉ đưa các fault đã được HashSet xác nhận unique vào grid; vì vậy
    /// cùng IO/fault lặp 50-100 frame không sinh thêm dòng.
    /// </summary>
    private static bool ShouldReplaceMasterFaultDetail(FaultDetail current, FaultDetail candidate)
    {
        static int Quality(FaultDetail fault)
        {
            int score = 0;
            if (fault.ExpectedSourceIo is int expectedSource && expectedSource > 0) score += 4;
            if (fault.ExpectedTargetIo is int expectedTarget && expectedTarget > 0) score += 4;
            if (fault.ActualSourceIo is int actualSource && actualSource > 0) score += 2;
            if (fault.ActualTargetIo is int actualTarget && actualTarget > 0) score += 2;
            if (!string.IsNullOrWhiteSpace(fault.ConnectorFrom)) score += 1;
            if (!string.IsNullOrWhiteSpace(fault.PinFrom)) score += 1;
            if (!string.IsNullOrWhiteSpace(fault.WireName)) score += 1;

            // Khi cùng một cạnh bị phân loại hai cách, WrongWiring có Expected*
            // hữu ích hơn cho người vận hành so với nhãn Short chung chung.
            if (fault.Type == ProductFaultType.WrongWiring) score += 1;
            return score;
        }

        return Quality(candidate) > Quality(current);
    }

    private void RebuildMasterFaultDisplayRows()
    {
        MasterFaults.Clear();
        int number = 0;
        foreach (FaultDetail detail in _masterDetectedFaultDetails.Values)
        {
            number++;
            MasterFaults.Add(BuildMasterFaultDisplayRow(number, detail));
        }
    }

    private IReadOnlyList<FaultRow> BuildMasterFaultGridRows()
    {
        return _masterDetectedFaultDetails.Values
            .OrderBy(fault => FaultTypeCatalog.Priority(fault.Type))
            .ThenBy(fault => fault.ActualSourceIo ?? fault.ExpectedSourceIo ?? fault.RelatedIos.FirstOrDefault())
            .ThenBy(fault => fault.ActualTargetIo ?? fault.ExpectedTargetIo ?? 0)
            .Select(BuildMasterFaultGridRow)
            .ToArray();
    }

    private FaultRow BuildMasterFaultGridRow(FaultDetail fault)
    {
        int primaryIo = fault.ExpectedSourceIo
            ?? fault.ActualSourceIo
            ?? fault.ExpectedTargetIo
            ?? fault.ActualTargetIo
            ?? fault.RelatedIos.FirstOrDefault();

        PinRecord? pin = primaryIo > 0 ? FindPinByIo(primaryIo) : null;

        string status = fault.Type switch
        {
            ProductFaultType.WrongWiring => "SAI DÂY",
            ProductFaultType.ShortCircuit => "CHẬP MẠCH",
            ProductFaultType.OpenCircuit => "HỞ MẠCH",
            _ => fault.Summary
        };

        FaultKind kind = fault.Type switch
        {
            ProductFaultType.OpenCircuit => FaultKind.Open,
            ProductFaultType.WrongWiring => FaultKind.WrongWiring,
            ProductFaultType.ShortCircuit => FaultKind.Short,
            ProductFaultType.ResistanceOutOfRange => FaultKind.Resistance,
            _ => FaultKind.Info
        };

        return new FaultRow
        {
            Kind = kind,
            IsNetworkStart = kind is FaultKind.WrongWiring or FaultKind.Short,
            ProductFaultType = fault.Type,
            FaultType = FaultTypeCatalog.DisplayName(fault.Type),
            Io = primaryIo,
            ExpectedSourceIo = fault.ExpectedSourceIo,
            ExpectedTargetIo = fault.ExpectedTargetIo,
            ActualSourceIo = fault.ActualSourceIo,
            ActualTargetIo = fault.ActualTargetIo,
            RelatedIos = fault.RelatedIos,
            Connector = pin?.Connector ?? fault.ConnectorFrom,
            Pin = pin?.PinNumber ?? fault.PinFrom,
            WireName = pin?.WireName ?? fault.WireName,
            Splice = pin?.SpliceName ?? string.Empty,
            Section = pin?.Section ?? string.Empty,
            Color = pin?.Color ?? fault.WireColor,
            Status = status
        };
    }

    private MasterFaultDisplayRow BuildMasterFaultDisplayRow(int number, FaultDetail fault)
    {
        string detail = string.Empty;
        string expected = string.Empty;
        string actual = string.Empty;

        if (fault.Type == ProductFaultType.WrongWiring)
        {
            if (fault.ExpectedSourceIo is int es && fault.ExpectedTargetIo is int et)
                expected = $"Tiêu chuẩn: {DescribeIoCompact(es)}  →  {DescribeIoCompact(et)}";
            if (fault.ActualSourceIo is int actualSource && fault.ActualTargetIo is int actualTarget)
                actual = $"Thực tế: {DescribeIoCompact(actualSource)}  →  {DescribeIoCompact(actualTarget)}";
        }
        else
        {
            int[] ios = fault.RelatedIos
                .Concat(new[] { fault.ExpectedSourceIo ?? 0, fault.ExpectedTargetIo ?? 0, fault.ActualSourceIo ?? 0, fault.ActualTargetIo ?? 0 })
                .Where(io => io > 0)
                .Distinct()
                .Take(6)
                .ToArray();

            if (ios.Length > 0)
                detail = string.Join("  ↔  ", ios.Select(DescribeIoCompact));
            else
                detail = fault.Summary;
        }

        return new MasterFaultDisplayRow
        {
            Number = number,
            RequiredCount = MasterRequiredFaultCount,
            Title = FaultTypeCatalog.DisplayName(fault.Type),
            Detail = detail,
            Expected = expected,
            Actual = actual
        };
    }

    private async Task CompleteGoodMasterAsync(long generation)
    {
        if (_model is not ProductModel masterModel ||
            !IsRuntimeContext(RuntimeMode.Production, generation) ||
            MasterState != MasterSequenceState.TestingGoodMaster)
        {
            Interlocked.Exchange(ref _masterPostStarted, 0);
            return;
        }

        CancellationToken ct = CurrentCycleToken();
        string masterCycleId = _masterHistoryCycleId;
        if (!AreMasterWaterProofChannelsPassed())
        {
            Interlocked.Exchange(ref _masterPostStarted, 0);
            return;
        }
        bool ownsEject = false;
        bool resistanceMeasurementCompleted = false;
        try
        {
            Resistance.Clear();
            ResistanceDisplayRows.Clear();
            bool resistancePassed = true;
            DateTime? masterPassAt = null;

            if (IsResistanceEnabledForModel(masterModel))
            {
                PrepareResistanceRows(masterModel);
                SelectedOperationTabIndex = 1;
                State = "KIỂM TRA ĐIỆN TRỞ";
                await EnsureKeysightConnectedAsync();
                _scanSupervisor.Suspend("Resistance");
                List<ResistanceResult> results = await _engine.MeasureResistanceAsync(
                    result => InvokeUi(() =>
                    {
                        if (IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster) &&
                            string.Equals(_masterHistoryCycleId, masterCycleId, StringComparison.Ordinal))
                            UpdateResistanceRows([result]);
                    }),
                    ct);
                resistanceMeasurementCompleted = true;
                if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster) ||
                    !string.Equals(_masterHistoryCycleId, masterCycleId, StringComparison.Ordinal))
                    return;
                UpdateResistanceRows(results);
                resistancePassed = Resistance.Count == ResistanceMeasurementPlan.BuildEnabledSteps(_productionSettings).Count && Resistance.All(item => item.Passed);
            }

            if (!resistancePassed)
            {
                State = "MASTER PASS - FAIL";
                MasterStatus = "MASTER PASS: ĐIỆN TRỞ KHÔNG ĐẠT - KHÔNG MỞ PRODUCTION";
                AddLog("MASTER GOOD FAIL - resistance out of range; không eject tự động.");
                RecordMasterHistory(
                    HistoryInspectionType.MasterGood,
                    passed: false,
                    Resistance
                        .Where(item => !item.Passed)
                        .Select(CreateResistanceFaultDetail)
                        .ToArray());
                MarkMasterRemovalStarted();
                return;
            }

            if (IsWaterProofEnabledForCurrentModel())
            {
                // Resistance stops scanning; reacquire actual connector state
                // before relying on Leak results captured during installation.
                await EnsureProductionScanForWaterProofAsync(ct);
                if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster) ||
                    !string.Equals(masterCycleId, _masterHistoryCycleId, StringComparison.Ordinal)) return;
                ObservePassedMasterWaterProofConnectorRemoval();
                if (!AreMasterWaterProofChannelsPassed())
                {
                    Interlocked.Exchange(ref _masterPostStarted, 0);
                    State = MasterStatus = "KIỂM TRA MASTER PASS";
                    return;
                }
            }

            await WaitForProbeRelayInterlockAsync(ct);
            if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster))
                return;
            if (!_engine.ContinuityPassed || _engine.HasWiringFault)
            {
                State = "MASTER PASS - FAIL";
                MasterStatus = "MASTER PASS MẤT ĐIỀU KIỆN PASS - KIỂM TRA LẠI";
                AddLog("MASTER GOOD FAIL - continuity không còn PASS trước relay.");
                RecordMasterHistory(
                    HistoryInspectionType.MasterGood,
                    passed: false,
                    CaptureFaultDetails());
                MarkMasterRemovalStarted();
                return;
            }

            // MASTER GOOD cũng phải tuân cùng invariants với Product PASS:
            // kết quả phải commit SQLite bền vững TRƯỚC khi pulse JIG. Nếu DB lỗi,
            // mẫu vẫn nằm trên jig và production bị khóa thay vì eject không trace.
            if (!_engine.CanCompletePass(Resistance))
            {
                State = "MASTER PASS - FAIL";
                MasterStatus = "MASTER PASS KHÔNG CÒN ĐỦ ĐIỀU KIỆN - KIỂM TRA LẠI";
                AddLog("MASTER GOOD FAIL - điều kiện PASS đổi trước khi commit History.");
                RecordMasterHistory(
                    HistoryInspectionType.MasterGood,
                    passed: false,
                    CaptureFaultDetails());
                MarkMasterRemovalStarted();
                return;
            }

            masterPassAt = DateTime.Now;
            ShowFinalWaterProofResults();
            RecordMasterHistory(
                HistoryInspectionType.MasterGood,
                passed: true,
                [],
                masterPassAt);
            // Hold this validated sample while persistence and relay work finish;
            // an early removal frame must not reset its state/evidence mid-commit.
            if (Interlocked.CompareExchange(ref _masterEjectInProgress, 1, 0) != 0)
                throw new InvalidOperationException("Một lần mở JIG Master khác đang chạy.");
            ownsEject = true;
            await _masterPersistenceTask;
            if (IsPersistenceFault)
            {
                AddLog("MASTER GOOD: SQLite chưa commit; KHÔNG pulse JIG.");
                return;
            }
            if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster))
                return;

            // CompletePassAsync dừng D2XX scan trước RESET/relay. Báo trước cho
            // ScanSupervisor để watchdog không coi lần dừng có chủ ý này là
            // scan-stopped và chạy recovery song song với MASTER_GOOD_EJECT.
            if (_board.IsConnected && _board.IsScanning)
                await StopScanIntentionallyAsync("MasterGoodPass", ct);

            bool ok = await _engine.CompletePassAsync(
                Resistance,
                onPassStarted: () =>
                {
                    State = "HOÀN THÀNH MẪU MASTER ĐẠT";
                    MasterStatus = State;
                    _sound.PlayTestOk(resistancePassed: IsResistanceEnabledForModel(masterModel));
                },
                markingEnabled: false,
                ct: ct);

            if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster))
                return;

            if (!ok)
            {
                State = "LỖI THỰC THI RELAY MASTER";
                MasterStatus = "MASTER ĐÃ LƯU PASS NHƯNG KHÔNG THỂ MỞ JIG";
                AddLog($"MASTER GOOD RELAY BLOCKED: continuity={_engine.ContinuityPassed}, " +
                    $"resistanceCount={Resistance.Count}, resistancePassed={Resistance.All(result => result.Passed)}, " +
                    $"connected={_board.IsConnected}, scanning={_board.IsScanning}; " +
                    "PASS đã commit; không ghi đè History, giữ Master LOCKED và chờ tháo mẫu.");
                await _board.AllRelaysOffAsync(CancellationToken.None);
                // STOP above suspended the watchdog. A rejected relay sequence must
                // resume real IO frames too, otherwise removal can never release
                // this sample and the UI appears frozen indefinitely.
                MarkMasterRemovalStarted();
                _engine.SetFrameProcessingEnabled(true);
                await StartProductionScanAndVerifyFrameAsync(ct, "MASTER_GOOD_RELAY_BLOCKED_REMOVAL",
                    allowTransportReopen: false);
                return;
            }

            // Chốt trạng thái an toàn trước khi khởi động lại scan Master.
            await _board.AllRelaysOffAsync(CancellationToken.None);

            _masterGoodVerified = true;
            MarkMasterRemovalStarted();
            TryAppendLegacyMasterHistory(goodMaster: true);
            MasterState = MasterSequenceState.EjectingGoodMaster;
            State = "HOÀN THÀNH MẪU MASTER ĐẠT";
            MasterStatus = State;
            AddLog("MASTER GOOD PASS");
            AddLog("MASTER GOOD EJECT - relay JIG theo kiểu đấu máy; không MARKING, không cộng sản lượng.");

            // CompletePass đã STOP/RESET transport. Reset nội bộ không được phát callback
            // EjectingGoodMaster giả; chỉ frame scan thật sau restart mới xác nhận RELEASE.
            ResetEngineWithoutChangedReentry();
            _engine.SetFrameProcessingEnabled(true);
            await StartProductionScanAndVerifyFrameAsync(ct, "MASTER_GOOD_EJECT");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MasterStatus = TesterConnectionNotice.Message;
            AddLog($"LỖI KIỂM TRA MASTER PASS: {ex}");
            EnterDeviceFault(ex, "MasterGood");
        }
        finally
        {
            if (ownsEject)
                FinishMasterEjectSequence(generation);
            // Resistance routing stops scan. Rejected good samples never reach
            // the PASS/eject restart, but still need real frames to detect removal.
            if (resistanceMeasurementCompleted && !ownsEject && !ct.IsCancellationRequested &&
                !IsDeviceFault && !IsPersistenceFault &&
                IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingGoodMaster) &&
                string.Equals(_masterHistoryCycleId, masterCycleId, StringComparison.Ordinal))
            {
                try
                {
                    await StartProductionScanAndVerifyFrameAsync(ct, "MASTER_GOOD_REJECTED_REMOVAL");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    AddLog("MASTER GOOD removal scan cancelled with its sample lifecycle.");
                }
                catch (Exception ex)
                {
                    EnterDeviceFault(ex, "MasterGoodRemovalScan");
                }
            }
            // Giữ latch cho tới khi MASTER GOOD được tháo/nhả. Nếu resistance hoặc
            // continuity không đạt, không được tự đo/lặp PASS liên tục theo từng frame.
            // Nhánh IsProductReleased ở state TestingGoodMaster sẽ reset latch về 0.
            if ((!IsResistanceEnabledForModel(masterModel) && !HasLeakResultRows) ||
                !IsRuntimeContext(RuntimeMode.Production, generation) ||
                !ReferenceEquals(_model, masterModel) ||
                MasterState is not (MasterSequenceState.TestingGoodMaster or MasterSequenceState.EjectingGoodMaster))
                SelectedOperationTabIndex = 0;
            RaiseMasterState();
        }
    }

    private async Task CompleteBadMasterAsync(long generation)
    {
        if (_model is not ProductModel masterModel ||
            !IsRuntimeContext(RuntimeMode.Production, generation) ||
            MasterState != MasterSequenceState.TestingBadMaster)
        {
            return;
        }

        CancellationToken ct = CurrentCycleToken();
        try
        {
            ct.ThrowIfCancellationRequested();
            AddLog($"MASTER NG ELECTRICAL ONLY - mẫu {MasterSampleCatalog.Name(_masterSampleType)}; Leak được kiểm tra ở mẫu đạt.");

            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                !ReferenceEquals(_model, masterModel) ||
                MasterState != MasterSequenceState.TestingBadMaster)
            {
                return;
            }

            RecordMasterHistory(
                HistoryInspectionType.MasterBad,
                passed: true,
                _masterDetectedFaultDetails.Values.ToArray());
            await EjectValidatedBadMasterAsync(generation);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MasterStatus = "LỖI KIỂM TRA MẪU NG - KHÔNG MỞ PRODUCTION";
            State = MasterStatus;
            AddLog($"MASTER BAD ERROR: {ex}");
        }
        finally
        {
            RaiseMasterState();
        }
    }

    private bool IsMasterWaterProofContext(
        ProductModel masterModel,
        long generation,
        MasterSequenceState expectedState) =>
        IsRuntimeContext(RuntimeMode.Production, generation) &&
        !MasterApproved &&
        ReferenceEquals(_model, masterModel) &&
        MasterState == expectedState;

    private bool AreMasterWaterProofChannelsPassed()
    {
        if (!IsWaterProofEnabledForCurrentModel()) return true;
        int required = RequiredWaterProofChannelMask();
        return required != 0 && (Volatile.Read(ref _masterWaterProofPassedChannelsMask) & required) == required;
    }

    private int SelectReadyMasterWaterProofChannel()
    {
        return SelectReadyWaterProofGroup(Volatile.Read(ref _masterWaterProofPassedChannelsMask));
    }

    private void ObservePassedMasterWaterProofConnectorRemoval()
    {
        if (MasterApproved || MasterState != MasterSequenceState.TestingGoodMaster ||
            !IsWaterProofEnabledForCurrentModel() || !_engine.LastFrameValid ||
            Volatile.Read(ref _probeSessionActive) != 0 || Volatile.Read(ref _inlineProbeContactIo) != 0) return;
        int passed = Volatile.Read(ref _masterWaterProofPassedChannelsMask);
        int removed = Enumerable.Range(1, 3).Where(channel =>
            _waterProofProfile.IsChannelEnabled(channel) && (passed & (1 << (channel - 1))) != 0 &&
            IsWaterProofConnectorTriggerDisconnected(_waterProofProfile.ConnectorForChannel(channel)))
            .Aggregate(0, (mask, channel) => mask | (1 << (channel - 1)));
        if (removed == 0) return;
        Interlocked.Exchange(ref _masterWaterProofPassedChannelsMask, 0);
        AddLog($"[MASTER GOOD-LEAK] Connector đã tháo; cần Leak lại các kênh mask={removed}.");
    }

    private bool TryBeginMasterWaterProofOnConnector(long generation)
    {
        if (_model is not ProductModel model || !IsMasterWaterProofContext(model, generation, MasterSequenceState.TestingGoodMaster) ||
            !IsWaterProofEnabledForCurrentModel() || Volatile.Read(ref _masterPostStarted) != 0 ||
            !_engine.LastFrameValid || _engine.HasWiringFault || _engine.HasContactInstability ||
            IsProbeOwningProductionPresentation()) return false;
        if (Volatile.Read(ref _masterWaterProofSequenceActive) != 0 || Volatile.Read(ref _waterProofRunning) != 0 ||
            _waterProofStage == WaterProofStage.Error) return true;

        if (_waterProofProfile.EnabledChannelCount == 0 ||
            Enumerable.Range(1, 3).Where(_waterProofProfile.IsChannelEnabled).Any(channel =>
                !_engine.TryGetLeakConnectorTriggerState(_waterProofProfile.ConnectorForChannel(channel), out _, out _)))
        {
            State = MasterStatus = "MASTER GOOD - CẤU HÌNH TEST LEAK KHÔNG HỢP LỆ";
            SetWaterProofStage(WaterProofStage.Error, "KIỂM TRA CẤU HÌNH CONNECTOR LEAK", "ERROR");
            AddLog("[MASTER GOOD-LEAK] Cần chọn kênh và connector có RET/RT/SEAL hoặc cặp IO liên connector đúng THT.");
            return true;
        }
        int channel = SelectReadyMasterWaterProofChannel();
        if (channel == 0) return false;
        WaterProofModelSettings profile = _waterProofProfile.Clone();
        CaptureMasterTestStartedAt();
        AddLog($"[MASTER GOOD-LEAK] Đã lắp đủ connector; chạy chung {profile.EnabledChannelCount} kênh Leak trước khi thông mạch đầy đủ.");
        _ = ObserveDetachedTaskAsync(RunEarlyMasterWaterProofAsync(model, generation, _masterHistoryCycleId, profile), "RunEarlyMasterWaterProofAsync");
        return true;
    }

    private async Task RunEarlyMasterWaterProofAsync(
        ProductModel model, long generation, string cycleId, WaterProofModelSettings profile)
    {
        CancellationToken ct = CurrentCycleToken();
        bool CurrentSample() => IsMasterWaterProofContext(model, generation, MasterSequenceState.TestingGoodMaster) &&
            string.Equals(cycleId, _masterHistoryCycleId, StringComparison.Ordinal);
        try
        {
            bool passed = await RunMasterWaterProofUntilPassAsync(model, generation,
                MasterSequenceState.TestingGoodMaster, "MASTER GOOD", ct, profile);
            if (!passed || ct.IsCancellationRequested || !CurrentSample()) return;
            int passedMask = _lastWaterProofMeasurements.Where(item => item.Enabled && item.Passed &&
                profile.IsChannelEnabled(item.Channel) && HasWaterProofConnectorTrigger(profile.ConnectorForChannel(item.Channel)))
                .Aggregate(0, (mask, item) => mask | (1 << (item.Channel - 1)));
            Interlocked.Exchange(ref _masterWaterProofPassedChannelsMask,
                (passedMask & RequiredWaterProofChannelMask()) == RequiredWaterProofChannelMask() ? passedMask : 0);
            State = MasterStatus = "KIỂM TRA MASTER PASS";
            AddLog("[MASTER GOOD-LEAK] Kênh đã PASS; tiếp tục lắp các connector còn lại, vẫn khóa xác nhận mẫu.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !CurrentSample())
        {
            AddLog("[MASTER GOOD-LEAK] Hủy lượt Leak của mẫu cũ.");
        }
        catch (Exception ex)
        {
            if (CurrentSample())
            {
                State = MasterStatus = "MASTER GOOD - LỖI KIỂM TRA LEAK";
                SetWaterProofStage(WaterProofStage.Error, "LỖI KIỂM TRA LEAK", "ERROR");
                AddLog($"[MASTER GOOD-LEAK] ERROR: {ex}");
                if (!_board.IsConnected) EnterDeviceFault(ex, "MasterGoodEarlyLeak");
            }
        }
        finally
        {
            // A removed sample may have released this COM run after the next
            // installation already arrived. Revisit the current sample once;
            // the model/generation and the single COM gate still own ordering.
            if (!ct.IsCancellationRequested && !IsDeviceFault && !IsPersistenceFault &&
                IsRuntimeContext(RuntimeMode.Production, generation) && ReferenceEquals(_model, model) && !MasterApproved &&
                (MasterState is MasterSequenceState.WaitingGoodMaster or MasterSequenceState.TestingGoodMaster))
                await InvokeUiAsync(() => ProcessMasterEngineChangedOnUi(generation));
        }
    }

    private async Task<bool> RunMasterWaterProofUntilPassAsync(
        ProductModel masterModel,
        long generation,
        MasterSequenceState expectedState,
        string masterLabel,
        CancellationToken ct,
        WaterProofModelSettings? runProfile = null)
    {
        if (!IsWaterProofEnabledForCurrentModel())
        {
            AddLog($"[{masterLabel}-LEAK] Model không bật TEST LEAK; không yêu cầu máy Leak.");
            return true;
        }

        if (Interlocked.CompareExchange(ref _masterWaterProofSequenceActive, 1, 0) != 0)
            throw new InvalidOperationException("Một chu trình Leak MASTER khác đang chạy.");

        string cycleId = _masterHistoryCycleId;
        try
        {
            bool CurrentSample() => IsMasterWaterProofContext(masterModel, generation, expectedState) &&
                string.Equals(cycleId, _masterHistoryCycleId, StringComparison.Ordinal) &&
                !_engine.IsConfirmedProductRemoved;
            string[] connectorIds = ConfiguredWaterProofConnectorIds(runProfile);
            string connectorGateError = string.Empty;
            if (connectorIds.Length == 0 ||
                !TryValidateWaterProofConnectorGate(masterModel, out connectorGateError, runProfile))
            {
                string error = connectorIds.Length == 0
                    ? "Chưa cấu hình connector Leak cho MASTER."
                    : connectorGateError;
                State = $"{masterLabel} - CẤU HÌNH TEST LEAK KHÔNG HỢP LỆ";
                MasterStatus = State;
                AddLog($"[{masterLabel}-LEAK] CONFIG ERROR: {error}");
                await InvokeUiAsync(() => LocalizedMessageBox.Show(TestViewLanguage,
                    ResolveOperatorDialogOwner(),
                    error,
                    "CẤU HÌNH TEST LEAK MASTER KHÔNG HỢP LỆ",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning));
                return false;
            }

            int attempt = 0;
            while (CurrentSample())
            {
                ct.ThrowIfCancellationRequested();
                attempt++;
                if (runProfile is null) ResetWaterProofDisplay();
                State = attempt == 1
                    ? $"{masterLabel} - ĐANG TEST LEAK"
                    : $"{masterLabel} - ĐANG TEST LEAK LẠI LẦN {attempt - 1}";
                MasterStatus = State;
                AddLog($"[{masterLabel}-LEAK] START attempt={attempt}; bắt buộc PASS trước khi xác nhận MASTER.");

                await EnsureProductionScanForWaterProofAsync(ct);
                if (!CurrentSample()) return false;
                bool passed = await RunAutomaticWaterProofAsync(
                    masterModel,
                    generation,
                    ct,
                    masterValidation: true,
                    masterLabel: masterLabel,
                    runProfile: runProfile);
                // Device-error dialogs can yield while the sample is removed.
                // A stale completion must not change the new sample or arm retry.
                ct.ThrowIfCancellationRequested();
                if (!CurrentSample()) return false;
                if (passed)
                {
                    AddLog($"[{masterLabel}-LEAK] PASS attempt={attempt}; tiếp tục xác nhận MASTER.");
                    return true;
                }

                if (_waterProofStage == WaterProofStage.Error)
                {
                    State = $"{masterLabel} - LỖI THIẾT BỊ LEAK - KHÔNG MỞ PRODUCTION";
                    MasterStatus = State;
                    return false;
                }

                string[] retryConnectorIds = connectorIds;
                State = $"{masterLabel} - THÁO CONNECTOR LEAK {string.Join(", ", retryConnectorIds)}";
                MasterStatus = State;
                AddLog($"[{masterLabel}-LEAK] FAIL attempt={attempt}; tháo/lắp bất kỳ connector Leak đã cấu hình để đo lại toàn bộ kênh.");
                await StartProductionScanAndVerifyFrameAsync(ct, $"{masterLabel.Replace(' ', '_')}_LEAK_RETRY");
                if (!CurrentSample()) return false;

                while (CurrentSample() &&
                       !retryConnectorIds.Any(IsWaterProofConnectorTriggerDisconnected))
                {
                    // No retry edge was requested: a fully fitted sample is a
                    // final Master rejection, never a production counter/relay.
                    if (_engine.LastFrameValid && _engine.ContinuityPassed && !_engine.HasWiringFault)
                    {
                        if (Interlocked.CompareExchange(ref _masterPostStarted, 1, 0) == 0)
                        {
                            RecordMasterHistory(HistoryInspectionType.MasterGood, passed: false, CaptureFaultDetails());
                            MarkMasterRemovalStarted();
                        }
                        State = MasterStatus = $"{masterLabel} - FAIL LEAK - THÁO MẪU";
                        AddLog($"[{masterLabel}-LEAK] Đã chốt FAIL Leak khi thông mạch đầy đủ; giữ khóa production, chờ tháo mẫu.");
                        return false;
                    }
                    await Task.Delay(50, ct);
                }

                if (!CurrentSample())
                    return false;

                State = $"{masterLabel} - LẮP LẠI CONNECTOR LEAK {string.Join(", ", retryConnectorIds)}";
                MasterStatus = State;
                while (CurrentSample() &&
                       !connectorIds.All(HasWaterProofConnectorTrigger))
                {
                    await Task.Delay(50, ct);
                }
            }

            return false;
        }
        finally
        {
            if (IsRuntimeContext(RuntimeMode.Production, generation) && ReferenceEquals(_model, masterModel) &&
                string.Equals(cycleId, _masterHistoryCycleId, StringComparison.Ordinal))
                Interlocked.Exchange(ref _masterWaterProofSequenceActive, 0);
        }
    }

    private void ResetMasterSampleRemovalObservation()
    {
        Interlocked.Exchange(ref _masterRemovalClearFrames, 0);
        Interlocked.Exchange(ref _masterRemovalLastFrameSequence, -1);
        Interlocked.Exchange(ref _masterRemovalLastScanGeneration, -1);
        Interlocked.Exchange(ref _masterRemovalConfirmed, 0);
    }

    private void ObserveMasterSampleRemovalFrame(ScanFrame frame, long generation)
    {
        MasterSequenceState removalState = MasterState;
        if (IsDeviceFault || IsPersistenceFault || MasterApproved ||
            !IsRuntimeContext(RuntimeMode.Production, generation) ||
            Volatile.Read(ref _removalMonitoringFromMain) != 0 ||
            Volatile.Read(ref _masterEjectInProgress) != 0 ||
            Volatile.Read(ref _masterRemovalConfirmed) != 0 ||
            removalState is not (MasterSequenceState.TestingGoodMaster or MasterSequenceState.TestingBadMaster or
                MasterSequenceState.EjectingGoodMaster or MasterSequenceState.EjectingBadMaster) ||
            _model is not ProductModel masterModel ||
            frame.Mode != BoardScanMode.Production || !frame.Complete ||
            frame.UnknownBytes != 0 || !frame.TerminatorKnown || !_engine.LastFrameValid)
        {
            return;
        }

        // Count accepted frames on the serialized board worker. Identical empty
        // frames need not raise Changed, and Dispatcher coalescing must not lose
        // the second clear frame after the Master JIG has returned to OFF.
        ProductionElectricalSnapshot electrical = _engine.GetProductionElectricalSnapshot();
        if (electrical.FrameSequence != frame.Sequence ||
            electrical.ScanGeneration != frame.ScanGeneration)
            return;

        if (frame.ScanGeneration != Volatile.Read(ref _masterRemovalLastScanGeneration))
        {
            Interlocked.Exchange(ref _masterRemovalClearFrames, 0);
            Interlocked.Exchange(ref _masterRemovalLastFrameSequence, -1);
            Interlocked.Exchange(ref _masterRemovalLastScanGeneration, frame.ScanGeneration);
        }
        if (frame.Sequence <= Volatile.Read(ref _masterRemovalLastFrameSequence))
            return;
        Interlocked.Exchange(ref _masterRemovalLastFrameSequence, frame.Sequence);

        if (!_engine.IsFaultConnectionReleased)
        {
            Interlocked.Exchange(ref _masterRemovalClearFrames, 0);
            return;
        }

        int clearFrames = Interlocked.Increment(ref _masterRemovalClearFrames);
        if (clearFrames < ProductReleaseConfirmationFrames ||
            Interlocked.CompareExchange(ref _masterRemovalConfirmed, 1, 0) != 0)
            return;

        string masterCycleId = _masterHistoryCycleId;
        AsyncFileLogService.Current.Performance(
            $"MASTER_REMOVAL_CONFIRMED state={removalState} seq={frame.Sequence} " +
            $"generation={frame.ScanGeneration} source=FRAME_STREAM");
        InvokeUi(() =>
        {
            if (IsMasterWaterProofContext(masterModel, generation, removalState) &&
                string.Equals(_masterHistoryCycleId, masterCycleId, StringComparison.Ordinal))
                ProcessMasterEngineChangedOnUi(generation);
        });
    }

    private bool IsMasterSampleRemovalConfirmed() =>
        Volatile.Read(ref _masterEjectInProgress) == 0 &&
        Volatile.Read(ref _masterRemovalConfirmed) != 0;

    private bool IsIncompleteMasterRemovalConfirmed() =>
        Volatile.Read(ref _masterRemovalConfirmed) != 0 ||
        (_engine.IsConfirmedProductRemoved && _engine.IsFaultConnectionReleased);

    private void FinishMasterEjectSequence(long generation)
    {
        Interlocked.Exchange(ref _masterEjectInProgress, 0);
        // A confirmed removal may arrive while START_SCAN verification still
        // holds the eject owner. Revisit its latch even if later empty frames
        // no longer produce an engine Changed event.
        if (Volatile.Read(ref _masterRemovalConfirmed) != 0)
            InvokeUi(() => ProcessMasterEngineChangedOnUi(generation));
    }

    private void ResetMasterProductCycleAfterRemoval()
    {
        // A scan/routing reset preserves CLIP qualification within one sample.
        // Confirmed removal starts a new physical sample, like production.
        AdvanceProductionUiCycleEpoch();
        ResetEngineWithoutChangedReentry(resetProductCycle: true);
        ResetMasterSampleRemovalObservation();
        ResetMasterHistoryTracking();
        Interlocked.Exchange(ref _masterWaterProofSequenceActive, 0);
        Interlocked.Exchange(ref _masterWaterProofPassedChannelsMask, 0);
        _lastWaterProofMeasurements = [];
        FinalWaterProofRows.Clear();
        ResetWaterProofDisplay();
    }

    private void TransitionToBadMaster()
    {
        if (!_masterGoodVerified || MasterApproved)
            return;
        SelectedOperationTabIndex = 0;
        MasterSampleType[] remaining = _requiredMasterFaultSamples
            .Where(type => !_validatedMasterFaultSamples.Contains(type)).ToArray();
        if (remaining.Length == 0)
        {
            CompleteMasterValidation();
            return;
        }
        _masterSampleType = remaining[0];
        _masterRequiredFaultCount = _masterSampleType switch
        {
            MasterSampleType.WrongWiring => _masterWrongWiringRequiredCount,
            MasterSampleType.OpenCircuit => _masterOpenRequiredCount,
            _ => 1
        };

        // Đổi state trước khi reset để tuyệt đối không thể tái nhập
        // EjectingGoodMaster -> TransitionToBadMaster -> Reset -> Changed -> ...
        MasterState = MasterSequenceState.WaitingBadMaster;
        ResetMasterProductCycleAfterRemoval();
        _masterDetectedFaultKeys.Clear();
        _masterDetectedFaultDetails.Clear();
        MasterFaults.Clear();
        _masterFaultCollectionLocked = false;
        _masterBadVerified = false;
        Interlocked.Exchange(ref _masterEjectStarted, 0);
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _legacyBadMasterRecorded, 0);
        Interlocked.Exchange(ref _masterBadCollectNotBeforeUtcTicks, 0);

        ResetProductPresentationCycle();
        RefreshFaults();
        State = "LẮP SẢN PHẨM";
        MasterStatus = SelectedMasterStatus;
        AddLog($"MASTER đã tháo hoàn toàn. Yêu cầu mẫu {MasterSampleCatalog.Name(_masterSampleType)}; {MasterRequiredFaultCount} điểm lỗi.");
        RaiseMasterState();
    }

    private async Task EjectValidatedBadMasterAsync(long generation)
    {
        if (_model is not ProductModel masterModel ||
            !IsRuntimeContext(RuntimeMode.Production, generation) ||
            MasterDetectedFaultCount < MasterRequiredFaultCount ||
            Interlocked.CompareExchange(ref _masterEjectStarted, 1, 0) != 0)
        {
            return;
        }

        CancellationToken ct = CurrentCycleToken();
        bool ownsEject = false;
        try
        {
            // MASTER BAD N/N phải được commit trước khi mở JIG. Nếu SQLite lỗi,
            // giữ mẫu tại jig để không mất traceability.
            if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingBadMaster))
                return;
            if (Interlocked.CompareExchange(ref _masterEjectInProgress, 1, 0) != 0)
                throw new InvalidOperationException("Một lần mở JIG Master khác đang chạy.");
            ownsEject = true;
            await _masterPersistenceTask;
            if (IsPersistenceFault)
            {
                AddLog("MASTER BAD: SQLite chưa commit; KHÔNG pulse JIG.");
                return;
            }
            if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.TestingBadMaster))
                return;

            _masterFaultCollectionLocked = true;
            MasterState = MasterSequenceState.EjectingBadMaster;
            State = "HOÀN THÀNH MẪU MASTER LỖI";
            MasterStatus = State;
            _sound.SetWiringFaultAlarm(false);
            AddLog($"MASTER BAD PASS - đủ {MasterDetectedFaultCount}/{MasterRequiredFaultCount} fault duy nhất.");

            // MASTER BAD fault là EXPECTED evidence: chỉ eject JIG sau N/N, không dùng Product FAIL behavior.
            await _engine.EjectMasterSampleAsync(ct);
            if (!IsMasterWaterProofContext(masterModel, generation, MasterSequenceState.EjectingBadMaster))
                return;
            AddLog($"MASTER JIG SAFE-OFF - mẫu {MasterSampleCatalog.Name(_masterSampleType)}; chờ 2 frame tháo hoàn toàn.");
            MarkMasterRemovalStarted();
            TryAppendLegacyMasterHistory(goodMaster: false);
            AddLog($"MASTER BAD EJECT - mẫu {MasterSampleCatalog.Name(_masterSampleType)}, relay JIG theo kiểu đấu máy; không tăng FAIL/LOT.");

            // Chờ frame thật xác nhận MASTER BAD đã rời jig; Reset không được
            // tự phát Changed và hoàn tất Master Gate ngay trong cùng call stack.
            ResetEngineWithoutChangedReentry();
            _engine.SetFrameProcessingEnabled(true);
            await StartProductionScanAndVerifyFrameAsync(ct, "MASTER_BAD_EJECT");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MasterStatus = TesterConnectionNotice.Message;
            AddLog($"LỖI EJECT MASTER: {ex}");
            Interlocked.Exchange(ref _masterEjectStarted, 0);
            EnterDeviceFault(ex, "MasterBad");
        }
        finally
        {
            if (ownsEject)
                FinishMasterEjectSequence(generation);
            RaiseMasterState();
        }
    }

    private void BeginMasterHistoryCycle(string inspectionType)
    {
        ResetMasterSampleRemovalObservation();
        SelectedOperationTabIndex = 0;
        DateTime now = DateTime.Now;
        _masterInstallStartedAt = now;
        _masterTestStartedAt = null;
        _masterRemovalStartedAt = null;
        _masterHistoryCycleId = Guid.NewGuid().ToString("N");
        _masterHistoryInspectionType = inspectionType;
        _masterRecordedHistoryStore = null;

        if (inspectionType == HistoryInspectionType.MasterBad)
        {
            Resistance.Clear();
            ResistanceDisplayRows.Clear();
        }

        _lastWaterProofMeasurements = [];
        Interlocked.Exchange(ref _masterWaterProofPassedChannelsMask, 0);
        if (inspectionType == HistoryInspectionType.MasterGood) ResetWaterProofDisplay();
    }

    private void ResetMasterHistoryTracking()
    {
        _masterInstallStartedAt = null;
        _masterTestStartedAt = null;
        _masterRemovalStartedAt = null;
        _masterHistoryCycleId = string.Empty;
        _masterHistoryInspectionType = string.Empty;
        _masterRecordedHistoryStore = null;
    }

    private void CaptureMasterTestStartedAt()
    {
        DateTime now = DateTime.Now;
        _masterInstallStartedAt ??= now;
        _masterTestStartedAt ??= now < _masterInstallStartedAt.Value
            ? _masterInstallStartedAt.Value
            : now;
    }

    private void RecordMasterHistory(
        string inspectionType,
        bool passed,
        IReadOnlyList<FaultDetail> faults,
        DateTime? resultAtOverride = null)
    {
        ProductModel? model = _model;
        if (model is null ||
            !string.Equals(_masterHistoryInspectionType, inspectionType, StringComparison.Ordinal) ||
            _masterRecordedHistoryStore is not null)
        {
            return;
        }

        DateTime resultAt = resultAtOverride ?? DateTime.Now;
        DateTime installStarted = _masterInstallStartedAt ?? resultAt;
        DateTime testStarted = _masterTestStartedAt ?? resultAt;
        if (testStarted < installStarted || testStarted > resultAt)
            testStarted = resultAt;

        string cycleId = string.IsNullOrWhiteSpace(_masterHistoryCycleId)
            ? Guid.NewGuid().ToString("N")
            : _masterHistoryCycleId;
        FaultDetail[] faultSnapshot = faults
            .OrderBy(fault => FaultTypeCatalog.Priority(fault.Type))
            .ToArray();
        FaultDetail? primaryFault = faultSnapshot.FirstOrDefault();
        CustomerFaultDisplay? customerFault = primaryFault is null
            ? null
            : FaultDisplayFormatter.FormatCustomer(primaryFault);
        string resistanceText = string.Join(
            "; ",
            Resistance.Select(item => $"{item.Name}={item.Display}({item.ResultText})"));

        var history = new TestHistoryRecord
        {
            Started = installStarted,
            Finished = resultAt,
            InstallStartedAt = installStarted,
            TestStartedAt = testStarted,
            ResultAt = resultAt,
            InspectionType = inspectionType,
            PartName = model.ProductName,
            PartNumber = model.PartNumber,
            VehicleType = model.VehicleType,
            Eco = model.Eco,
            Nco = model.Nco,
            Alc = model.Alc,
            LotNo = 0,
            ProductionCounter = 0,
            Result = inspectionType switch
            {
                HistoryInspectionType.MasterGood when passed => "MASTER_GOOD_PASS",
                HistoryInspectionType.MasterGood => "MASTER_GOOD_FAIL",
                HistoryInspectionType.MasterBad when passed => "MASTER_BAD_CONFIRMED",
                _ => "MASTER_BAD_FAIL"
            },
            Passed = passed,
            ModelName = model.ModelName,
            ModelFile = model.SourcePath,
            HtdrvName = ProgramIdentityService.BuildHtdrvName(),
            LotText = _productionSettings.Lot,
            InspectionTrace = $"{resultAt:HH:mm:ss} 회로검사:{(
                inspectionType == HistoryInspectionType.MasterBad
                    ? (passed ? "FAIL" : "PASS")
                    : (passed || (_engine.ContinuityPassed &&
                        faultSnapshot.Any(fault => fault.Type == ProductFaultType.WaterProofLeak)) ? "PASS" : "FAIL"))}",
            OpenCount = faultSnapshot.Count(fault => fault.Type == ProductFaultType.OpenCircuit),
            WrongCount = faultSnapshot.Count(fault => fault.Type == ProductFaultType.WrongWiring),
            ShortCount = faultSnapshot.Count(fault => fault.Type == ProductFaultType.ShortCircuit),
            Resistance = resistanceText,
            DeviceName = _productionSettings.DeviceName,
            DeviceNumber = _productionSettings.DeviceNumber,
            OperatorCompany = _productionSettings.OperatorCompany,
            ProductionLine = _productionSettings.ProductionLine,
            FaultType = customerFault?.FaultType ?? string.Empty,
            FaultCode = primaryFault?.Code ?? string.Empty,
            ExpectedSourceIo = primaryFault?.ExpectedSourceIo,
            ExpectedTargetIo = primaryFault?.ExpectedTargetIo,
            ActualSourceIo = primaryFault?.ActualSourceIo,
            ActualTargetIo = primaryFault?.ActualTargetIo,
            FaultDetailsJson = System.Text.Json.JsonSerializer.Serialize(faultSnapshot),
            FaultSummary = customerFault is null
                ? string.Empty
                : FaultDisplayFormatter.CustomerSummary(customerFault),
            MeasuredResistance = primaryFault?.MeasuredResistance,
            ResistanceMin = primaryFault?.ResistanceMin,
            ResistanceMax = primaryFault?.ResistanceMax,
            CycleId = cycleId,
            PrintStatus = LabelPrintStatus.NotRequested.ToString()
        };
        history.InspectionTrace += " | " + MasterSampleCatalog.AuditTrace(
            inspectionType == HistoryInspectionType.MasterGood, _masterSampleType,
            MasterRequiredFaultCount, MasterDetectedFaultCount, passed,
            _masterValidationProductionDay, _masterValidationSessionId);
        history.InspectionTrace += " | MẪU YÊU CẦU: ĐẠT → " +
            string.Join(" → ", _requiredMasterFaultSamples.Select(MasterSampleCatalog.Name));
        if (inspectionType == HistoryInspectionType.MasterBad && _masterSampleType == MasterSampleType.OpenCircuit)
            history.InspectionTrace += $" | KẾT NỐI {_masterOpenExpectedTotal}/{Math.Max(0, _masterOpenExpectedTotal - MasterDetectedFaultCount)}";

        TestHistoryStore store;
        try
        {
            store = HistoryStore;
        }
        catch (Exception ex)
        {
            // Schema/SQLite là lỗi persistence, không phải mất kết nối bo.
            _masterPersistenceTask = HandlePersistenceFaultAsync(
                ex,
                $"Master.{inspectionType}.OpenStore",
                productMayBePresent: true,
                stopScan: true);
            return;
        }

        _masterRecordedHistoryStore = store;
        _masterHistoryCycleId = cycleId;
        ProductionResultCommitRequest request = ProductionResultCommitRequest.Capture(
            history,
            model,
            _productionSettings,
            faultSnapshot,
            Resistance.ToArray(),
            IsWaterProofEnabledForCurrentModel() ? _lastWaterProofMeasurements : null,
            ProgramIdentityService.VersionText);
        _masterPersistenceTask = PersistMasterHistoryAsync(request, inspectionType, cycleId);
    }

    private async Task PersistMasterHistoryAsync(
        ProductionResultCommitRequest request,
        string inspectionType,
        string cycleId)
    {
        try
        {
            await ProductionPersistence.CommitTestResultAsync(request, _lifetimeToken);
            AddLog(
                $"History: {inspectionType} cycle {cycleId} đã commit SQLite; " +
                "không tăng LOT/sản lượng/Probe counter.");
        }
        catch (Exception ex)
        {
            AddLog($"LỖI LƯU DỮ LIỆU MASTER {inspectionType}: {ex.Message}");
            await HandlePersistenceFaultAsync(
                ex,
                $"Master.{inspectionType}",
                productMayBePresent: true,
                stopScan: true);
        }
    }

    private void MarkMasterRemovalStarted()
    {
        DateTime removalStarted = _masterRemovalStartedAt ?? DateTime.Now;
        _masterRemovalStartedAt = removalStarted;
        UpdateMasterRemovalHistory(removalStarted, null);
    }

    private void MarkMasterRemoved()
    {
        if (_masterRecordedHistoryStore is null || string.IsNullOrWhiteSpace(_masterHistoryCycleId))
            return;

        DateTime removedAt = DateTime.Now;
        DateTime removalStarted = _masterRemovalStartedAt ?? removedAt;
        _masterRemovalStartedAt = removalStarted;
        UpdateMasterRemovalHistory(removalStarted, removedAt);
    }

    private void UpdateMasterRemovalHistory(DateTime removalStarted, DateTime? removedAt)
    {
        TestHistoryStore? store = _masterRecordedHistoryStore;
        string cycleId = _masterHistoryCycleId;
        if (store is null || string.IsNullOrWhiteSpace(cycleId))
            return;

        _masterPersistenceTask = UpdateMasterRemovalHistoryAsync(
            cycleId, removalStarted, removedAt);
    }

    private async Task UpdateMasterRemovalHistoryAsync(
        string cycleId,
        DateTime removalStarted,
        DateTime? removedAt)
    {
        long timestamp = Stopwatch.GetTimestamp();
        try
        {
            if (await ProductionPersistence.UpdateRemovalTimingAsync(
                    cycleId, removalStarted, removedAt, _lifetimeToken))
            {
                double durationMs = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
                AsyncFileLogService.Current.Performance(
                    $"HISTORY_MASTER_REMOVAL cycle={cycleId} complete={removedAt.HasValue} db_ms={durationMs:0.###}");
            }
        }
        catch (Exception ex)
        {
            AddLog($"Không thể cập nhật thời gian tháo MASTER cycle {cycleId}: {ex.Message}");
        }
    }

    private void TryAppendLegacyMasterHistory(bool goodMaster)
    {
        ProductModel? model = _model;
        if (model is null)
            return;

        bool reserved = goodMaster
            ? Interlocked.CompareExchange(ref _legacyGoodMasterRecorded, 1, 0) == 0
            : Interlocked.CompareExchange(ref _legacyBadMasterRecorded, 1, 0) == 0;
        if (!reserved)
            return;

        Task databaseCommit = _masterPersistenceTask;
        _masterPersistenceTask = AppendLegacyMasterHistoryAsync(
            databaseCommit, model, goodMaster);
    }

    private async Task AppendLegacyMasterHistoryAsync(
        Task databaseCommit,
        ProductModel model,
        bool goodMaster)
    {
        try
        {
            await databaseCommit;
            ProbeCounterSnapshot counter = await ProductionPersistence.GetProbeCounterAsync(
                PartIdentitySnapshot.Capture(model),
                ProbeReplacementThreshold,
                _lifetimeToken);
            string path = await Task.Run(() => _legacyHistory.AppendMaster(
                model,
                DateTime.Now,
                counter.Counter,
                goodMaster), _lifetimeToken);
            AddLog(
                $"PHT HISTORY: {(goodMaster ? "MASTER GOOD" : "MASTER BAD")} " +
                $"đã append sau SQLite commit vào {path}; counter không tăng.");
        }
        catch (Exception ex)
        {
            if (goodMaster)
                Interlocked.Exchange(ref _legacyGoodMasterRecorded, 0);
            else
                Interlocked.Exchange(ref _legacyBadMasterRecorded, 0);
            AddLog($"LEGACY_EXPORT_FAILED MASTER: {ex.Message}");
        }
    }

    private void CompleteMasterValidation()
    {
        if (Volatile.Read(ref _masterEjectInProgress) != 0 ||
            IsPersistenceFault || IsDeviceFault || _masterRecordedHistoryStore is null)
            return;
        if (_masterValidationProductionDay != MasterSampleCatalog.ProductionDay(DateTime.Now))
        {
            _cycleActive = false;
            ResetMasterGateForModel();
            AddLog("MASTER kết thúc sau mốc 07:00 của ngày mới; yêu cầu kiểm tra lại mẫu đầu ca.");
            return;
        }
        if (!_masterGoodVerified || !_masterBadVerified || MasterDetectedFaultCount < MasterRequiredFaultCount ||
            _requiredMasterFaultSamples.Length == 0 || !_requiredMasterFaultSamples.All(_validatedMasterFaultSamples.Contains))
            return;

        MasterApproved = true;
        _masterApprovedProductionDay = _masterValidationProductionDay;
        MasterState = MasterSequenceState.Completed;
        _masterFaultCollectionLocked = true;
        _cycleActive = true;
        SetProductionPhase(ProductionPhase.Continuity);
        _productDetectedThisCycle = false;
        Interlocked.Exchange(ref _resultRecordedThisCycle, 0);
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _masterPostStarted, 0);
        Interlocked.Exchange(ref _masterEjectStarted, 0);
        _sound.SetWiringFaultAlarm(false);
        // Reject queued presentation snapshots from the last Master sample so
        // they cannot overwrite the new production installation screen.
        ResetMasterProductCycleAfterRemoval();
        _engine.SetFrameProcessingEnabled(true);
        RefreshFaults();

        SetProductionRuntimeState(ProductionRuntimeState.WaitingForProduct,
            reason: "MASTER_COMPLETED");
        SetProductionPresentationMode(ProductionPresentationMode.Waiting,
            frameSequence: 0, reason: "MASTER_COMPLETED");
        ResetProductPresentationCycle();
        State = "LẮP SẢN PHẨM";
        MasterStatus = "MASTER HOÀN TẤT • PRODUCTION ENABLED";
        AddLog("MASTER VALIDATION COMPLETED - MASTER GATE PASS, ProductionEnabled=true.");
        RaiseMasterState();
    }

    private async Task MeasureResistanceAsync()
    {
        if (!EnsureManualBoardReady("đo điện trở"))
            return;
        // Không cho đo thủ công trước khi continuity PASS.
        // Command được giữ lại chỉ để tương thích với XAML/phiên bản cũ.
        if (!_cycleActive || !_engine.ContinuityPassed)
        {
            AddLog("Điện trở chỉ được đo tự động sau khi toàn bộ mạng I/O PASS.");
            return;
        }

        if (Interlocked.CompareExchange(ref _postContinuityStarted, 1, 0) == 0)
            await RunAutomaticPostContinuityAsync();
    }

    private async Task CompleteTestAsync()
    {
        if (!EnsureManualBoardReady("hoàn tất kiểm tra"))
            return;
        // PASS/relay cũng được tự động hóa để không thể xác nhận PASS trước điện trở.
        if (!_cycleActive || !_engine.ContinuityPassed)
        {
            AddLog("Chưa đủ điều kiện PASS toàn bộ mạng I/O.");
            return;
        }

        if (Interlocked.CompareExchange(ref _postContinuityStarted, 1, 0) == 0)
            await RunAutomaticPostContinuityAsync();
    }

    private void PrepareResistanceRows(ProductModel model)
    {
        Resistance.Clear();
        ResistanceDisplayRows.Clear();
        FinalWaterProofRows.Clear();

        foreach (ResistanceStep step in ResistanceMeasurementPlan.BuildEnabledSteps(_productionSettings))
        {
            var row = new ResistanceResult
            {
                Name = step.Name,
                Channel = step.Channel,
                MinOhm = step.MinOhm,
                MaxOhm = step.MaxOhm
            };
            Resistance.Add(row);
            ResistanceDisplayRows.Add(row);
        }

        PopulateFinalWaterProofRows();
    }

    private void ShowFinalWaterProofResults()
    {
        if (PopulateFinalWaterProofRows()) SelectedOperationTabIndex = 2;
    }

    private bool PopulateFinalWaterProofRows()
    {
        bool leakQualified = IsMasterSequenceActive
            ? MasterState is MasterSequenceState.TestingGoodMaster or MasterSequenceState.EjectingGoodMaster &&
                AreMasterWaterProofChannelsPassed() && _engine.ContinuityPassed
            : Volatile.Read(ref _preContinuityWaterProofPassed) != 0 && _cycleContinuityCompletedAt.HasValue;
        if (!IsWaterProofEnabledForCurrentModel() ||
            !leakQualified)
            return false;
        WaterProofChannelMeasurement[] measurements = _lastWaterProofMeasurements
            .Where(item => item.Enabled && _waterProofProfile.IsChannelEnabled(item.Channel))
            .OrderBy(item => item.Channel).ToArray();
        if (measurements.Length != _waterProofProfile.EnabledChannelCount || measurements.Any(item => !item.Passed))
            return false;

        _pendingLeakFailureMeasurements = null;
        FinalWaterProofRows.Clear();
        foreach (WaterProofChannelMeasurement measurement in measurements)
            FinalWaterProofRows.Add(new WaterProofChannelResult
            {
                Channel = measurement.Channel,
                Connector = _waterProofProfile.ConnectorForChannel(measurement.Channel),
                Enabled = true,
                FirstResultPressure = measurement.FirstPressure,
                SecondResultPressure = measurement.SecondPressure,
                Leak = measurement.Leak,
                LeakLimit = _waterProofProfile.LeakLimit,
                IsMeasured = true,
                Passed = true
            });
        return true;
    }

    private void UpdatePendingWaterProofFailurePresentation()
    {
        bool show = _cycleActive && MasterApproved && !IsDeviceFault && !IsPersistenceFault &&
            IsRuntimeMode(RuntimeMode.Production) && IsWaterProofEnabledForCurrentModel() &&
            CurrentProductionPhase == ProductionPhase.WaterProof &&
            !_waitForProductRelease && !_waitForFaultProductRemoval &&
            Volatile.Read(ref _waterProofRunning) == 0 &&
            Volatile.Read(ref _probeSessionActive) == 0 && Volatile.Read(ref _inlineProbeContactIo) == 0 &&
            _engine.LastFrameValid && _engine.ContinuityPassed && !_engine.HasWiringFault &&
            _lastWaterProofMeasurements.Any(item => item.Enabled && !item.Passed &&
                _waterProofProfile.IsChannelEnabled(item.Channel));
        if (!show)
        {
            if (_pendingLeakFailureMeasurements is not null)
                SelectedOperationTabIndex = 0;
            return;
        }

        // Projection only: retain the active cycle and connector retry state.
        // Do not rebuild bound rows on every incoming D2XX frame.
        if (!ReferenceEquals(_pendingLeakFailureMeasurements, _lastWaterProofMeasurements) ||
            SelectedOperationTabIndex != 2)
        {
            FinalWaterProofRows.Clear();
            foreach (int channel in Enumerable.Range(1, 3).Where(_waterProofProfile.IsChannelEnabled))
            {
                WaterProofChannelMeasurement? measurement = _lastWaterProofMeasurements
                    .FirstOrDefault(item => item.Enabled && item.Channel == channel);
                FinalWaterProofRows.Add(new WaterProofChannelResult
                {
                    Channel = channel, Enabled = true,
                    Connector = _waterProofProfile.ConnectorForChannel(channel),
                    FirstResultPressure = measurement?.FirstPressure,
                    SecondResultPressure = measurement?.SecondPressure,
                    Leak = measurement?.Leak, LeakLimit = _waterProofProfile.LeakLimit,
                    IsMeasured = measurement is not null, Passed = measurement?.Passed == true,
                    ResultTextOverride = measurement is { Passed: false } ? "NG LEAK" : null
                });
            }
            _pendingLeakFailureMeasurements = _lastWaterProofMeasurements;
            SelectedOperationTabIndex = 2;
        }
        State = "KIỂM TRA KÍN NƯỚC KHÔNG ĐẠT";
    }

    private void TryFinalizeWaterProofFailure(long generation)
    {
        if (!_cycleActive || CurrentProductionPhase != ProductionPhase.WaterProof ||
            !IsProductionFaultContext(generation) || IsDeviceFault || IsPersistenceFault ||
            _pendingLeakFailureMeasurements is null || SelectedOperationTabIndex != 2 ||
            Volatile.Read(ref _waterProofRunning) != 0 ||
            (WaterProofRetestConnectorState)Volatile.Read(ref _waterProofRetestConnectorState) is
                WaterProofRetestConnectorState.AwaitingConnectorReconnect or WaterProofRetestConnectorState.Running ||
            !_engine.LastFrameValid || !_engine.ContinuityPassed || _engine.HasWiringFault || _model is not ProductModel model)
            return;
        // End-of-cycle NG is a product result. Before full continuity, a failed
        // channel may still retry; after this point only full removal rearms.
        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingFaultConfirmation);
        Interlocked.Exchange(ref _waterProofRetestConnectorState, (int)WaterProofRetestConnectorState.Inactive);
        _cycleContinuityCompletedAt ??= DateTime.Now;
        _leakFailureCommitTask = FinalizeWaterProofFailureAsync(model, generation, CurrentCycleToken());
    }

    private async Task FinalizeWaterProofFailureAsync(ProductModel model, long generation, CancellationToken ct)
    {
        try
        {
            FaultDetail[] faults = FinalWaterProofRows.Where(row => row.Enabled && !row.Passed)
                .Select(CreateWaterProofFaultDetail).ToArray();
            if (!await RecordCompletedProductAsync(false, "KIỂM TRA KÍN NƯỚC KHÔNG ĐẠT", model,
                    generation, ct, faults))
                return;
            if (ct.IsCancellationRequested || !IsProductionFaultContext(generation) || !ReferenceEquals(_model, model))
                return;
            ArmWaterProofFaultRemovalWait();
            State = "KIỂM TRA KÍN NƯỚC KHÔNG ĐẠT";
            AddLog("[LEAK-PRODUCT-FAIL] Đã chốt 1 sản phẩm FAIL Leak; thông mạch PASS; không MARKING, chờ tháo hết sản phẩm.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { EnterDeviceFault(ex, "FinalizeWaterProofFailure"); }
    }

    private bool IsResistanceEnabledForModel(ProductModel? model) =>
        model is not null && ResistanceMeasurementPlan.BuildEnabledSteps(_productionSettings).Count > 0;

    private void UpdateResistanceRows(IReadOnlyList<ResistanceResult> results)
    {
        foreach (ResistanceResult result in results)
        {
            ResistanceResult? row = Resistance.FirstOrDefault(item =>
                item.Channel == result.Channel &&
                string.Equals(item.Name, result.Name, StringComparison.OrdinalIgnoreCase));

            if (row is null)
            {
                Resistance.Add(result);
                ResistanceDisplayRows.Add(result);
                continue;
            }

            row.ValueOhm = result.ValueOhm;
            row.IsOpen = result.IsOpen;
            row.IsStable = result.IsStable;
            row.Passed = result.Passed;
            row.MeasurementStatus = result.MeasurementStatus;
            row.SampleCount = result.SampleCount;
            row.StabilizationTimeMs = result.StabilizationTimeMs;
        }
    }

    // A channel PASS is not the product verdict. Publish the latter only after
    // final interlocks and a successful transaction in RecordCompletedProductAsync.
    private void UpdateProductionResistanceRows(IReadOnlyList<ResistanceResult> results) =>
        UpdateResistanceRows(results);

    private void PublishProductionPassPresentation()
    {
        State = "PASS";
    }

    private void StartProductionPassSound(bool resistancePassed)
    {
        // Exactly one playback task per product. The measured PASS starts it;
        // the later durable PASS joins it instead of replaying either WAV.
        if (_productionPassSoundTask is not null)
            return;
        try { _productionPassSoundTask = _playProductionPassSound(resistancePassed); }
        catch (Exception ex) { _productionPassSoundTask = Task.FromException(ex); }
        _ = ObserveProductionPassSoundAsync(_productionPassSoundTask);
    }

    private static async Task ObserveProductionPassSoundAsync(Task playback)
    {
        try
        {
            await playback.ConfigureAwait(false);
            AsyncFileLogService.Current.Application("PASS_SOUND_COMPLETE - âm thanh PASS hoàn tất; relay chạy độc lập.");
        }
        catch (Exception ex)
        {
            // Sound failure/cancellation is independent of product verdict and
            // hardware completion. Observe it without mutating a later cycle.
            AsyncFileLogService.Current.Error($"PASS_SOUND_INTERRUPTED: {ex.Message}; không chặn chuỗi relay PASS.");
        }
    }

    private bool IsWaterProofEnabledForCurrentModel() =>
        _model is not null &&
        _waterProofProfile.Enabled &&
        _waterProofProfile.EnabledChannelCount > 0;

    private int RequiredWaterProofChannelMask() =>
        Enumerable.Range(1, 3)
            .Where(_waterProofProfile.IsChannelEnabled)
            .Aggregate(0, (mask, channel) => mask | (1 << (channel - 1)));

    private WaterProofModelSettings WaterProofProfileForChannels(Func<int, bool> include)
    {
        WaterProofModelSettings profile = _waterProofProfile.Clone();
        profile.Channel1Enabled = _waterProofProfile.Channel1Enabled && include(1);
        profile.Channel2Enabled = _waterProofProfile.Channel2Enabled && include(2);
        profile.Channel3Enabled = _waterProofProfile.Channel3Enabled && include(3);
        return profile;
    }

    private void RecordPassedWaterProofChannels(WaterProofRunResult run)
    {
        int measuredMask = run.Channels.Where(channel => channel.Enabled)
            .Aggregate(0, (mask, channel) => mask | (1 << (channel.Channel - 1)));
        int passedMask = run.Channels
            .Where(channel => channel.Enabled && channel.Passed &&
                (Volatile.Read(ref _waterProofRemovedDuringRunMask) & (1 << (channel.Channel - 1))) == 0)
            .Aggregate(0, (mask, channel) => mask | (1 << (channel.Channel - 1)));
        int required = RequiredWaterProofChannelMask();
        bool groupPassed = run.Passed && required != 0 && (measuredMask & required) == required &&
                           (passedMask & required) == required;
        // A previous channel PASS cannot qualify a later grouped run.
        Interlocked.Exchange(ref _waterProofPassedChannelsMask, groupPassed ? required : 0);
        Interlocked.Exchange(ref _preContinuityWaterProofPassed, groupPassed ? 1 : 0);
    }

    private void ObserveWaterProofRemovalDuringRun()
    {
        if (!MasterApproved || !IsRuntimeMode(RuntimeMode.Production) ||
            Volatile.Read(ref _waterProofRunning) == 0 || !_engine.LastFrameValid)
            return;
        int removed = Enumerable.Range(1, 3)
            .Where(channel => _waterProofCurrentRunProfile.IsChannelEnabled(channel) &&
                IsWaterProofConnectorTriggerDisconnected(_waterProofCurrentRunProfile.ConnectorForChannel(channel)))
            .Aggregate(0, (mask, channel) => mask | (1 << (channel - 1)));
        // Observe every authoritative scan, even if UI notifications coalesce.
        // This never cancels the active COM run or discards its final result.
        if (removed != 0) Interlocked.Or(ref _waterProofRemovedDuringRunMask, removed);
    }

    private void ObservePassedWaterProofConnectorRemoval()
    {
        // Only an unfinished product may lose its Leak qualification. A durable
        // production PASS and its removal/relay lifecycle remain immutable.
        if (!_cycleActive || !MasterApproved || !IsWaterProofEnabledForCurrentModel() ||
            !IsRuntimeMode(RuntimeMode.Production) || !_engine.LastFrameValid ||
            Volatile.Read(ref _probeSessionActive) != 0 ||
            Volatile.Read(ref _inlineProbeContactIo) != 0 ||
            _waitForProductRelease || _waitForFaultProductRemoval ||
            CurrentProductionPhase is not (ProductionPhase.Continuity or ProductionPhase.WaterProof))
            return;

        int passedMask = Volatile.Read(ref _waterProofPassedChannelsMask);
        int removedMask = Enumerable.Range(1, 3)
            .Where(channel => _waterProofProfile.IsChannelEnabled(channel) &&
                (passedMask & (1 << (channel - 1))) != 0 &&
                IsWaterProofConnectorTriggerDisconnected(_waterProofProfile.ConnectorForChannel(channel)))
            .Aggregate(0, (mask, channel) => mask | (1 << (channel - 1)));
        if (removedMask == 0) return;

        Interlocked.Exchange(ref _waterProofPassedChannelsMask, 0);
        Interlocked.Exchange(ref _preContinuityWaterProofPassed, 0);
        _cycleContinuityCompletedAt = null;
        _cycleWaterProofCompletedAt = null;
        AddLog($"[WATERPROOF] Connector đã tháo; hủy PASS Leak của kênh mask={removedMask}; " +
               "lắp đủ connector sẽ đo lại toàn bộ kênh Leak đã bật.");
    }

    private void OpenWaterProofWindow(ProductModel model, WaterProofModelSettings? runProfile = null)
    {
        if (!IsWaterProofEnabledForCurrentModel())
            return;

        if (_waterProofWindowViewModel is WaterProofTestViewModel existing)
        {
            // Retest cùng một sản phẩm dùng lại đúng cửa sổ đang hiển thị,
            // không đóng/mở gây nháy giữa kết quả FAIL và lần Leak kế tiếp.
            if (string.Equals(
                    _waterProofWindowCycle,
                    _activeCycleId,
                    StringComparison.Ordinal))
            {
                if (!existing.IsRunning)
                {
                    existing.BeginRun(runProfile);
                    AddLog($"LEAK_UI_REARM cycle={_waterProofWindowCycle} model={model.ModelName}");
                }
                return;
            }

            CloseWaterProofWindow("STALE_CYCLE");
        }

        var viewModel = new WaterProofTestViewModel(model.ModelName, runProfile ?? _waterProofProfile);
        _waterProofWindowViewModel = viewModel;
        _waterProofWindowCycle = _activeCycleId;
        AddLog($"LEAK_UI_OPEN cycle={_waterProofWindowCycle} model={model.ModelName}");
        WaterProofWindowOpenRequested?.Invoke(this, viewModel);
    }

    private void CloseWaterProofWindow(string reason)
    {
        WaterProofTestViewModel? viewModel = _waterProofWindowViewModel;
        if (viewModel is null)
            return;

        InvokeUi(() =>
        {
            if (!ReferenceEquals(_waterProofWindowViewModel, viewModel))
                return;
            _waterProofWindowViewModel = null;
            viewModel.Cancel();
            AddLog($"LEAK_UI_CLOSE reason={reason}");
            WaterProofWindowCloseRequested?.Invoke(this, reason);
        });
    }

    private void LoadWaterProofProfileForCurrentModel(WaterProofModelSettings? preparedProfile = null)
    {
        _waterProofProfile = preparedProfile ?? ProductionConfigService.GetWaterProofProfileForPath(
            _productionSettings,
            CurrentModelPath ?? _model?.SourcePath, _model);
        Interlocked.Exchange(
            ref _waterProofRetestConnectorState,
            (int)WaterProofRetestConnectorState.Inactive);
        Interlocked.Exchange(ref _waterProofRetestAttempt, 0);
        ResetWaterProofDisplay();
        Raise(nameof(IsWaterProofCardVisible));
        Raise(nameof(WaterProofLeakLimitText));
        Raise(nameof(WaterProofPortText));
        RaiseHomeEquipmentPresentation();
    }

    private void ResetWaterProofDisplay()
    {
        void ResetCore()
        {
            Array.Clear(
                _waterProofLivePressBaseline,
                0,
                _waterProofLivePressBaseline.Length);

            WaterProofChannels.Clear();
            if (_waterProofProfile.Enabled)
            {
                for (int channel = 1; channel <= 3; channel++)
                {
                    if (_waterProofProfile.IsChannelEnabled(channel))
                        WaterProofChannels.Add(new WaterProofChannelResult
                        {
                            Channel = channel,
                            Enabled = true,
                            Connector = _waterProofProfile.ConnectorForChannel(channel),
                            LeakLimit = _waterProofProfile.LeakLimit
                        });
                }
            }

            _waterProofStage = WaterProofStage.Idle;
            _waterProofStageText = "CHỜ KIỂM TRA";
            _waterProofOverallResult = "---";
            Raise(nameof(WaterProofStageText));
            Raise(nameof(WaterProofOverallResult));
            Raise(nameof(WaterProofCardBackground));
            Raise(nameof(WaterProofAccentBrush));
        }

        InvokeUi(ResetCore);
    }

    private void SetWaterProofStage(WaterProofStage stage, string text, string? overall = null)
    {
        void Apply()
        {
            _waterProofStage = stage;
            _waterProofStageText = text;
            if (overall is not null)
                _waterProofOverallResult = overall;
            Raise(nameof(WaterProofStageText));
            Raise(nameof(WaterProofOverallResult));
            Raise(nameof(WaterProofCardBackground));
            Raise(nameof(WaterProofAccentBrush));
        }

        InvokeUi(Apply);
    }

    private void ApplyWaterProofProgress(WaterProofProgress progress)
    {
        InvokeUi(() =>
        {
            _waterProofWindowViewModel?.ApplyProgress(progress);
            _waterProofStage = progress.Stage;
            _waterProofStageText = progress.Stage switch
            {
                WaterProofStage.Pressurizing => "ĐANG TẠO ÁP",
                WaterProofStage.Waiting => "ĐANG ĐO ĐỘ RÒ",
                WaterProofStage.Evaluating => "ĐANG ĐÁNH GIÁ",
                _ => _waterProofStageText
            };

            if (progress.Stage is WaterProofStage.Pressurizing or WaterProofStage.Waiting)
            {
                for (int i = 0; i < progress.Values.Count && i < 3; i++)
                {
                    WaterProofChannelResult? row =
                        WaterProofChannels.FirstOrDefault(item => item.Channel == i + 1);

                    if (row is null)
                        continue;

                    double current = Math.Abs(progress.Values[i]);
                    row.LiveMachineValue = current;

                    if (progress.Stage == WaterProofStage.Pressurizing)
                    {
                        // Giữ giá trị PRESS mới nhất làm mốc. Khi máy chuyển sang
                        // WAIT, độ rò realtime được tính từ đúng mốc áp cuối này.
                        row.PressPressure = current;
                        row.FirstResultPressure = current;
                        row.SecondResultPressure = null;
                        _waterProofLivePressBaseline[i] = current;

                        // Trong thời gian tạo áp chưa có sụt áp nên hiển thị 0.
                        // Không set IsMeasured/PASS ở đây để tránh hiện PASS sớm.
                        row.Leak = 0.0;
                    }
                    else
                    {
                        row.WaitPressure = current;
                        row.SecondResultPressure = current;

                        if (_waterProofLivePressBaseline[i] is double baseline)
                        {
                            // Cùng semantics với kết quả cuối:
                            // Leak = độ sụt áp tuyệt đối từ PRESS sang WAIT.
                            // Mỗi frame :WAIT làm giá trị trên UI thay đổi ngay.
                            row.Leak = Math.Abs(baseline - current);
                        }
                    }
                }
            }

            Raise(nameof(WaterProofStageText));
            Raise(nameof(WaterProofCardBackground));
            Raise(nameof(WaterProofAccentBrush));
        });
    }

    private Task ApplyWaterProofFinalResultAsync(
        WaterProofRunResult result,
        bool captureForProductHistory = true)
    {
        if (captureForProductHistory)
        {
            _lastWaterProofMeasurements = _lastWaterProofMeasurements
                .Where(previous => !result.Channels.Any(current =>
                    current.Enabled && current.Channel == previous.Channel))
                .Concat(result.Channels.Where(channel => channel.Enabled))
                .OrderBy(channel => channel.Channel)
                .ToArray();
            _cycleWaterProofSummary = BuildWaterProofHistorySummary(new WaterProofRunResult(
                _lastWaterProofMeasurements,
                _lastWaterProofMeasurements.All(channel => channel.Passed),
                result.RawResult));
            _cycleWaterProofCompletedAt = DateTime.Now;
        }
        if (!result.Passed)
            _sound.PlayLeakFail();
        return InvokeUiAsync(() =>
        {
            _waterProofWindowViewModel?.ApplyFinal(result);
            foreach (WaterProofChannelMeasurement measurement in result.Channels.Where(item => item.Enabled))
            {
                WaterProofChannelResult? row = WaterProofChannels.FirstOrDefault(item => item.Channel == measurement.Channel);
                if (row is null)
                {
                    row = new WaterProofChannelResult
                    {
                        Channel = measurement.Channel,
                        Enabled = true,
                        Connector = _waterProofProfile.ConnectorForChannel(measurement.Channel)
                    };
                    WaterProofChannels.Add(row);
                }

                row.LeakLimit = _waterProofProfile.LeakLimit;
                row.FirstResultPressure = measurement.FirstPressure;
                row.SecondResultPressure = measurement.SecondPressure;
                row.Leak = measurement.Leak;
                row.LiveMachineValue = measurement.Leak;
                row.Passed = measurement.Passed;
                row.IsMeasured = true;
            }

            _waterProofStage = result.Passed ? WaterProofStage.Passed : WaterProofStage.Failed;
            _waterProofStageText = result.Passed ? "KÍN NƯỚC PASS" : "KÍN NƯỚC KHÔNG ĐẠT";
            _waterProofOverallResult = result.Passed ? "PASS" : "FAIL";
            SelectedOperationTabIndex = 0;
            Raise(nameof(WaterProofStageText));
            Raise(nameof(WaterProofOverallResult));
            Raise(nameof(WaterProofCardBackground));
            Raise(nameof(WaterProofAccentBrush));
        });
    }

    private void ArmWaterProofFaultRemovalWait()
    {
        // Scan vẫn có thể chạy trong lúc popup Leak đang mở. Reset snapshot
        // trước khi chờ tháo để frame kế tiếp luôn phát Changed; nếu sản phẩm
        // đã được tháo trong popup thì không bị bỏ lỡ ProductRemoved.
        ResetEngineWithoutChangedReentry();
        _engine.SetFrameProcessingEnabled(true);
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        if (_model is ProductModel model)
            ArmFaultProductRemoval(model);
        else
        {
            _waitForFaultProductRemoval = true;
            Interlocked.Exchange(ref _faultProductRemoved, 0);
            Interlocked.Exchange(ref _faultRemovalClearFrames, 0);
            Interlocked.Exchange(ref _discardRequiredForFault, 0);
            _discardInterlock.Reset();
            SetProductRemovalPending(true);
            Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
            SetProductionPhase(ProductionPhase.WaitingProductRemoval);
        }
        // Kết quả FAIL đã chốt không được chạy Leak lại. Chỉ khi tháo toàn bộ
        // sản phẩm mới ResetFullCycleAfterProductRemoved() và ARM chu kỳ mới.
    }

    private void ShowWaterProofOperationPanel() =>
        InvokeUi(() =>
        {
            SelectedOperationTabIndex = 0;
            RefreshFaults();
        });

    private static Window? ResolveOperatorDialogOwner()
    {
        Application? application = Application.Current;
        if (application is null)
            return null;

        Window? active = application.Windows
            .OfType<Window>()
            .FirstOrDefault(window => window.IsVisible && window.IsActive);
        if (active is not null)
            return active;

        Window? visible = application.Windows
            .OfType<Window>()
            .FirstOrDefault(window => window.IsVisible);
        if (visible is not null)
            return visible;

        return application.MainWindow is { IsVisible: true } mainWindow
            ? mainWindow
            : null;
    }

    private void ArmWaterProofEquipmentErrorRemovalWait()
    {
        ResetEngineWithoutChangedReentry();
        _engine.SetFrameProcessingEnabled(true);
        _waterProofEquipmentErrorAwaitingRemoval = true;
        Interlocked.Exchange(ref _passRemovalArmed, 0);
        _waitForProductRelease = true;
        SetProductRemovalPending(true);
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        SetProductionPhase(ProductionPhase.EquipmentError);
        SelectedOperationTabIndex = 0;
    }

    private async Task EnsureProductionScanForWaterProofAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_board.IsConnected && !_board.IsScanning)
            await StartProductionScanAndVerifyFrameAsync(ct, "WATERPROOF_INDEPENDENT_SCAN");

        AddLog("[WATERPROOF] Leak COM chạy riêng; D2XX tiếp tục quét và cập nhật bảng dây.");
    }

    private async Task PauseProductionScanForFinalPassAsync(CancellationToken ct)
    {
        if (_board.IsConnected && _board.IsScanning)
            await StopScanIntentionallyAsync("PassRelaySequence", ct);

        AddLog("[PASS] D2XX scan đã dừng trước chuỗi PASS; khóa snapshot continuity đã xác nhận.");
    }

    private void ArmPassProductRemovalWait()
    {
        // Kết quả PASS đã commit là bất biến. Chỉ reset snapshot PC và ARM
        // ProductRemoved; không gửi RESET_CLEAR lần hai sau chuỗi relay PASS.
        ResetEngineWithoutChangedReentry();
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        _waterProofEquipmentErrorAwaitingRemoval = false;
        _waitForProductRelease = true;
        Interlocked.Exchange(ref _passRemovalArmed, 1);
        Interlocked.Exchange(ref _passRemovalStarted, 0);
        Interlocked.Exchange(ref _passRemovalBaselineSeen, 0);
        Interlocked.Exchange(ref _passRemovalClearFrames, 0);
        Interlocked.Exchange(ref _passProductRemoved, 0);
        SetProductRemovalPending(true);
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        _cycleActive = true;
        SetProductionPhase(ProductionPhase.WaitingProductRemoval);
        StartManualProbeSession("post-pass");

        // Giữ PASS nguyên vẹn sau khi Leak/continuity đã PASS. Không hiện
        // RET1/RETxx và không đổi sang THÁO SẢN PHẨM trước khi một expected
        // connection thật sự mất sau giai đoạn scan/JIG ổn định.
        State = "PASS";
        SynchronizeFaultRows(Array.Empty<FaultRow>());
        RaiseCenterPresentation();
        RaiseActiveFault();
    }

    private void MarkPassRemovalScanReady()
    {
        if (!_waitForProductRelease ||
            Volatile.Read(ref _passRemovalArmed) == 0 ||
            Volatile.Read(ref _passProductRemoved) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _passRemovalBaselineSeen, 1) == 0)
        {
            AsyncFileLogService.Current.Performance(
                "PASS_REMOVAL_BASELINE_READY source=VERIFIED_SCAN_AFTER_COMMITTED_PASS");
        }
    }

    private bool HasWaterProofConnectorTrigger(string connectorId) =>
        _engine.TryGetLeakConnectorTriggerState(connectorId,
            out bool connected, out _) && connected;

    private bool IsWaterProofConnectorTriggerDisconnected(string connectorId) =>
        _engine.TryGetLeakConnectorTriggerState(connectorId,
            out _, out bool disconnected) && disconnected;

    private bool TryValidateWaterProofConnectorGate(
        ProductModel model,
        out string error,
        WaterProofModelSettings? runProfile = null)
    {
        WaterProofModelSettings profile = runProfile ?? _waterProofProfile;
        for (int channel = 1; channel <= 3; channel++)
        {
            if (!profile.IsChannelEnabled(channel))
                continue;

            string connectorId = profile.ConnectorForChannel(channel).Trim();
            if (string.IsNullOrWhiteSpace(connectorId))
            {
                error = $"CH{channel} chưa chọn connector THT.";
                return false;
            }

            if (!model.Connectors.Any(connector =>
                    string.Equals(connector.ConnectorId, connectorId, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"CH{channel}: connector '{connectorId}' không tồn tại trong THT {model.ModelName}.";
                return false;
            }

            if (!HasWaterProofConnectorTrigger(connectorId))
            {
                error = $"CONNECTOR {connectorId}: LẮP ĐÚNG DÂY RET/RT/SEAL; NẾU KHÔNG CÓ RET/RT/SEAL, CẦN MỘT CẶP IO ĐÚNG THT NỐI SANG CONNECTOR KHÁC.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    private async Task HandleWaterProofConfigurationErrorAsync(
        ProductModel model,
        string error)
    {
        string diagnostic =
            $"[WATERPROOF-CONFIG] Model={model.ModelName} Part={model.PartNumber} " +
            $"CycleId={_activeCycleId} Error={error}";
        AsyncFileLogService.Current.Error(diagnostic);
        AddLog(diagnostic);

        _sound.SetWiringFaultAlarm(false);
        ArmWaterProofEquipmentErrorRemovalWait();
        State = "CẤU HÌNH TEST LEAK KHÔNG HỢP LỆ - CHỜ THÁO SẢN PHẨM";

        await InvokeUiAsync(() => LocalizedMessageBox.Show(TestViewLanguage,
            ResolveOperatorDialogOwner(),
            "Connector TEST LEAK cần dây RET/RT/SEAL, hoặc một cặp IO trong THT " +
            "nối sang một connector khác.\n\n" +
            error + "\n\n" +
            "Hãy tháo sản phẩm, vào CÀI ĐẶT và tắt TEST LEAK hoặc cấu hình lại " +
            "connector/THT. Ứng dụng vẫn tiếp tục hoạt động, không cần đóng/mở lại.",
            "CẤU HÌNH TEST LEAK KHÔNG HỢP LỆ",
            MessageBoxButton.OK,
            MessageBoxImage.Warning));
    }

    private string[] ConfiguredWaterProofConnectorIds(WaterProofModelSettings? runProfile = null)
    {
        WaterProofModelSettings profile = runProfile ?? _waterProofProfile;
        return
        Enumerable.Range(1, 3)
            .Where(profile.IsChannelEnabled)
            .Select(channel => profile.ConnectorForChannel(channel).Trim())
            .Where(connectorId => connectorId.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private string WaterProofConnectorWaitingState()
    {
        if (_model is null)
            return "LẮP SẢN PHẨM";
        var leakConnectors = ConfiguredWaterProofConnectorIds(_waterProofProfile)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool otherConnectorInstalled = _model.Connectors.Any(connector =>
            !leakConnectors.Contains(connector.ConnectorId) &&
            _engine.IsConnectorConnected(connector.ConnectorId));
        return otherConnectorInstalled ? "ĐANG KIỂM TRA..." : "LẮP SẢN PHẨM";
    }

    private void ArmWaterProofRetestConnectorCycle()
    {
        string[] connectorIds = ConfiguredWaterProofConnectorIds();
        bool preContinuityRetry =
            CurrentProductionPhase == ProductionPhase.WaterProof &&
            Volatile.Read(ref _preContinuityWaterProofPassed) == 0;
        if (!IsWaterProofEnabledForCurrentModel() ||
            Volatile.Read(ref _resultRecordedThisCycle) != 0 ||
            _lastWaterProofMeasurements.Count == 0 ||
            connectorIds.Length == 0 ||
            (!preContinuityRetry && !_waitForProductRelease && !_waitForFaultProductRemoval))
        {
            Interlocked.Exchange(
                ref _waterProofRetestConnectorState,
                (int)WaterProofRetestConnectorState.Inactive);
            return;
        }

        // A removal observed during the completed run already satisfies the
        // unplug step. Reconnection during that same run must not require a
        // second unplug/replug after RESULT; the COM run still finishes first.
        int removedDuringRun = Volatile.Read(ref _waterProofRemovedDuringRunMask);
        bool alreadyRemoved = Enumerable.Range(1, 3)
            .Where(_waterProofProfile.IsChannelEnabled)
            .Any(channel => (removedDuringRun & (1 << (channel - 1))) != 0 ||
                IsWaterProofConnectorTriggerDisconnected(_waterProofProfile.ConnectorForChannel(channel)));
        Interlocked.Exchange(ref _waterProofRetestConnectorState,
            (int)(alreadyRemoved ? WaterProofRetestConnectorState.AwaitingConnectorReconnect
                : WaterProofRetestConnectorState.AwaitingConnectorRemoval));
        State = WaterProofConnectorWaitingState();
        AddLog(
            $"[WATERPROOF-RETEST] Đã ARM; tháo rồi lắp lại bất kỳ connector Leak " +
            $"{string.Join(", ", connectorIds)} để đo lại toàn bộ kênh Leak trên cùng sản phẩm.");
    }

    private void ObserveWaterProofRetestConnectorCycle(long generation)
    {
        bool preContinuityRetry =
            CurrentProductionPhase == ProductionPhase.WaterProof &&
            Volatile.Read(ref _preContinuityWaterProofPassed) == 0;
        if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
            Volatile.Read(ref _removalMonitoringFromMain) != 0 ||
            Volatile.Read(ref _resultRecordedThisCycle) != 0 ||
            !IsWaterProofEnabledForCurrentModel() ||
            (!preContinuityRetry && !_waitForProductRelease && !_waitForFaultProductRemoval) ||
            _model is not ProductModel cycleModel)
        {
            return;
        }

        string[] connectorIds = ConfiguredWaterProofConnectorIds();
        if (connectorIds.Length == 0)
            return;

        var current = (WaterProofRetestConnectorState)Volatile.Read(
            ref _waterProofRetestConnectorState);
        if (current == WaterProofRetestConnectorState.AwaitingConnectorRemoval)
        {
            bool anyDisconnected = connectorIds.Any(IsWaterProofConnectorTriggerDisconnected);
            if (!anyDisconnected)
                return;

            if (Interlocked.CompareExchange(
                    ref _waterProofRetestConnectorState,
                    (int)WaterProofRetestConnectorState.AwaitingConnectorReconnect,
                    (int)WaterProofRetestConnectorState.AwaitingConnectorRemoval) ==
                (int)WaterProofRetestConnectorState.AwaitingConnectorRemoval)
            {
                State = WaterProofConnectorWaitingState();
                AddLog(
                    $"[WATERPROOF-RETEST] Đã xác nhận mất kết nối kích Leak tại connector {string.Join(", ", connectorIds.Where(IsWaterProofConnectorTriggerDisconnected))}; " +
                    "các connector khác giữ nguyên, chờ lắp lại connector Leak.");
            }
            return;
        }

        bool configuredLeakConnectorsReconnected =
            ConfiguredWaterProofConnectorIds().All(HasWaterProofConnectorTrigger);
        if (current != WaterProofRetestConnectorState.AwaitingConnectorReconnect ||
            !configuredLeakConnectorsReconnected)
        {
            return;
        }

        if (Interlocked.CompareExchange(
                ref _waterProofRetestConnectorState,
                (int)WaterProofRetestConnectorState.Running,
                (int)WaterProofRetestConnectorState.AwaitingConnectorReconnect) !=
            (int)WaterProofRetestConnectorState.AwaitingConnectorReconnect)
        {
            return;
        }

        AddLog(
            $"[WATERPROOF-RETEST] Connector {string.Join(", ", connectorIds)} đã lắp lại; " +
            "đo lại toàn bộ kênh Leak đã bật; không yêu cầu tháo/lắp lại toàn bộ sản phẩm.");
        State = "ĐANG KIỂM TRA...";
        _ = ObserveDetachedTaskAsync(RunWaterProofRetestOnlyAsync(cycleModel, generation), "RunWaterProofRetestOnlyAsync");
    }

    private async Task RunWaterProofRetestOnlyAsync(
        ProductModel cycleModel,
        long generation)
    {
        CancellationToken ct = CurrentCycleToken();
        bool ownsWaterProofRun = false;
        bool restartProductionScan = false;
        bool armAnotherRetry = false;

        try
        {
            // FAIL ban đầu ARM chờ tháo ngay trước khi method Leak gốc nhả cờ.
            // Chờ ngắn có hủy để không thể tạo hai owner trên cùng Leak COM.
            for (int attempt = 0; attempt < 40 && !ownsWaterProofRun; attempt++)
            {
                ownsWaterProofRun = Interlocked.CompareExchange(ref _waterProofRunning, 1, 0) == 0;
                if (!ownsWaterProofRun)
                    await Task.Delay(50, ct);
            }

            if (!ownsWaterProofRun)
                throw new InvalidOperationException("Leak COM vẫn đang bận sau khi connector được lắp lại.");

            bool preContinuityRetry =
                CurrentProductionPhase == ProductionPhase.WaterProof &&
                Volatile.Read(ref _preContinuityWaterProofPassed) == 0;
            if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
                Volatile.Read(ref _removalMonitoringFromMain) != 0 ||
                !ReferenceEquals(_model, cycleModel) ||
                !IsWaterProofEnabledForCurrentModel() ||
                !preContinuityRetry)
            {
                return;
            }

            // Any configured Leak connector can request a full-group retry.
            WaterProofModelSettings runProfile = _waterProofProfile.Clone();
            if (!TryValidateWaterProofConnectorGate(cycleModel, out string connectorGateError, runProfile))
                throw new InvalidOperationException(connectorGateError);
            // Scan callbacks must observe every channel being measured, not only
            // the failed connector(s) that opened this retry gate.
            _waterProofCurrentRunProfile = runProfile;

            int retestAttempt = Interlocked.Increment(ref _waterProofRetestAttempt);
            await InvokeUiAsync(() => OpenWaterProofWindow(cycleModel, runProfile));
            ResetWaterProofDisplay();
            ShowWaterProofOperationPanel();
            State = "ĐANG KIỂM TRA...";
            SetWaterProofStage(WaterProofStage.Connecting, "ĐANG KẾT NỐI", "---");
            AddLog(
                $"[WATERPROOF-RETEST] START attempt={retestAttempt} parentCycle={_activeCycleId}; " +
                "không tăng LOT/sản lượng và không chạy relay.");

            await EnsureProductionScanForWaterProofAsync(ct);
            DateTime retestStartedAt = DateTime.Now;
            Interlocked.Exchange(ref _waterProofRemovedDuringRunMask, 0);
            WaterProofRunResult run = _waterProofRunOverride is not null
                ? await _waterProofRunOverride(runProfile, ct)
                : await _waterProof.RunTestAsync(
                _productionSettings.WaterProofMachine,
                runProfile,
                ApplyWaterProofProgress,
                ct);
            DateTime retestFinishedAt = DateTime.Now;
            await ApplyWaterProofFinalResultAsync(run);
            if (ct.IsCancellationRequested ||
                !IsRuntimeContext(RuntimeMode.Production, generation) ||
                !ReferenceEquals(_model, cycleModel))
                return;
            CaptureWaterProofAttemptHistory(run, retestAttempt, retestStartedAt, retestFinishedAt);
            RecordPassedWaterProofChannels(run);
            if (run.Passed && (Volatile.Read(ref _waterProofRemovedDuringRunMask) &
                run.Channels.Where(item => item.Enabled).Aggregate(0, (mask, item) => mask | (1 << (item.Channel - 1)))) == 0)
            {
                // The previous Leak run owns this gate. Its successful retest must
                // re-arm post-continuity so the same cycle can reach final PASS.
                Interlocked.Exchange(ref _postContinuityStarted, 0);
                Interlocked.Exchange(
                    ref _waterProofRetestConnectorState,
                    (int)WaterProofRetestConnectorState.Inactive);
                SetProductionPhase(ProductionPhase.Continuity);
                State = "ĐANG KIỂM TRA...";
                restartProductionScan = true;
                AddLog(
                    $"[WATERPROOF-RETEST] PASS attempt={retestAttempt}; " +
                    "chuyển sang kiểm tra toàn bộ continuity, không cộng sản lượng và không chạy relay.");
            }
            else
            {
                _waterProofCurrentRunProfile = _waterProofProfile.Clone();
                State = WaterProofConnectorWaitingState();
                armAnotherRetry = true;
                restartProductionScan = true;
                AddLog(run.Passed
                    ? $"[WATERPROOF-RETEST] PASS đo attempt={retestAttempt}, nhưng connector đã mất kết nối trong lúc đo; chạy lại sau khi lắp lại connector."
                    : $"[WATERPROOF-RETEST] FAIL attempt={retestAttempt}; không chốt FAIL sản phẩm; tiếp tục chờ tháo/lắp connector Leak.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AddLog("[WATERPROOF-RETEST] Đã hủy vì rời chu kỳ hiện tại.");
        }
        catch (Exception ex)
        {
            if (!_board.IsConnected)
            {
                EnterDeviceFault(ex, "WaterProofRetest.BoardDisconnected");
                return;
            }
            SetWaterProofStage(WaterProofStage.Error, "LỖI LEAK RETEST", "ERROR");
            State = WaterProofConnectorWaitingState();
            armAnotherRetry = true;
            restartProductionScan = true;
            AddLog($"[WATERPROOF-RETEST] ERROR: {ex.Message}");
            if (Application.Current is not null)
                await InvokeUiAsync(() => LocalizedMessageBox.Show(TestViewLanguage,
                    ResolveOperatorDialogOwner(),
                    "Lỗi máy Leak. Kiểm tra nguồn và cổng COM, tháo/lắp lại connector để thử lại.\n" + ex.Message,
                    "LỖI MÁY LEAK", MessageBoxButton.OK, MessageBoxImage.Error));
            try
            {
                await _waterProof.DisconnectAsync();
            }
            catch (Exception disconnectEx)
            {
                AddLog($"[WATERPROOF-RETEST] Không thể disconnect Leak COM: {disconnectEx.Message}");
            }
        }
        finally
        {
            if (ownsWaterProofRun)
                Interlocked.Exchange(ref _waterProofRunning, 0);

            if (restartProductionScan &&
                IsRuntimeContext(RuntimeMode.Production, generation) &&
                Volatile.Read(ref _removalMonitoringFromMain) == 0 &&
                ReferenceEquals(_model, cycleModel) &&
                IsWaterProofEnabledForCurrentModel())
            {
                if (armAnotherRetry && CurrentProductionPhase == ProductionPhase.WaterProof)
                    ArmWaterProofRetestConnectorCycle();
                try
                {
                    await StartProductionScanAndVerifyFrameAsync(
                        CurrentCycleToken(),
                        "WATERPROOF_RETEST_COMPLETE");
                    if (CurrentProductionPhase is ProductionPhase.Continuity or ProductionPhase.WaterProof)
                        await InvokeUiAsync(() => ProcessEngineChangedOnUi(generation));
                }
                catch (Exception scanEx)
                {
                    EnterDeviceFault(scanEx, "WaterProofRetest.RestartD2XX");
                }
            }
        }
    }

    // Leak attempts belong to the current product. Persist them with the final
    // continuity verdict, never as extra Tests rows or extra production counts.
    private void CaptureWaterProofAttemptHistory(
        WaterProofRunResult run, int attempt, DateTime startedAt, DateTime finishedAt)
    {
        _cycleWaterProofStartedAt ??= startedAt;
        _cycleWaterProofCompletedAt = finishedAt;
        _cycleWaterProofAttempts.Add(
            $"{startedAt:HH:mm:ss}~{finishedAt:HH:mm:ss} 기밀 검사 시작 #{attempt} {BuildWaterProofHistorySummary(run)}");
    }

    private static bool ShouldRestartAfterPass(
        bool autoRestartConfigured,
        bool waterProofCompleted) =>
        autoRestartConfigured || waterProofCompleted;

    private FaultDetail CreateWaterProofFaultDetail(WaterProofChannelResult channel) => new()
    {
        Type = ProductFaultType.WaterProofLeak,
        WireName = channel.ChannelText,
        Message = $"{channel.ChannelText}: áp giữ {channel.SecondPressureText}; độ rò {channel.LeakText}; " +
                  $"yêu cầu áp >= {_waterProofProfile.PressMin:0.###}, độ sụt <= {_waterProofProfile.LeakLimit:0.###}"
    };

    private string BuildWaterProofHistorySummary(WaterProofRunResult run)
    {
        string F(double value) => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        return string.Join('/', run.Channels
            .Where(channel => channel.Enabled)
            .OrderBy(channel => channel.Channel)
            .Select(channel =>
            {
                string connector = _waterProofProfile.ConnectorForChannel(channel.Channel).Trim();
                string name = connector.Length == 0
                    ? $"CH{channel.Channel}"
                    : $"CH{channel.Channel}/{connector}";
                return $"[{name}: {F(channel.FirstPressure)}→{F(channel.SecondPressure)} " +
                       $"Δ{F(channel.Leak)}≤{F(_waterProofProfile.LeakLimit)}:{(channel.Passed ? "PASS" : "FAIL")}]";
            }));
    }

    private bool TryBeginWaterProofOnConnector(long generation)
    {
        if (!_cycleActive || !MasterApproved ||
            CurrentProductionPhase != ProductionPhase.Continuity ||
            !IsProductionFaultContext(generation) ||
            !IsWaterProofEnabledForCurrentModel() ||
            Volatile.Read(ref _preContinuityWaterProofPassed) != 0 ||
            Volatile.Read(ref _waterProofRunning) != 0 ||
            Volatile.Read(ref _waterProofRetestConnectorState) !=
                (int)WaterProofRetestConnectorState.Inactive ||
            !_engine.LastFrameValid || _engine.HasWiringFault || _engine.HasContactInstability ||
            _model is not ProductModel cycleModel)
        {
            return false;
        }

        if (_engine.HasProductActivity)
        {
            foreach (int channel in Enumerable.Range(1, 3).Where(_waterProofProfile.IsChannelEnabled))
            {
                string connectorId = _waterProofProfile.ConnectorForChannel(channel).Trim();
                if (connectorId.Length > 0 &&
                    cycleModel.Connectors.Any(connector => string.Equals(
                        connector.ConnectorId, connectorId, StringComparison.OrdinalIgnoreCase)) &&
                    _engine.TryGetLeakConnectorTriggerState(connectorId,
                        out _, out _))
                {
                    continue;
                }

                string error = $"CH{channel}: connector '{connectorId}' không có RET/RT/SEAL hoặc cặp IO nối sang connector khác trong THT.";
                _ = ObserveDetachedTaskAsync(HandleWaterProofConfigurationErrorAsync(cycleModel, error), "HandleWaterProofConfigurationErrorAsync");
                return true;
            }
        }

        int readyChannel = SelectReadyWaterProofChannel();
        if (readyChannel == 0)
            return false;

        WaterProofModelSettings readyProfile = _waterProofProfile.Clone();

        _waterProofCurrentRunProfile = readyProfile;
        SetProductionPhase(ProductionPhase.WaterProof);
        State = "ĐANG KIỂM TRA...";
        CaptureProductTestStartedAt();
        AddLog($"[WATERPROOF] Connector {string.Join(", ", ConfiguredWaterProofConnectorIds(readyProfile))} " +
               "đã có kết nối kích Leak hợp lệ; bắt đầu Leak trước khi toàn bộ thông mạch hoàn tất.");
        _ = RunEarlyWaterProofAsync(cycleModel, generation, readyProfile);
        return true;
    }

    private int SelectReadyWaterProofChannel()
    {
        return SelectReadyWaterProofGroup(Volatile.Read(ref _waterProofPassedChannelsMask));
    }

    // Return the first enabled channel only as a ready-group sentinel. No subset is run.
    private int SelectReadyWaterProofGroup(int passedMask)
    {
        int required = RequiredWaterProofChannelMask();
        if (required == 0 || (passedMask & required) == required) return 0;
        int[] channels = Enumerable.Range(1, 3).Where(_waterProofProfile.IsChannelEnabled).ToArray();
        return channels.All(channel => HasWaterProofConnectorTrigger(_waterProofProfile.ConnectorForChannel(channel)))
            ? channels[0] : 0;
    }

    private async Task RunEarlyWaterProofAsync(
        ProductModel cycleModel,
        long generation,
        WaterProofModelSettings runProfile)
    {
        CancellationToken ct = CurrentCycleToken();
        bool restartScan = false;
        try
        {
            if (!TryValidateWaterProofConnectorGate(cycleModel, out string gateError, runProfile))
            {
                await HandleWaterProofConfigurationErrorAsync(cycleModel, gateError);
                return;
            }

            await EnsureProductionScanForWaterProofAsync(ct);
            DateTime startedAt = DateTime.Now;
            await RunAutomaticWaterProofAsync(
                cycleModel, generation, ct, runProfile: runProfile);
            WaterProofRunResult? run = _lastWaterProofRun;
            if (run is null || _waterProofStage == WaterProofStage.Error ||
                !IsRuntimeContext(RuntimeMode.Production, generation) ||
                !ReferenceEquals(_model, cycleModel))
            {
                return;
            }

            int attempt = Interlocked.Increment(ref _waterProofRetestAttempt);
            CaptureWaterProofAttemptHistory(run, attempt, startedAt, DateTime.Now);
            if (ct.IsCancellationRequested ||
                !IsRuntimeContext(RuntimeMode.Production, generation) ||
                !ReferenceEquals(_model, cycleModel))
                return;

            RecordPassedWaterProofChannels(run);
            if (run.Passed && (Volatile.Read(ref _waterProofRemovedDuringRunMask) &
                run.Channels.Where(item => item.Enabled).Aggregate(0, (mask, item) => mask | (1 << (item.Channel - 1)))) == 0)
            {
                SetProductionPhase(ProductionPhase.Continuity);
                AddLog($"[WATERPROOF] PASS kênh {string.Join(",", run.Channels.Where(x => x.Enabled).Select(x => x.Channel))}; " +
                       "tiếp tục nhận các connector còn lại và kiểm tra thông mạch.");
            }
            else
            {
                _waterProofCurrentRunProfile = _waterProofProfile.Clone();
                ArmWaterProofRetestConnectorCycle();
                AddLog(run.Passed
                    ? "[WATERPROOF] PASS đo, nhưng connector đã mất kết nối trong lúc đo; chạy lại sau khi lắp lại connector."
                    : $"[WATERPROOF] FAIL kênh {string.Join(",", run.Channels.Where(x => x.Enabled && !x.Passed).Select(x => x.Channel))}; tháo/lắp bất kỳ connector Leak đã cấu hình để đo lại toàn bộ kênh.");
            }

            State = CurrentProductionPhase == ProductionPhase.Continuity
                ? "ĐANG KIỂM TRA..." : WaterProofConnectorWaitingState();
            restartScan = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AddLog("[WATERPROOF] Đã hủy Leak vì chu kỳ thay đổi.");
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "EarlyWaterProof");
        }
        finally
        {
            if (restartScan && IsRuntimeContext(RuntimeMode.Production, generation) &&
                ReferenceEquals(_model, cycleModel))
            {
                try
                {
                    await StartProductionScanAndVerifyFrameAsync(
                        CurrentCycleToken(), "WATERPROOF_CONNECTOR_COMPLETE");
                    if (CurrentProductionPhase is ProductionPhase.Continuity or ProductionPhase.WaterProof)
                        await InvokeUiAsync(() => ProcessEngineChangedOnUi(generation));
                }
                catch (Exception ex)
                {
                    EnterDeviceFault(ex, "EarlyWaterProof.RestartScan");
                }
            }
        }
    }

    private async Task<bool> RunAutomaticWaterProofAsync(
        ProductModel cycleModel,
        long generation,
        CancellationToken ct,
        bool masterValidation = false,
        string? masterLabel = null,
        WaterProofModelSettings? runProfile = null)
    {
        if (!IsWaterProofEnabledForCurrentModel())
        {
            AddLog("[WATERPROOF] Model không bật kiểm tra kín nước - bỏ qua UART leak.");
            return true;
        }

        if (Interlocked.CompareExchange(ref _waterProofRunning, 1, 0) != 0)
            throw new InvalidOperationException("Một chu trình kiểm tra kín nước khác đang chạy.");

        Interlocked.Exchange(ref _waterProofRemovedDuringRunMask, 0);
        string masterCycleId = _masterHistoryCycleId;
        try
        {
            WaterProofModelSettings profile = runProfile ?? _waterProofProfile;
            if (profile.EnabledChannelCount == 0)
                throw new InvalidOperationException("Model bật kiểm tra kín nước nhưng chưa chọn CH1/CH2/CH3.");

            if (!masterValidation)
                _lastWaterProofRun = null;

            // Một lượt Leak mới tuyệt đối không dùng lại baseline của sản phẩm trước.
            Array.Clear(
                _waterProofLivePressBaseline,
                0,
                _waterProofLivePressBaseline.Length);

            if (!masterValidation)
            {
                _cycleWaterProofStartedAt ??= DateTime.Now;
                _ = PersistActiveCycleStageAsync("LEAK_STARTED");
            }
            await InvokeUiAsync(() => OpenWaterProofWindow(cycleModel, profile));
            State = masterValidation ? $"{masterLabel} - ĐANG TEST LEAK" : "ĐANG KIỂM TRA...";
            if (masterValidation)
                MasterStatus = State;
            ShowWaterProofOperationPanel();
            SetWaterProofStage(WaterProofStage.Connecting, "ĐANG KẾT NỐI", "---");
            AddLog(
                $"[WATERPROOF] START model={cycleModel.ModelName} port={_productionSettings.WaterProofMachine.PortName} " +
                $"channels={string.Join(",", Enumerable.Range(1, 3).Where(profile.IsChannelEnabled).Select(x =>
                    string.IsNullOrWhiteSpace(profile.ConnectorForChannel(x))
                        ? $"CH{x}"
                        : $"CH{x}={profile.ConnectorForChannel(x)}"))}");

            WaterProofRunResult run;
            try
            {
                run = _waterProofRunOverride is not null
                    ? await _waterProofRunOverride(profile, ct)
                    : await _waterProof.RunTestAsync(
                    _productionSettings.WaterProofMachine,
                    profile,
                    progress => InvokeUi(() =>
                    {
                        bool currentContext = masterValidation
                            ? IsRuntimeContext(RuntimeMode.Production, generation) &&
                              !MasterApproved &&
                              ReferenceEquals(_model, cycleModel) &&
                              string.Equals(masterCycleId, _masterHistoryCycleId, StringComparison.Ordinal)
                            : IsProductionFaultContext(generation);
                        if (!ct.IsCancellationRequested && currentContext &&
                            ReferenceEquals(_model, cycleModel))
                            ApplyWaterProofProgress(progress);
                    }),
                    ct);
                ct.ThrowIfCancellationRequested();
                bool currentContext = masterValidation
                    ? IsRuntimeContext(RuntimeMode.Production, generation) &&
                      !MasterApproved &&
                      ReferenceEquals(_model, cycleModel) &&
                      string.Equals(masterCycleId, _masterHistoryCycleId, StringComparison.Ordinal)
                    : IsProductionFaultContext(generation);
                if (!currentContext || !ReferenceEquals(_model, cycleModel))
                    throw new OperationCanceledException("Leak cycle is no longer current.");
                if (!masterValidation)
                {
                    _lastWaterProofRun = run;
                    _cycleWaterProofCompletedAt = DateTime.Now;
                    _ = PersistActiveCycleStageAsync("LEAK_COMPLETED");
                    _cycleWaterProofSummary = BuildWaterProofHistorySummary(run);
                }
            }
            catch (OperationCanceledException)
            {
                CloseWaterProofWindow("CANCEL");
                throw;
            }
            catch (Exception ex)
            {
                if (masterValidation &&
                    (!IsRuntimeContext(RuntimeMode.Production, generation) || MasterApproved ||
                     !ReferenceEquals(_model, cycleModel) ||
                     !string.Equals(masterCycleId, _masterHistoryCycleId, StringComparison.Ordinal)))
                    throw new OperationCanceledException("Leak error belongs to a removed Master sample.", ex);
                if (ex is TimeoutException)
                    _waterProofWindowViewModel?.SetTimeout();
                else
                    _waterProofWindowViewModel?.SetComError();
                CloseWaterProofWindow(ex is TimeoutException ? "TIMEOUT" : "COM_ERROR");
                if (!_board.IsConnected)
                {
                    EnterDeviceFault(
                        new IOException("Bo D2XX mất kết nối trong công đoạn Leak.", ex),
                        "WaterProof.BoardDisconnected");
                    return false;
                }

                SetWaterProofStage(WaterProofStage.Error, "LỖI THIẾT BỊ LEAK", "ERROR");
                State = "LỖI THIẾT BỊ KÍN NƯỚC";
                AddLog($"[WATERPROOF] DEVICE ERROR: {ex.Message}");
                AddLog("[WATERPROOF] Không ghi PASS/FAIL sản phẩm vì đây là lỗi thiết bị leak UART.");

                try
                {
                    await _waterProof.DisconnectAsync();
                    AddLog("[WATERPROOF] Leak COM đã disconnect riêng; D2XX/scan production giữ nguyên.");
                }
                catch (Exception disconnectEx)
                {
                    AddLog($"[WATERPROOF] Không thể disconnect Leak COM sau lỗi: {disconnectEx.Message}");
                }
                RequestLeakReconnect(_productionSettings.WaterProofMachine);

                if (Application.Current is not null)
                    await InvokeUiAsync(() => LocalizedMessageBox.Show(TestViewLanguage,
                        ResolveOperatorDialogOwner(),
                        "Mất kết nối máy Leak. Cắm lại USB; phần mềm sẽ tự kết nối lại. Tháo/lắp lại sản phẩm để kiểm tra tiếp.",
                        "KIỂM TRA MÁY LEAK",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error));

                if (!masterValidation)
                    ArmWaterProofEquipmentErrorRemovalWait();
                try
                {
                    await StartProductionScanAndVerifyFrameAsync(
                        CurrentCycleToken(),
                        "WATERPROOF_DEVICE_ERROR");
                    if (!masterValidation && _waitForProductRelease)
                        State = "LỖI THIẾT BỊ LEAK - CHỜ THÁO SẢN PHẨM";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception scanEx)
                {
                    if (generation == Volatile.Read(ref _runtimeGeneration) && ReferenceEquals(_model, cycleModel))
                        EnterDeviceFault(scanEx, "WaterProofRecovery.RestartD2XX");
                }
                return false;
            }

            // Chờ UI/result collection cập nhật xong trước khi ghi history hoặc dựng popup FAIL.
            // Nếu chỉ BeginInvoke rồi chạy tiếp, FaultConfirmation có thể nhận danh sách rỗng.
            await ApplyWaterProofFinalResultAsync(run);
            // Giữ 3 ô kết quả chính thức trên JIG sau Leak PASS/FAIL.
            // ProductRemoved mới là owner của việc đóng UI bình thường.
            if (run.Passed)
            {
                AddLog("[WATERPROOF] PASS - tất cả kênh được bật đều đạt.");
                return true;
            }
            AddLog(masterValidation
                ? $"[{masterLabel}-LEAK] FAIL - bắt buộc tháo/lắp connector Leak để test lại."
                : "[WATERPROOF] FAIL - chờ continuity đầy đủ hoặc thao tác tháo/lắp connector để test lại.");
            return false;
        }
        finally
        {
            // RESULT chính thức đặt IsRunning=false và phải còn nhìn thấy cho
            // tới lúc tháo JIG. Chỉ run chưa hoàn tất/cancel mới đóng tại đây.
            if (_waterProofWindowViewModel?.IsRunning == true)
                CloseWaterProofWindow("CANCEL");

            Interlocked.Exchange(ref _waterProofRunning, 0);
            AddLog($"[WATERPROOF] RUN FLAG RELEASED waterProofRunning={Volatile.Read(ref _waterProofRunning)}");
        }
    }

    private bool IsProductPresenceStableForCompletion
    {
        get
        {
            if (!MasterApproved)
                return true;
            if (!_board.IsConnected)
            {
                _productPresenceStability.Reset();
                return false;
            }
            return _productPresenceStability.IsConfirmed(
                Volatile.Read(ref _runtimeGeneration), Volatile.Read(ref _productionUiCycleEpoch));
        }
    }

    private bool ObserveProductPresenceForCompletion(ScanFrame frame, long generation, long timestamp)
    {
        if (!MasterApproved || !IsRuntimeContext(RuntimeMode.Production, generation) ||
            CurrentProductionPhase != ProductionPhase.Continuity || !_cycleActive)
            return false;
        if (!frame.Complete || frame.UnknownBytes != 0 || !frame.TerminatorKnown)
        {
            _productPresenceStability.Reset();
            return false;
        }

        ProductionElectricalSnapshot electrical = _engine.GetProductionElectricalSnapshot();
        if (electrical.FrameSequence != frame.Sequence || electrical.ScanGeneration != frame.ScanGeneration)
            return false;

        ProductPresenceStabilityTransition transition = _productPresenceStability.Observe(
            electrical.ProductEvidence && electrical.RealtimeEvaluationEnabled,
            timestamp, generation, Volatile.Read(ref _productionUiCycleEpoch),
            frame.ScanGeneration, frame.Sequence, out double elapsedMs, out int frames);
        if (transition != ProductPresenceStabilityTransition.None)
        {
            string message = transition switch
            {
                ProductPresenceStabilityTransition.Started => "candidate started",
                ProductPresenceStabilityTransition.Cancelled => $"candidate cancelled: signal lost after {elapsedMs:0} ms",
                _ => $"stable confirmed: {elapsedMs:0} ms, {frames} consecutive frames"
            };
            AsyncFileLogService.Current.Performance($"PRODUCT_PRESENT {message}");
        }
        return transition == ProductPresenceStabilityTransition.Confirmed;
    }

    private async Task StartAutomaticPostContinuityAfterPresentationAsync(long generation, long cycleEpoch)
    {
        // Let the current binding/presentation update finish before starting
        // persistence, label preparation and the PASS sequence on the UI thread.
        await System.Windows.Threading.Dispatcher.Yield(
            System.Windows.Threading.DispatcherPriority.Background);
        if (!IsRuntimeContext(RuntimeMode.Production, generation) ||
            cycleEpoch != Volatile.Read(ref _productionUiCycleEpoch))
            return;
        await RunAutomaticPostContinuityAsync();
    }

    private async Task RunAutomaticPostContinuityAsync()
    {
        await WaitForResistanceRecoveryAsync(CurrentCycleToken());
        if (IsDeviceFault || !_cycleActive || _model is null)
            return;

        if (!IsProductPresenceStableForCompletion)
        {
            Interlocked.Exchange(ref _postContinuityStarted, 0);
            return;
        }

        ProductModel cycleModel = _model;
        long generation = Volatile.Read(ref _runtimeGeneration);
        CancellationToken ct = CurrentCycleToken();
        if (ct.IsCancellationRequested)
            return;

        long passLedRequest = 0;
        bool committedPass = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (CurrentProductionPhase != ProductionPhase.Continuity ||
                !_cycleActive ||
                !_engine.ContinuityPassed ||
                _engine.HasWiringFault ||
                !_engine.ReadyToEvaluateProductFaults)
            {
                Interlocked.Exchange(ref _postContinuityStarted, 0);
                AddLog(
                    "[AUTO-R] Abort post-continuity: " +
                    $"phase={CurrentProductionPhase} cycleActive={_cycleActive} " +
                    $"continuityPassed={_engine.ContinuityPassed} hasWiringFault={_engine.HasWiringFault} " +
                    $"readyToEvaluate={_engine.ReadyToEvaluateProductFaults}");
                return;
            }

            AsyncFileLogService.Current.Performance(
                $"PASS_LATENCY T_POST_CONTINUITY_TASK_START cycle={_activeCycleId}");
            _cycleContinuityCompletedAt ??= DateTime.Now;
            if (IsWaterProofEnabledForCurrentModel() &&
                Volatile.Read(ref _preContinuityWaterProofPassed) == 0)
            {
                Interlocked.Exchange(ref _postContinuityStarted, 0);
                AddLog("[WATERPROOF] Chờ các kênh Leak của connector được cấu hình PASS trước kết quả sản phẩm.");
                return;
            }
            _ = PersistActiveCycleStageAsync("CONTINUITY_COMPLETED");
            AddLog("Toàn bộ mạng I/O đã đạt theo model THT.");
            AddLog($"[AUTO-R] Continuity complete = {_engine.ContinuityPassed}");
            AddLog($"[AUTO-R] Continuity passed = {_engine.ContinuityPassed}");
            AddLog($"[AUTO-R] Wrong/Short active = {_engine.HasWiringFault}");
            AddLog($"[AUTO-R] Resistance setting enabled = {IsResistanceEnabledForModel(_model)}");
            AddLog($"[AUTO-R] Model resistance step count = {_model.ResistanceSteps.Count}");
            List<ResistanceStep> configuredResistanceSteps =
                ResistanceMeasurementPlan.BuildEnabledSteps(_productionSettings);
            AddLog($"[AUTO-R] Selected channel count = {configuredResistanceSteps.Count}");
            AddLog($"[AUTO-R] Selected channels = {string.Join(",", configuredResistanceSteps.Select(step => $"CH{step.Channel}"))}");
            // Không tạo trạng thái trung gian trên bảng lớn. Người vận hành chỉ
            // thấy CHỜ LẮP -> ĐANG KIỂM TRA -> PASS.

            if (IsResistanceEnabledForModel(_model))
            {
                if (!_cycleActive || !_engine.ContinuityPassed || _engine.HasWiringFault)
                {
                    Interlocked.Exchange(ref _postContinuityStarted, 0);
                    AddLog("[AUTO-R] Hủy đo điện trở vì trạng thái wiring đổi trước Resistance.");
                    return;
                }

                _cycleResistanceStartedAt ??= DateTime.Now;
                _ = PersistActiveCycleStageAsync("RESISTANCE_STARTED");
                SetProductionPhase(ProductionPhase.Resistance);
                State = "KIỂM TRA ĐIỆN TRỞ";
                AddLog("[AUTO-R] Trigger automatic resistance = YES");
                if (_productionSettings.PageDelay > 0)
                {
                    AsyncFileLogService.Current.Performance(
                        $"RESISTANCE_PAGE_DELAY_SKIPPED configured_ms={Math.Clamp(_productionSettings.PageDelay, 0, 5000)}");
                }

                PrepareResistanceRows(_model);
                SelectedOperationTabIndex = 1;
                AddLog("[AUTO-R] Switching TestWindow to resistance view");

                await EnsureKeysightConnectedAsync();
                // TestEngine owns STOP_SCAN and the resistance route sequence.
                // Suspend first so the watchdog treats IsScanning=false as the
                // intentional AUTO-R phase until a later production START.
                _scanSupervisor.Suspend("Resistance");

                List<ResistanceResult> results =
                    await _engine.MeasureResistanceAsync(
                        result =>
                        {
                            if (!ct.IsCancellationRequested && ReferenceEquals(_model, cycleModel) &&
                                IsRuntimeContext(RuntimeMode.Production, generation))
                                UpdateProductionResistanceRows([result]);
                        },
                        ct, deferSuccessfulRecovery: true,
                        publishProductionChannel: async () =>
                        {
                            if (Application.Current?.Dispatcher is { } dispatcher)
                                await dispatcher.InvokeAsync(() => { },
                                    System.Windows.Threading.DispatcherPriority.Background, ct);
                        });

                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_model, cycleModel) || !IsRuntimeContext(RuntimeMode.Production, generation))
                    return;
                UpdateProductionResistanceRows(results);
                _cycleResistanceCompletedAt = DateTime.Now;
                _ = PersistActiveCycleStageAsync("RESISTANCE_COMPLETED");

                AddLog(
                    $"Hoàn thành {results.Count}/{configuredResistanceSteps.Count} " +
                    "phép đo điện trở.");

                if (results.Count != configuredResistanceSteps.Count ||
                    Resistance.Any(x => !x.Passed))
                {
                    _cycleActive = false;
                    SetProductionPhase(ProductionPhase.WaitingFaultConfirmation);
                    FaultDetail[] resistanceFaults = results.Where(item => !item.Passed)
                        .Select(CreateResistanceFaultDetail).ToArray();
                    bool committed = await RecordCompletedProductAsync(
                        false,
                        FaultTypeCatalog.DisplayName(ProductFaultType.ResistanceOutOfRange),
                        cycleModel,
                        generation,
                        ct, resistanceFaults);
                    if (!committed)
                    {
                        Interlocked.Exchange(ref _postContinuityStarted, 0);
                        AddLog("Resistance FAIL chưa commit; bỏ qua popup/eject để không tạo sản phẩm mất traceability.");
                        if (!IsPersistenceFault)
                        {
                            await RecoverAfterUncommittedFailAsync(
                                cycleModel,
                                generation,
                                ct,
                                "RESISTANCE_FAIL");
                        }
                        return;
                    }

                    State = FaultDisplayFormatter.OperatorInstruction(ProductFaultType.ResistanceOutOfRange);
                    RaiseTestStatistics();
                    AddLog("Điện trở không đạt. Không chạy relay PASS.");

                    if (!_productionSettings.WiringFaultConfirmationEnabled)
                    {
                        try
                        {
                            await ArmFaultRemovalWithoutConfirmationAsync(
                                cycleModel,
                                "RESISTANCE_FAIL");
                        }
                        catch (Exception ex)
                        {
                            EnterDeviceFault(ex, "ResistanceFail.NoConfirmationRemoval");
                        }
                        return;
                    }

                    ShowFaultConfirmationDialog(resistanceFaults, cycleModel);
                    SelectedOperationTabIndex = 0;

                    try
                    {
                        State = "ĐANG MỞ JIG HÀNG LỖI";
                        await _engine.EjectFaultProductAsync();
                        AddLog($"Resistance FAIL đã xác nhận: {FaultJigRelayText()} pulse rồi OFF; không chạy MARKING PASS.");

                        ArmFaultProductRemoval(cycleModel);
                        await StartProductionScanAndVerifyFrameAsync(
                            CurrentCycleToken(),
                            "RESISTANCE_FAIL_CONFIRM_RELAY");
                        // Callback frame đầu tiên có thể đã xác nhận ProductRemoved
                        // và đưa chu kỳ về READY. Không được ghi đè READY bằng trạng
                        // thái FAIL sau khi hộp thoại đã được người vận hành xác nhận.
                        State = _waitForFaultProductRemoval
                            ? FaultRemovalWaitingText(cycleModel)
                            : "LẮP SẢN PHẨM";
                    }
                    catch (Exception ex)
                    {
                        EnterDeviceFault(ex, "ResistanceFail.EjectOrScan");
                    }
                    return;
                }

                AddLog("Tất cả phép đo điện trở PASS.");
            }
            else
            {
                AddLog("[AUTO-R] Trigger automatic resistance = NO");
                AddLog("Model không yêu cầu đo điện trở - bỏ qua Keysight.");
            }

            bool waterProofCompleted = IsWaterProofEnabledForCurrentModel() &&
                Volatile.Read(ref _preContinuityWaterProofPassed) != 0;

            SetProductionPhase(ProductionPhase.Completed);
            bool passUiTriggered = false;
            long passUiTimestamp = 0;
            DateTime? passResultAt = null;
            void TriggerPassUi()
            {
                if (passUiTriggered)
                    return;

                passUiTriggered = true;
                passUiTimestamp = Stopwatch.GetTimestamp();
                InvokeUi(PublishProductionPassPresentation);
                SynchronizeFaultRows(Array.Empty<FaultRow>());
                if (waterProofCompleted) ShowFinalWaterProofResults();
                AsyncFileLogService.Current.Performance(
                    $"PASS_LATENCY T_PASS_UI cycle={_activeCycleId}");
                _sound.SetWiringFaultAlarm(false);
                StartProductionPassSound(resistancePassed: IsResistanceEnabledForModel(cycleModel));
                AddLog("PASS - continuity/điện trở/kín nước theo cấu hình đã đạt; chuẩn bị chuỗi relay MARKING/JIG.");
            }

            // Relay chạy sau theo cấu hình Production Settings. Tuyệt đối không
            // cho relay PASS chạy trong lúc/ngay sau khi que dò còn tạo tín hiệu.
            // Quan trọng hơn: kết quả PASS phải commit SQLite DURABLE trước khi
            // MARKING/JIG được phép tác động, để không có sản phẩm đã eject nhưng
            // lịch sử lại mất khi DB/schema/ổ đĩa lỗi.
            await WaitForProbeRelayInterlockAsync(ct);
            if (IsWaterProofEnabledForCurrentModel() &&
                Volatile.Read(ref _preContinuityWaterProofPassed) == 0)
            {
                Interlocked.Exchange(ref _postContinuityStarted, 0);
                SetProductionPhase(ProductionPhase.Continuity);
                State = "ĐANG KIỂM TRA...";
                AddLog("[WATERPROOF] Chặn PASS sản phẩm: connector Leak đã tháo, cần chạy lại Leak.");
                return;
            }
            // Continuity đã được chốt trước khi vào bước điện trở cuối cùng.
            // Các thao tác đo có thể dừng scan nên dùng snapshot đã xác nhận.
            bool continuityLatchedForFinalPass = _cycleContinuityCompletedAt.HasValue;
            if (!_cycleActive ||
                (!continuityLatchedForFinalPass &&
                 (!_engine.ContinuityPassed || _engine.HasWiringFault)))
            {
                Interlocked.Exchange(ref _postContinuityStarted, 0);
                State = "ĐANG KIỂM TRA...";
                AddLog("Đã hủy chuỗi relay PASS vì trạng thái I/O thay đổi sau đầu dò.");
                return;
            }

            if (!_engine.CanCompletePass(Resistance, continuityLatchedForFinalPass))
            {
                await HandleFinalPassRejectedAsync(cycleModel, generation, ct);
                return;
            }

            passResultAt = DateTime.Now;
            bool passCommitted = await RecordCompletedProductAsync(
                true,
                "PASS",
                cycleModel,
                generation,
                ct,
                resultAtOverride: passResultAt);
            if (!passCommitted)
            {
                Interlocked.Exchange(ref _postContinuityStarted, 0);
                if (!IsPersistenceFault)
                {
                    await RecoverAfterUncommittedFailAsync(
                        cycleModel,
                        generation,
                        ct,
                        "PASS_COMMIT_REJECTED");
                }
                return;
            }

            // PASS đã durable. Âm thanh chạy song song, không giữ chuỗi relay.
            committedPass = true;
            passLedRequest = BeginPassStatusLedPresentation(generation);
            TriggerPassUi();
            long passRelaySequenceStartedTimestamp = Stopwatch.GetTimestamp();
            await PauseProductionScanForFinalPassAsync(ct);
            if (!ReferenceEquals(_model, cycleModel) || !IsRuntimeContext(RuntimeMode.Production, generation) ||
                ct != CurrentCycleToken() || !_cycleActive)
                return;
            await WaitForProbeRelayInterlockAsync(ct);
            bool ok = await _engine.CompletePassAsync(
                Resistance,
                onPassStarted: () => AddLog(PassRelaySequenceText() + " bắt đầu."),
                continuityAlreadyValidated: continuityLatchedForFinalPass,
                ct: ct);

            if (!ok)
            {
                // Không được đổi PASS đã commit thành FAIL. Giữ outputs safe và
                // khóa vòng đời để người vận hành xử lý sản phẩm đang trong JIG.
                _cycleActive = false;
                SetProductionPhase(ProductionPhase.EquipmentError);
                SetProductRemovalPending(true);
                await _board.AllRelaysOffAsync(CancellationToken.None);
                State = "PASS ĐÃ LƯU - RELAY BỊ CHẶN";
                AddLog("PASS đã commit SQLite nhưng chuỗi relay bị từ chối; không ghi FAIL/không cộng lại kết quả.");
                return;
            }

            AddLog("Chuỗi PASS hoàn tất: " + PassRelaySequenceText() + " -> tất cả relay OFF.");
            RaiseTestStatistics();

            bool rearmAfterRemoval = ShouldRestartAfterPass(
                _settings.Test.AutoRestartAfterPass,
                waterProofCompleted);
            Interlocked.Exchange(ref _rearmAfterProductRemoval, rearmAfterRemoval ? 1 : 0);
            if (!rearmAfterRemoval)
                SelectedOperationTabIndex = 0;

            // CompletePassAsync đã đưa relay về OFF. ARM chờ tháo ngay trước
            // mọi I/O tiếp theo để lỗi restart scan không thể đổi PASS thành đỏ
            // hoặc giữ màn hình ở bảng kết quả Leak.
            ArmPassProductRemovalWait();

            if (passUiTimestamp != 0)
            {
                double passToReadyMs = Stopwatch.GetElapsedTime(passUiTimestamp).TotalMilliseconds;
                AsyncFileLogService.Current.Performance(
                    $"PASS_LATENCY T_PASS_TO_WAIT_REMOVE cycle={_activeCycleId} duration_ms={passToReadyMs:0.###}");
                AddLog($"PASS -> CHỜ THÁO: {passToReadyMs:0} ms; đã ARM ProductRemoved.");
            }

            try
            {
                await PassRelayDeadline.DelayUntilAsync(
                    _engine.LastPassRelayOffTimestamp,
                    ProductionTimingPolicy.PassFinalRelayOffToStartScanMs,
                    ct);
                await StartProductionScanAndVerifyFrameAsync(ct, "PASS_RELAY_SEQUENCE");
                long sequenceStopTimestamp = passRelaySequenceStartedTimestamp;
                long sequenceStartTimestamp = Stopwatch.GetTimestamp();
                if (_board is IBoardCommandTimingDiagnostics timing &&
                    timing.LastStopScanTxTimestamp > 0 &&
                    timing.LastStartScanTxTimestamp >= timing.LastStopScanTxTimestamp)
                {
                    sequenceStopTimestamp = timing.LastStopScanTxTimestamp;
                    sequenceStartTimestamp = timing.LastStartScanTxTimestamp;
                }

                double stopToStartMs = Stopwatch.GetElapsedTime(
                    sequenceStopTimestamp,
                    sequenceStartTimestamp).TotalMilliseconds;
                long finalRelayOffTimestamp = _engine.LastPassRelayOffTimestamp;
                double finalOffToStartMs = finalRelayOffTimestamp > 0 &&
                    sequenceStartTimestamp >= finalRelayOffTimestamp
                        ? Stopwatch.GetElapsedTime(
                            finalRelayOffTimestamp,
                            sequenceStartTimestamp).TotalMilliseconds
                        : 0;
                AsyncFileLogService.Current.Performance(
                    $"PASS_RELAY_TIMING event=SEQUENCE_COMPLETE " +
                    $"stop_to_start_ms={stopToStartMs:0.###} " +
                    $"final_off_to_start_ms={finalOffToStartMs:0.###}");
                // Ignore bootstrap frames until the scan supervisor has accepted
                // the current generation; then two clean frames can confirm an
                // operator who removed the product before topology reacquisition.
                MarkPassRemovalScanReady();
                AddLog("Đã restart scan. Chờ nhả sản phẩm/jig trước chu kỳ tiếp theo.");
            }
            catch (Exception ex)
            {
                // PASS đã commit nên không đổi thành FAIL. DeviceFault khóa
                // phiên và yêu cầu khởi động lại; không thử hồi sinh scan.
                AddLog($"PASS đã lưu; restart scan chờ tháo chưa thành công: {ex.Message}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (ct == CurrentCycleToken() && ReferenceEquals(_model, cycleModel) && IsRuntimeContext(RuntimeMode.Production, generation) &&
                CurrentProductionPhase == ProductionPhase.Resistance && State == "PASS")
                State = "ĐANG KIỂM TRA...";
            AddLog("Chu trình cũ đã được hủy sạch.");
            return;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            EnterDeviceFault(ex, "RunAutomaticPostContinuity");
            return;
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "RunAutomaticPostContinuity");
        }
        finally
        {
            EndPassStatusLedPresentation(passLedRequest);
            if (!committedPass && _engine.HasDeferredResistanceRecovery)
            {
                try
                {
                    _scanSupervisor.Suspend("UncommittedResistanceRecovery");
                    await _engine.CompleteDeferredResistanceRecoveryAsync();
                    if (!_lifetimeCts.IsCancellationRequested && !IsDeviceFault &&
                        generation == Volatile.Read(ref _runtimeGeneration) && ReferenceEquals(_model, cycleModel))
                        await StartProductionScanAndVerifyFrameAsync(_lifetimeToken, "UNCOMMITTED_RESISTANCE_RECOVERY");
                }
                catch (Exception ex) { EnterDeviceFault(ex, "UncommittedResistanceRecovery"); }
            }
        }
    }

    private async Task HandleFinalPassRejectedAsync(
        ProductModel cycleModel,
        long generation,
        CancellationToken ct)
    {
        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingFaultConfirmation);
        State = "CHƯA ĐẠT";
        SelectedOperationTabIndex = 0;

        try
        {
            if (_board.IsConnected)
            {
                await StopScanIntentionallyAsync("FinalPassRejected");
                await _board.AllRelaysOffAsync();
            }
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "FinalPassRejected.StopBoard");
            return;
        }

        FaultDetail[] faults = BuildFinalPassRejectionFaults(cycleModel);
        bool committed = await RecordCompletedProductAsync(
            false,
            "CHƯA ĐẠT",
            cycleModel,
            generation,
            ct,
            faults);
        if (!committed)
        {
            Interlocked.Exchange(ref _postContinuityStarted, 0);
            AddLog("Final PASS rejection không commit được; không mở popup/eject để không tạo sản phẩm mất traceability.");
            if (!IsPersistenceFault)
            {
                await RecoverAfterUncommittedFailAsync(
                    cycleModel,
                    generation,
                    ct,
                    "FINAL_PASS_REJECT");
            }
            return;
        }

        AddLog(
            "[NG-DIALOG] " +
            $"CycleId={_activeCycleId} Reason=FinalPassRejected " +
            $"ContinuityPassed={_engine.ContinuityPassed} " +
            $"Resistance={Resistance.Count}/{ResistanceMeasurementPlan.BuildEnabledSteps(_productionSettings).Count}");

        if (!_productionSettings.WiringFaultConfirmationEnabled)
        {
            try
            {
                await ArmFaultRemovalWithoutConfirmationAsync(
                    cycleModel,
                    "FINAL_PASS_REJECT");
            }
            catch (Exception ex)
            {
                EnterDeviceFault(ex, "FinalPassRejected.NoConfirmationRemoval");
            }
            return;
        }

        ShowFaultConfirmationDialog(faults, cycleModel);

        try
        {
            State = "ĐANG MỞ JIG HÀNG LỖI";
            await _engine.EjectFaultProductAsync();
            AddLog($"Final PASS rejection đã xác nhận: {FaultJigRelayText()} pulse rồi OFF; không chạy MARKING PASS.");

            ArmFaultProductRemoval(cycleModel);
            await StartProductionScanAndVerifyFrameAsync(
                CurrentCycleToken(),
                "FINAL_PASS_REJECT_CONFIRM_RELAY");
            State = _waitForFaultProductRemoval
                ? FaultRemovalWaitingText(cycleModel)
                : "LẮP SẢN PHẨM";
        }
        catch (Exception ex)
        {
            EnterDeviceFault(ex, "FinalPassRejected.EjectOrScan");
        }
    }

    private async Task RecoverAfterUncommittedFailAsync(
        ProductModel cycleModel,
        long generation,
        CancellationToken cycleToken,
        string reason)
    {
        _sound.SetWiringFaultAlarm(false);
        _latchedWiringFaultRows = [];
        _latchedWiringFaultDetails = [];
        _waitForFaultProductRemoval = false;

        bool currentProductionContext =
            !cycleToken.IsCancellationRequested &&
            ReferenceEquals(_model, cycleModel) &&
            IsRuntimeContext(RuntimeMode.Production, generation) &&
            Volatile.Read(ref _probeSessionActive) == 0 &&
            MasterApproved;

        AddLog(
            $"[FAIL-RECOVERY] Reason={reason} CurrentContext={currentProductionContext} " +
            $"ResultCommitted={Volatile.Read(ref _resultRecordedThisCycle) != 0} " +
            $"InlineProbeIo={Volatile.Read(ref _inlineProbeContactIo)} " +
            $"TokenCanceled={cycleToken.IsCancellationRequested}");

        if (!currentProductionContext)
            return;

        // Không được cộng FAIL lần hai hoặc mở popup lặp. Tuy nhiên chu kỳ cũng
        // không được nằm vĩnh viễn ở KHÔNG ĐẠT: scan lại và bắt buộc xác nhận
        // tháo toàn bộ sản phẩm trước khi ResetFullCycleAfterProductRemoved().
        Interlocked.Exchange(ref _passRemovalArmed, 0);
        _waitForProductRelease = true;
        SetProductRemovalPending(true);
        Interlocked.Exchange(ref _removalMonitoringFromMain, 0);
        _cycleActive = true;
        SetProductionPhase(ProductionPhase.WaitingProductRemoval);
        State = "CHỜ THÁO SẢN PHẨM";

        try
        {
            await StartProductionScanAndVerifyFrameAsync(
                CurrentCycleToken(),
                reason + "_UNCOMMITTED_RECOVERY");
        }
        catch (Exception ex)
        {
            AddLog($"Không thể phục hồi scan sau {reason}: {ex.Message}");
        }
    }

    private FaultDetail[] BuildFinalPassRejectionFaults(ProductModel model)
    {
        FaultDetail[] captured = CaptureFaultDetails().ToArray();
        if (captured.Length > 0)
            return captured;

        int expectedResistanceCount = ResistanceMeasurementPlan.BuildEnabledSteps(_productionSettings).Count;
        string failedResistance = string.Join(
            ", ",
            Resistance.Where(item => !item.Passed).Select(item => $"{item.Name}={item.ResultText}"));
        string resistanceDetail = string.IsNullOrWhiteSpace(failedResistance)
            ? $"Resistance {Resistance.Count}/{expectedResistanceCount}"
            : $"Resistance {Resistance.Count}/{expectedResistanceCount}: {failedResistance}";

        return
        [
            new FaultDetail
            {
                Type = ProductFaultType.None,
                Message =
                    "Điều kiện PASS cuối cùng đã thay đổi trước khi chạy relay. " +
                    $"Continuity={_engine.ContinuityPassed}; " +
                    $"Network={PassedNetworkCount}/{ExpectedNetworkCount}; {resistanceDetail}."
            }
        ];
    }

    public void RequireApplicationRestartAfterBoardSettingsChange()
    {
        if (!_board.IsConnected)
        {
            ReportBoardUnavailableForOperatorAction("BoardSettingsChanged.NoBoard");
            return;
        }
        EnterDeviceFault(
            new InvalidOperationException(
                "Loại bo đã thay đổi trong Cài đặt. Cần thoát và mở lại ứng dụng để áp dụng bằng lifecycle mới."),
            "BoardSettingsChanged");
    }

    public void RefreshProductionConfiguration()
    {
        int maxIo = _model?.MaxIo ?? 0;
        if (_model is not null)
        {
            int configuredMasterFaults = ProductionConfigService.GetMasterSampleRequiredCount(_productionSettings, _model);
            if (configuredMasterFaults != _masterWrongWiringRequiredCount || ProductionConfigService.GetMasterOpenFaultRequiredCount(_productionSettings, _model) != _masterOpenRequiredCount || ProductionConfigService.GetMasterSelectedFaultSamples(_productionSettings, _model) != _masterSelectedFaultSamples)
                ResetMasterGateForModel();
        }
        _board.ConfigureActiveScanRange(maxIo);
        InvokeUi(RebuildActiveCards);
        LoadWaterProofProfileForCurrentModel();
        RefreshProductionUiSettings();
        AddLog(
            $"Đã nạp lại cấu hình production: model max IO {maxIo}, LOTNO {Lot}; " +
            $"{_board.Capacity}.");
    }

    public async Task ApplySavedDiscardContactsAsync(string modelPath, int first, int second)
    {
        if (_model is null || string.IsNullOrWhiteSpace(_model.SourcePath) || !string.Equals(Path.GetFullPath(_model.SourcePath), Path.GetFullPath(modelPath), StringComparison.OrdinalIgnoreCase)) return;
        _model.DiscardContactIo = first == 0 ? [] : [first, second];
        RaiseHomeEquipmentPresentation();
        await EnsureContinuousProductionScanAsync();
    }

    public void RefreshProductionSettingsOnly()
    {
        if (_model is not null)
        {
            int configuredMasterFaults = ProductionConfigService.GetMasterSampleRequiredCount(_productionSettings, _model);
            if ((configuredMasterFaults != _masterWrongWiringRequiredCount || ProductionConfigService.GetMasterOpenFaultRequiredCount(_productionSettings, _model) != _masterOpenRequiredCount || ProductionConfigService.GetMasterSelectedFaultSamples(_productionSettings, _model) != _masterSelectedFaultSamples) && !IsManualModeActive)
            {
                ResetMasterGateForModel();
                AddLog($"Cấu hình Số lỗi Master thay đổi -> reset Master Gate về 0/{configuredMasterFaults}.");
            }
        }

        LoadWaterProofProfileForCurrentModel();
        RefreshProductionUiSettings();
        State = ReadyStateForCurrentModel();
        AddLog("Đã áp dụng cấu hình mềm; không restart scan và không reconnect FTDI.");
    }

    /// <summary>
    /// V12.9: áp dụng thay đổi card xuống tận runtime. Scan cũ bị dừng,
    /// generation transport bị invalidate, RX được purge bởi command D2XX,
    /// decoder/card UI được dựng lại rồi scan nền được khởi động lại.
    /// Không đóng/mở FTDI.
    /// </summary>
    public async Task RefreshProductionConfigurationAsync(bool forceNativeRestart = false)
    {
        await WaitForResistanceRecoveryAsync(_lifetimeToken);
        LastProductionConfigurationSyncSucceeded = false;
        LastProductionConfigurationSyncMessage = string.Empty;
        if (IsDeviceFault)
        {
            LastProductionConfigurationSyncMessage = "Bo đang ở trạng thái lỗi thiết bị.";
            return;
        }

        Interlocked.Exchange(ref _hardwareReconfigurationActive, 1);
        try
        {
            int maxIo = _model?.MaxIo ?? 0;
            bool wasScanning = _board.IsScanning;
            RuntimeMode runtimeMode = CurrentRuntimeMode;
            BoardScanMode resumeMode = runtimeMode == RuntimeMode.Probe
                ? BoardScanMode.Probe
                : BoardScanMode.Production;

            _board.ConfigureActiveScanRange(maxIo);
            BoardCapacity requestedActiveCapacity = _board.Capacity;
            State = $"ĐANG ĐỒNG BỘ {requestedActiveCapacity.ScanCardCount} CARD...";
            BoardCapacity? appliedActiveCapacity = _board.AppliedScanCapacity;
            bool activeCapacityChanged = appliedActiveCapacity is null ||
                appliedActiveCapacity.StartScanParameter != requestedActiveCapacity.StartScanParameter ||
                appliedActiveCapacity.TotalIoCapacity != requestedActiveCapacity.TotalIoCapacity;
            bool restartRequired = activeCapacityChanged || forceNativeRestart;

            if (restartRequired)
                _scanSupervisor.Suspend("ProductionReconfigure");

            ClearInlineProbeContactsState(clearLastSeen: true);
            InvokeUi(ClearInlineProbeDisplay);
            _sound.SetWiringFaultAlarm(false);
            _engine.ClearTransientWiringFaults();

            if (_board.IsConnected && wasScanning && restartRequired)
            {
                await StopScanIntentionallyAsync("ProductionReconfigure");
                await _board.AllRelaysOffAsync();
            }

            InvokeUi(RebuildActiveCards);
            LoadWaterProofProfileForCurrentModel();
            RefreshProductionUiSettings();

            if (_model is not null)
            {
                int configuredMasterFaults = ProductionConfigService.GetMasterSampleRequiredCount(
                    _productionSettings,
                    _model);
                if (configuredMasterFaults != _masterWrongWiringRequiredCount || ProductionConfigService.GetMasterOpenFaultRequiredCount(_productionSettings, _model) != _masterOpenRequiredCount || ProductionConfigService.GetMasterSelectedFaultSamples(_productionSettings, _model) != _masterSelectedFaultSamples)
                {
                    ResetMasterGateForModel();
                    AddLog($"Cấu hình Số lỗi Master thay đổi -> reset Master Gate về 0/{configuredMasterFaults}.");
                }
            }

            if (_board.IsConnected && restartRequired &&
                _board.ScanCapacity.IsModelWithinInstalledCapacity)
            {
                if (resumeMode == BoardScanMode.Production)
                {
                    await _scanSupervisor.EnsureProductionScanAsync(
                        maxIo,
                        _lifetimeToken);
                }
                else
                {
                    await _board.StartScanAsync(resumeMode, _lifetimeToken);
                }
            }

            // Chỉ Production đang ARM mới được nối lại engine. Background vẫn chỉ scan nền.
            _engine.SetFrameProcessingEnabled(
                runtimeMode == RuntimeMode.Production &&
                Volatile.Read(ref _probeSessionActive) == 0 &&
                (MasterApproved || IsMasterSequenceActive));

            AddLog(
                $"Đã reconfigure card runtime không đóng/mở FTDI: {_board.Capacity}; " +
                $"resume={resumeMode}, wasScanning={wasScanning}, restart={restartRequired}.");
            if (restartRequired && resumeMode == BoardScanMode.Production)
            {
                LastProductionConfigurationSyncMessage =
                    $"Đã gửi cấu hình {_board.Capacity.ScanCardCount} card; đang xác nhận frame nền.";
                State = $"ĐANG ĐỒNG BỘ {_board.Capacity.ScanCardCount} CARD...";
                _ = ObserveDetachedTaskAsync(ConfirmProductionConfigurationFrameAsync(requestedActiveCapacity), "ConfirmProductionConfigurationFrameAsync");
            }
            else
            {
                LastProductionConfigurationSyncSucceeded = true;
                LastProductionConfigurationSyncMessage =
                    $"Đã áp dụng {_board.Capacity.ScanCardCount} card / {_board.Capacity.TotalIoCapacity} IO.";
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _scanSupervisor.Suspend("ProductionReconfigureFailed");
            LastProductionConfigurationSyncMessage =
                $"Chưa đồng bộ được cấu hình card: {ex.Message}";
            State = "CHƯA ĐỒNG BỘ CẤU HÌNH CARD - HÃY THỬ LẠI";
            AddLog(LastProductionConfigurationSyncMessage);
        }
        finally
        {
            Interlocked.Exchange(ref _hardwareReconfigurationActive, 0);
        }
    }

    private async Task ConfirmProductionConfigurationFrameAsync(BoardCapacity expectedCapacity)
    {
        bool ready;
        try
        {
            ready = await WaitForProductionScanReadyForArmAsync(_lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        BoardCapacity current = _board.Capacity;
        if (current.StartScanParameter != expectedCapacity.StartScanParameter ||
            current.TotalIoCapacity != expectedCapacity.TotalIoCapacity ||
            IsModelTransitionActive)
        {
            return;
        }

        LastProductionConfigurationSyncSucceeded = ready;
        LastProductionConfigurationSyncMessage = ready
            ? $"Đã đồng bộ {current.ScanCardCount} card / {current.TotalIoCapacity} IO tại chỗ."
            : "Chưa nhận được frame của capacity mới. Hãy kiểm tra card và thử lại.";
        InvokeUi(() => State = ready
            ? $"ĐÃ ĐỒNG BỘ {current.ScanCardCount} CARD"
            : "CHƯA ĐỒNG BỘ CẤU HÌNH CARD - HÃY THỬ LẠI");
        AddLog(LastProductionConfigurationSyncMessage);
    }

    private void RefreshProductionUiSettings()
    {
        if (_model is not null)
            _productionSettings.ResistanceChannels = ProductionConfigService.GetResistanceProfileForPath(
                _productionSettings, _model.SourcePath, _model);
        _lotSequence.RefreshActiveProduct();
        if (_model is not null)
            ProductionConfigService.ApplyProductLabelTemplate(_productionSettings, ProductionConfigService.GetLotProductKey(_model));
        // An open Settings editor can save a counter snapshot older than the
        // latest SQLite reconciliation. Reconcile it before the next cycle,
        // even when the product/date/base batch itself has not changed.
        RefreshProductionCounterPeriod(forceReload:
            !long.TryParse(Lot, out long displayedLot) || displayedLot != _lotSequence.NextLot);
        // RuntimePaths.DatabaseFile is fixed for this process. Retain the same
        // repository used by ProductionPersistence and recorded cycle contexts.
        UpdateDailyLotDisplay();

        // ALWAYS_PROBE_2026-09-05: nếu file cấu hình cũ còn UseTestPointer=false,
        // bỏ qua giá trị đó và giữ chức năng que dò luôn bật.
        _productionSettings.UseTestPointer = true;

        Raise(nameof(ItemHeight));
        Raise(nameof(ScrollDelay));
        Raise(nameof(PageDelay));
        Raise(nameof(ShowTitle));
        Raise(nameof(ShowConnector));
        Raise(nameof(BoardCapacity));
        Raise(nameof(BoardCapacityText));
        Raise(nameof(HomeScanRangeText));
        Raise(nameof(WaterProofPortText));
        RaiseHomeEquipmentPresentation();
        Raise(nameof(ProbeReplacementThreshold));
        Raise(nameof(ProbeCycleText));
        Raise(nameof(ProbeMaintenanceDue));
        Raise(nameof(ProbeMaintenanceStatus));
        Raise(nameof(ProbeMaintenanceBackground));
    }

    public void SetModel(ProductModel model) => SetModel(model, preparedEngineModel: null);

    private void SetModel(ProductModel model, TestEngine.PreparedModelState? preparedEngineModel)
    {
        if (IsProductRemovalPending)
            throw new InvalidOperationException("THÁO SẢN PHẨM");

        // Reject an invalid external assignment before replacing the current runtime model.
        var preparedLeakProfile = ProductionConfigService.GetWaterProofProfileForPath(
            _productionSettings, ResolveOptionalModelPath(model.SourcePath), model);

        // Đổi mã hàng phải hủy sạch chu trình cũ trước khi thay _model; nếu
        // không một task PASS/FAIL cũ hoàn thành muộn có thể cộng sản lượng
        // nhầm sang mã hàng vừa chọn.
        //
        // IMPORTANT: invalidate presentation/runtime BEFORE touching TestEngine.
        // A queued Dispatcher callback from the previous model must never be able
        // to repaint ĐANG KIỂM TRA or old fault rows after the new model is chosen.
        AdvanceProductionUiCycleEpoch();
        Interlocked.Increment(ref _inlineProbeUiRevision);
        Interlocked.Increment(ref _continuityPreviewUiRevision);
        Volatile.Write(ref _latestEngineUiUpdateRequest, null);
        SwitchRuntimeMode(RuntimeMode.Background);

        CancelCycleOperations();
        ResetManualProbeSession("model-change");
        _engine.SetFrameProcessingEnabled(false);
        _cycleActive = false;
        SetProductionPhase(ProductionPhase.WaitingProduct);
        SetProductionRuntimeState(
            ProductionRuntimeState.WaitingForProduct,
            frameSequence: 0,
            reason: "MODEL_CHANGE");
        SetProductionPresentationMode(
            ProductionPresentationMode.Waiting,
            frameSequence: 0,
            reason: "MODEL_CHANGE");
        _waitForProductRelease = false;
        _waitForFaultProductRemoval = false;
        _latchedWiringFaultRows = [];
        _latchedWiringFaultDetails = [];
        _waterProofEquipmentErrorAwaitingRemoval = false;
        Interlocked.Exchange(ref _waterProofRunning, 0);
        Interlocked.Exchange(ref _postContinuityStarted, 0);
        Interlocked.Exchange(ref _wiringFaultHandlingStarted, 0);
        Interlocked.Exchange(ref _resultRecordedThisCycle, 0);
        Interlocked.Exchange(ref _probeCycleRecordedThisCycle, 0);
        Interlocked.Exchange(ref _productStartSoundPlayed, 0);
        Interlocked.Exchange(ref _startupIoInterlockState, 0);
        _startupIoWarningSignature = string.Empty;
        _lastIoMappingSignature = string.Empty;
        _lastLiveTopologySnapshot = LiveTopologySnapshot.Empty();
        lock (_probePreviewGate)
            _pendingProductionProbePreview = null;
        Interlocked.Exchange(ref _probePresentationState, (int)ProbePresentationState.Inactive);
        Interlocked.Exchange(ref _productionPresentationMode, (int)ProductionPresentationMode.Waiting);
        Interlocked.Increment(ref _ioMappingUiRevision);
        _sound.SetTestPointContactSound(false);
        _discardInterlock.Reset();
        Interlocked.Exchange(ref _discardContactClosed, 0);
        Interlocked.Exchange(ref _discardStandaloneLocked, 0);
        Interlocked.Exchange(ref _faultProductRemoved, 0);
        Interlocked.Exchange(ref _passRemovalArmed, 0);
        Interlocked.Exchange(ref _passRemovalStarted, 0);
        Interlocked.Exchange(ref _passRemovalBaselineSeen, 0);
        Interlocked.Exchange(ref _passRemovalClearFrames, 0);
        Interlocked.Exchange(ref _passProductRemoved, 0);
        Interlocked.Exchange(ref _discardRequiredForFault, 0);

        // A newly selected product never inherits the machine-wide LOT.
        bool migrateLegacyLot = false;

        _model = model ??
            throw new ArgumentNullException(nameof(model));
        if (_model.HasDiscardInterlock)
            _discardInterlock.Arm(contactClosed: false);
        _lotSequence.SelectProduct(
            ProductionConfigService.GetLotProductKey(_model),
            migrateLegacyLot);
        // Statistics owns restoration. Never flash a saved/global LOT while
        // the selected product's daily history is still loading.
        Lot = "0";
        ProductionConfigService.ApplyProductLabelTemplate(_productionSettings, ProductionConfigService.GetLotProductKey(_model));
        // Không để sản lượng mã trước còn hiện trong lúc SQLite đang tải mã mới.
        // Mỗi mã bắt đầu UI ở 0 rồi nhận đúng daily statistics theo PartNumber.
        Total = 0;
        Pass = 0;
        Fail = 0;
        DailyTestCount = 0;
        MonthlyTestCount = 0;
        LifetimeTestCount = 0;
        ProbeCycleCount = 0;
        _pinsByIoLookup = _model.Pins.ToLookup(pin => pin.IoNumber);
        UpdateMainRemovalContacts(MainRemovalContacts, Volatile.Read(ref _runtimeGeneration));

        // Clear previous model presentation synchronously. Engine model commit
        // will rebuild its immutable topology, but waiting mode must stay visually
        // empty until a fresh authoritative frame of the selected model arrives.
        ResetProductPresentationCycle();
        InvokeUi(() =>
        {
            MasterFaults.Clear();
            SynchronizeFaultRows(Array.Empty<FaultRow>());
            State = "CHỜ LẮP SẢN PHẨM";
        });

        _sound.SetWiringFaultAlarm(false);
        long setModelStarted = Stopwatch.GetTimestamp();
        if (preparedEngineModel is null)
            _engine.SetModel(model);
        else
            _engine.CommitPreparedModel(preparedEngineModel);
        double setModelMs = Stopwatch.GetElapsedTime(setModelStarted).TotalMilliseconds;
        AsyncFileLogService.Current.Performance(
            $"MODEL_LOAD_PERF phase=TestEngine.SetModel model={model.ModelName} duration_ms={setModelMs:0.###}");
        ResetMasterGateForModel();

        // Chỉ áp dụng SỐ CARD ĐÃ CẤU HÌNH. Không tự nâng theo model.
        // MainWindow sẽ chặn test nếu max IO của THT vượt dung lượng card.
        // The model's asynchronous scan reconciliation applies this range once
        // the single recovery owner releases the transport.
        if (Volatile.Read(ref _deferredResistanceRecoveryActive) == 0)
            _board.ConfigureActiveScanRange(model.MaxIo);
        InvokeUi(RebuildActiveCards);

        CurrentModelPath = ResolveOptionalModelPath(model.SourcePath);
        if (!string.IsNullOrWhiteSpace(CurrentModelPath))
        {
            _productionSettings.LastThtPath = CurrentModelPath;
            _productionSettings.LastThtPartKey = model.SelectionKey;
        }

        _productionSettings.ResistanceChannels =
            ProductionConfigService.GetResistanceProfileForPath(
                _productionSettings,
                CurrentModelPath ?? model.SourcePath, model);
        LoadWaterProofProfileForCurrentModel(preparedLeakProfile);

        // Đồng bộ model lên MainWindow ngay cả khi model được tự nạp lúc startup.
        // Đồng thời lưu ngay lựa chọn model; không chờ tới lúc bắt đầu test.
        _main.Model = model;
        ScheduleHomeRefresh();
        ScheduleSelectedModelPersistence(CurrentModelPath);

        Raise(nameof(ModelName));
        Raise(nameof(PartNumber));
        Raise(nameof(ProductName));
        Raise(nameof(VehicleType));
        Raise(nameof(CustomerCode));
        Raise(nameof(Eco));
        Raise(nameof(Nco));
        Raise(nameof(Alc));
        Raise(nameof(IsIoMappingMode));

        Lot = "0";
        ScheduleStatisticsLoadForModel(model);

        // _engine.SetModel() -> Reset() đã phát Changed và dựng bảng một lần.
        // Không RefreshFaults() lần hai vì model lớn có hàng trăm pin sẽ làm
        // người vận hành cảm giác load THT chậm gấp đôi.
        AddLog($"Đã nạp model {model.ModelName}: {model.Nets.Count} mạng I/O thường, " +
               $"{model.Clip?.Branches.Count ?? 0} nhánh CLIP, {model.ResistanceSteps.Count} bước đo điện trở.");

        if (model.HasDiscardInterlock)
        {
            AddLog(
                $"Thùng hàng lỗi _Interlock: IO({model.DiscardContactIo[0]})-" +
                $"IO({model.DiscardContactIo[1]}), xác nhận 1 lần đưa hàng qua (THÔNG rồi NHẢ).");
        }

        if (IsIoMappingMode)
        {
            AddLog(
                "Model không có mạng Production hợp lệ: dùng LiveTopology realtime; " +
                "mọi kết nối chỉ hiển thị, không tham gia Production PASS/FAIL.");
            AsyncFileLogService.Current.Performance("MODEL_MODE mode=LiveTopology expected=0");
        }
        else
            AsyncFileLogService.Current.Performance(
                $"MODEL_MODE mode=ExpectedTopology expected={_engine.ExpectedNetCount}");

        if (model.Clip is not null)
        {
            string clipMap = string.Join(
                ", ",
                model.Clip.Branches.Select(branch =>
                    $"{branch.Name}->IO{branch.TargetIo}"));

            AddLog($"CLIP THT: A0/AO common=IO{model.Clip.CommonIo}; {clipMap}");
        }
    }

    private void LogExpectedNetBuild(ProductModel model)
    {
        PassGateDiagnostics gate = _engine.GetPassGateDiagnostics();
        BoardCapacity capacity = _board.Capacity;
        int duplicateNetNames = model.Nets
            .GroupBy(net => net.Name, StringComparer.OrdinalIgnoreCase)
            .Count(group => group.Count() > 1);
        int duplicatePhysical = model.Nets
            .GroupBy(net => string.Join(",", net.IoNumbers.OrderBy(io => io)))
            .Count(group => group.Count() > 1);
        int singlePin = model.Nets.Count(net => net.SourceIo > 0 && net.ExpectedActiveIo.Count == 0);
        int invalid = model.Nets.Count(net => net.SourceIo <= 0 || net.IoNumbers.Any(io => io <= 0));
        int outsideCapacity = model.Pins
            .Where(pin => pin.IoNumber > 0)
            .Select(pin => pin.IoNumber)
            .Distinct()
            .Count(io => !capacity.ContainsGlobalIo(io));
        int probeOnly = model.Pins.Count(pin =>
            !string.IsNullOrWhiteSpace(pin.WireName) &&
            model.Nets.All(net => !net.Pins.Contains(pin)) &&
            model.Clip?.IsSpecialPin(pin) != true);
        int normal = gate.ExpectedNetworks.Count(item => item.Category.StartsWith("normal", StringComparison.OrdinalIgnoreCase));
        int clip = gate.ExpectedNetworks.Count(item => item.Category.Equals("CLIP", StringComparison.OrdinalIgnoreCase));
        string expectedList = string.Join(" | ", gate.ExpectedNetworks.Select(item => item.Display));

        AsyncFileLogService.Current.Performance(
            $"EXPECTED_NET_BUILD model=\"{model.ModelName}\" thtPinRows={model.Pins.Count} rawNets={model.Nets.Count} " +
            $"eligibleProductionNets={gate.ExpectedNetCount} ExpectedNetCount={gate.ExpectedNetCount} maxIo={model.MaxIo} " +
            $"configuredCapacity={capacity.TotalIoCapacity} capacityRange=IO{capacity.FirstGlobalIo}-{capacity.LastGlobalIo} " +
            $"normal={normal} duplicateName={duplicateNetNames} duplicatePhysical={duplicatePhysical} CLIP={clip} " +
            $"probeOnly={probeOnly} outsideCapacity={outsideCapacity} invalid={invalid} singlePin={singlePin} " +
            $"resistanceOnly={model.ResistanceSteps.Count} expected=\"{expectedList}\"");
    }

    private void LogModelTopology(ProductModel model)
    {
        AsyncFileLogService.Current.Performance(
            $"MODEL_TOPOLOGY model=\"{model.ModelName}\" terminal_rows={model.Pins.Count} " +
            $"connectors={model.Connectors.Count} required_networks={model.Nets.Count}");

        foreach (string warning in model.TopologyWarnings)
            AsyncFileLogService.Current.Performance(warning);

        foreach (ConnectorDefinition connector in model.Connectors)
        {
            AsyncFileLogService.Current.Performance(
                $"CONNECTOR id={connector.ConnectorId} declaredPins={connector.DeclaredPinCount?.ToString() ?? "-"} mappedPins={connector.Pins.Count}");
        }

        foreach (WireNet net in model.Nets)
        {
            string ios = string.Join(",", net.IoNumbers.Select(io => $"IO{io}"));
            string endpoints = string.Join(
                ", ",
                net.Pins.Select(pin => $"C{pin.Connector}:P{pin.PinNumber}->IO{pin.IoNumber}"));

            AsyncFileLogService.Current.Performance(
                $"NETWORK name=\"{net.Name}\" ios=[{ios}] endpoints=[{endpoints}]");
        }
    }

    private void ScheduleHomeRefresh()
    {
        System.Windows.Threading.Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            _main.Home.Refresh();
            return;
        }

        // Never hold model selection/navigation behind a potentially expensive
        // Home refresh. The model properties are already committed; refresh the
        // home screen at Background priority after TestWindow gets a render slot.
        _ = dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            new Action(() =>
            {
                if (!_lifetimeCts.IsCancellationRequested)
                    _main.Home.Refresh();
            }));
    }

    private void ScheduleStatisticsLoadForModel(ProductModel model)
    {
        long generation = Interlocked.Increment(ref _statisticsLoadGeneration);
        _statisticsBatchKey = _lotSequence.HistoryBatchKey;
        StartupPerformanceTrace.Mark("T11 STATS_BACKGROUND");
        Total = Pass = Fail = 0;
        DailyTestCount = MonthlyTestCount = LifetimeTestCount = 0;

        // Giữ reference task để exception luôn được observe trong method bên dưới.
        // Gate serializes fast model changes so stale SQLite queries cannot
        // overwrite statistics for the newly selected model.
        _statisticsLoadTask = LoadStatisticsForModelAsync(model, generation);
    }

    private async Task LoadStatisticsForModelAsync(ProductModel model, long generation)
    {
        try
        {
            await _statisticsLoadGate.WaitAsync(_lifetimeToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (generation != Volatile.Read(ref _statisticsLoadGeneration) ||
                _lifetimeCts.IsCancellationRequested)
            {
                return;
            }

            PartIdentitySnapshot part = PartIdentitySnapshot.Capture(model);
            string batchKey = _lotSequence.HistoryBatchKey;
            DateTime statisticsNow = DateTime.Now;
            _productionSettings.LotSettingsByProduct.TryGetValue(ProductionConfigService.GetLotProductKey(model), out ProductLotSettings? productLot);
            bool useDailyPassOffset = productLot is not null && !string.IsNullOrEmpty(productLot.HistoryBatchId);
            Task<ProductionStatisticsSnapshot> statisticsTask =
                ProductionPersistence.GetFileStatisticsAsync(
                    ModelIdentitySnapshot.Capture(model), part, statisticsNow, _lifetimeToken);
            Task<ProbeCounterSnapshot> probeTask = ProductionPersistence.GetProbeCounterAsync(
                part,
                _productionSettings.ProbeReplacementThreshold,
                _lifetimeToken);
            Task<TestHistoryRecord?> retryLabelTask = ProductionPersistence.GetLatestLabelForPartAsync(
                part, [LabelPrintStatus.NotRequested, LabelPrintStatus.Failed], _lifetimeToken);
            Task<TestHistoryRecord?> pendingLabelTask = ProductionPersistence.GetLatestLabelForPartAsync(
                part, [LabelPrintStatus.Pending], _lifetimeToken);
            Task<TestHistoryRecord?> sentLabelTask = ProductionPersistence.GetLatestLabelForPartAsync(
                part, [LabelPrintStatus.Printed], _lifetimeToken);
            await Task.Run(() =>
            {
                // Diagnostic topology có thể có hàng trăm network; dựng chuỗi/log ở
                // worker thay vì giữ Dispatcher sau khi parse THT.
                LogExpectedNetBuild(model);
                LogModelTopology(model);
            }, _lifetimeToken);
            var snapshot = (
                Stats: await statisticsTask,
                PartCounter: await probeTask,
                RetryLabel: await retryLabelTask,
                PendingLabel: await pendingLabelTask,
                SentLabel: await sentLabelTask);

            if (generation != Volatile.Read(ref _statisticsLoadGeneration) ||
                _lifetimeCts.IsCancellationRequested ||
                !IsActiveStatisticsContext(model, part, generation) ||
                !string.Equals(batchKey, _lotSequence.HistoryBatchKey, StringComparison.Ordinal))
            {
                return;
            }

            // Editing the base retains every PASS already produced today.
            // Do not reset progress or derive it from an old printed LOT range.
            // FAIL does not commit a LOT: a FAIL-only day must also start at zero.
            bool noPassToday = snapshot.Stats.DailyPass == 0 && productLot?.UseConfiguredStartLot != true;
            bool zeroStartDay = productLot?.DailyLotStartsAtZero == true;
            long selectedDateLot = noPassToday ? 0
                : useDailyPassOffset && !zeroStartDay
                    ? checked(_lotSequence.StartLot + snapshot.Stats.DailyPass)
                    : snapshot.Stats.DailyPass > 0 ? snapshot.Stats.LastLotNo : 0;
            if (selectedDateLot != _lotSequence.NextLot || (noPassToday && !zeroStartDay))
            {
                long previousLot = _lotSequence.NextLot;
                var reconciled = await PersistLotWithoutBlockingUiAsync(() =>
                    _lotSequence.ReconcileCommittedLotAsync(selectedDateLot, batchKey, restoreSelectedDate: true, resetUntestedDay: noPassToday));
                if (!reconciled.Success)
                {
                    throw new InvalidOperationException(
                        $"Không thể đồng bộ LOTNO từ SQLite: {reconciled.Error}");
                }

                AddLog(
                    $"LOTNO RECOVERED FROM SQLITE: {previousLot} -> {selectedDateLot}; " +
                    "giữ SQLite PASS history làm nguồn sự thật sau lỗi in/cấu hình cũ.");
            }

            if (snapshot.PendingLabel is TestHistoryRecord pending)
            {
                const string pendingMessage =
                    "Phiên trước kết thúc khi đang gửi tem; trạng thái tem vật lý không xác định. Không tự động gửi lại.";
                await ProductionPersistence.UpdateLabelPrintOutcomeAsync(
                    pending.Id, pending.CycleId, LabelPrintStatus.Unknown, null, pendingMessage,
                    cancellationToken: _lifetimeToken);
                AddLog($"LABEL UNKNOWN RECOVERED: cycle {pending.CycleId}; LOT {pending.LotNo}; {pendingMessage}");
            }

            LabelPrintContext? retryContext = RestoreLabelContext(snapshot.RetryLabel, model);
            LabelPrintContext? sentContext = RestoreLabelContext(snapshot.SentLabel, model);

            await InvokeUiAsync(() =>
            {
                if (!IsActiveStatisticsContext(model, part, generation) ||
                    !string.Equals(batchKey, _lotSequence.HistoryBatchKey, StringComparison.Ordinal))
                {
                    return;
                }

                ApplyProductionStatistics(snapshot.Stats);
                ApplyPartCounter(snapshot.PartCounter);
                RaiseTestStatistics();

                if (sentContext is not null)
                    SetSuccessfulLabelContext(sentContext);
                if (retryContext is not null)
                    SetFailedLabelContext(retryContext, snapshot.RetryLabel!.PrintMessage);

                AddLog(
                    $"Đã nạp sản lượng từ SQLite: Tổng {Total}, PASS {Pass}, FAIL {Fail}, " +
                    $"Tỷ lệ {Rate:0.00}%.");
            });
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await InvokeUiAsync(() =>
            {
                if (!IsActiveStatisticsContext(
                        model,
                        PartIdentitySnapshot.Capture(model),
                        generation))
                {
                    return;
                }

                // Không biến lỗi DB thành số liệu 0 giả. Giữ snapshot đang có và
                // khóa Production ở preflight cho tới khi SQLite mở lại được.
                Interlocked.Exchange(ref _persistenceFault, 1);
                Raise(nameof(IsPersistenceFault));
                Raise(nameof(IsOpenMasterSampleAccepted));
                Raise(nameof(MasterOpenProgressText));
                Raise(nameof(IsMasterSampleAccepted));
                Raise(nameof(MasterSampleProgressText));
                State = "LỖI LƯU DỮ LIỆU - KHÔNG BẮT ĐẦU TEST";
                RaiseTestStatistics();
                AddLog($"Không thể nạp lịch sử sản lượng: {ex.Message}");
            });
        }
        finally
        {
            _statisticsLoadGate.Release();
        }
    }

    private LabelPrintContext? RestoreLabelContext(TestHistoryRecord? history, ProductModel model)
    {
        if (history is null) return null;
        try
        {
            LabelPrintRequest request = LabelPrintRequest.Restore(history, model, _productionSettings.Label);
            return new LabelPrintContext(request, HistoryStore, history.Id);
        }
        catch (Exception ex)
        {
            AddLog($"Không thể khôi phục snapshot tem cycle {history.CycleId}: {ex.Message}");
            return null;
        }
    }

    private bool IsActiveStatisticsContext(
        ProductModel requestedModel,
        PartIdentitySnapshot requestedPart,
        long generation)
    {
        ProductModel? activeModel = _model;
        return ReferenceEquals(activeModel, requestedModel) &&
               generation == Volatile.Read(ref _statisticsLoadGeneration) &&
               activeModel is not null &&
               string.Equals(
                   PartIdentitySnapshot.Capture(activeModel).PartKey,
                   requestedPart.PartKey,
                   StringComparison.Ordinal);
    }

    private string BuildProductInspectionTrace(DateTime resultAt)
    {
        var stages = new List<string>();
        DateTime continuityAt = _cycleContinuityCompletedAt ?? resultAt;
        stages.Add($"{continuityAt:HH:mm:ss} 회로검사:{(_cycleContinuityCompletedAt.HasValue ? "PASS" : "FAIL")}");

        if (_cycleResistanceStartedAt is DateTime resistanceStarted)
        {
            DateTime resistanceCompleted = _cycleResistanceCompletedAt ?? resultAt;
            string resistanceSummary = string.Join('/', Resistance.Select(item =>
            {
                string name = !string.IsNullOrWhiteSpace(item.Name)
                    ? item.Name.Trim()
                    : item.ChannelText;
                string value = item.IsOpen ? "OPEN" : item.Display;
                return $"[{name}: {item.MinDisplayText} < {value} < {item.MaxDisplayText} :{item.ResultText}]";
            }));
            stages.Add(
                $"{resistanceStarted:HH:mm:ss}~{resistanceCompleted:HH:mm:ss} 저항검사" +
                (resistanceSummary.Length == 0 ? ":FAIL" : $" {resistanceSummary}"));
        }

        if (_cycleWaterProofStartedAt is DateTime waterProofStarted)
        {
            DateTime waterProofCompleted = _cycleWaterProofCompletedAt ?? resultAt;
            stages.Add(
                $"{waterProofStarted:HH:mm:ss}~{waterProofCompleted:HH:mm:ss} 기밀검사" +
                (string.IsNullOrWhiteSpace(_cycleWaterProofSummary)
                    ? ":FAIL"
                    : $" {_cycleWaterProofSummary}"));
        }

        stages.AddRange(_cycleWaterProofAttempts);
        return string.Join(' ', stages);
    }

    private Task<bool> RecordCompletedProductAsync(
        bool passed,
        string resultText,
        ProductModel cycleModel,
        long runtimeGeneration,
        CancellationToken cycleToken,
        IReadOnlyList<FaultDetail>? failureDetails = null,
        DateTime? resultAtOverride = null)
    {
        Task<bool> committing = RecordCompletedProductCoreAsync(passed, resultText, cycleModel,
            runtimeGeneration, cycleToken, failureDetails, resultAtOverride);
        // Rejected/duplicate synchronous calls must not replace the accepted
        // transaction that shutdown still needs to drain.
        if (!committing.IsCompleted) _productionResultCommitTask = committing;
        return committing;
    }

    private async Task<bool> RecordCompletedProductCoreAsync(
        bool passed,
        string resultText,
        ProductModel cycleModel,
        long runtimeGeneration,
        CancellationToken cycleToken,
        IReadOnlyList<FaultDetail>? failureDetails = null,
        DateTime? resultAtOverride = null)
    {
        if (cycleToken.IsCancellationRequested ||
            !ReferenceEquals(_model, cycleModel) ||
            !IsRuntimeContext(RuntimeMode.Production, runtimeGeneration) ||
            Volatile.Read(ref _probeSessionActive) != 0 ||
            Volatile.Read(ref _inlineProbeContactIo) != 0 ||
            !MasterApproved ||
            Interlocked.CompareExchange(ref _resultRecordedThisCycle, 1, 0) != 0)
            return false;

        ProductModel model = cycleModel;

        DateTime finished = resultAtOverride ?? DateTime.Now;
        DateTime started = _cycleStartedAt <= finished ? _cycleStartedAt : finished;
        string cycleId = string.IsNullOrWhiteSpace(_activeCycleId)
            ? Guid.NewGuid().ToString("N")
            : _activeCycleId;
        bool autoPrintRequested = ShouldAutoPrintLabel(
            passed,
            _productionSettings.AutoPrintLabelOnPass) &&
            ProductionConfigService.IsProductLabelPrintingEnabled(_productionSettings, ProductionConfigService.GetLotProductKey(model));
        bool shouldAutoPrint = autoPrintRequested;
        long completedLot = passed
            ? _lotSequence.ReserveForCycle(cycleId)
            : _lotSequence.NextLot;

        IReadOnlyList<FaultDetail> faultDetails = passed
            ? Array.Empty<FaultDetail>()
            : failureDetails?.ToArray() ?? CaptureFaultDetails();
        FaultDetail? primaryFault = faultDetails
            .OrderBy(fault => FaultTypeCatalog.Priority(fault.Type))
            .FirstOrDefault();

        string resultStatus = passed ? "PASS" : "FAIL";
        string primaryFaultName = primaryFault?.Name ?? string.Empty;
        string failureName = passed
            ? string.Empty
            : !string.IsNullOrWhiteSpace(primaryFaultName)
                ? primaryFaultName
                : string.IsNullOrWhiteSpace(resultText) ? "FAIL" : resultText.Trim();

        var completed = new CompletedTestResult
        {
            Started = started,
            Finished = finished,
            Passed = passed,
            ResultText = resultStatus,
            Faults = faultDetails,
            Resistance = Resistance.ToArray()
        };

        int openCount = faultDetails.Count(x => x.Type == ProductFaultType.OpenCircuit);
        int wrongOnly = faultDetails.Count(x => x.Type == ProductFaultType.WrongWiring);
        int shortOnly = faultDetails.Count(x => x.Type == ProductFaultType.ShortCircuit);
        string resistanceText = string.Join(
            "; ",
            Resistance.Select(x => $"{x.Name}={x.Display}({x.ResultText})"));

        ResistanceResult? failedResistance = Resistance.FirstOrDefault(item => !item.Passed);
        CustomerFaultDisplay? customerFault = primaryFault is null
            ? null
            : FaultDisplayFormatter.FormatCustomer(primaryFault);

        var history = new TestHistoryRecord
        {
            Started = completed.Started,
            Finished = completed.Finished,
            InstallStartedAt = completed.Started,
            TestStartedAt = NormalizeCycleTimestamp(
                _cycleTestStartedAt,
                completed.Started,
                completed.Finished),
            ResultAt = completed.Finished,
            InspectionType = HistoryInspectionType.Product,
            PartName = model.ProductName,
            PartNumber = model.PartNumber,
            VehicleType = model.VehicleType,
            Eco = model.Eco,
            Nco = model.Nco,
            Alc = model.Alc,
            LotNo = completedLot,
            ProductionCounter = ProbeCycleCount,
            Result = completed.ResultText,
            Passed = completed.Passed,
            ModelName = model.ModelName,
            ModelFile = model.SourcePath,
            HtdrvName = ProgramIdentityService.BuildHtdrvName(),
            LotText = _productionSettings.Lot,
            InspectionTrace = BuildProductInspectionTrace(finished),
            ProductionBatchKey = _lotSequence.HistoryBatchKey,
            OpenCount = openCount,
            WrongCount = wrongOnly,
            ShortCount = shortOnly,
            Resistance = resistanceText,
            DeviceName = _productionSettings.DeviceName,
            DeviceNumber = _productionSettings.DeviceNumber,
            OperatorCompany = _productionSettings.OperatorCompany,
            ProductionLine = _productionSettings.ProductionLine,
            FaultType = customerFault?.FaultType ?? string.Empty,
            FaultCode = primaryFault?.Code ?? string.Empty,
            ExpectedSourceIo = primaryFault?.ExpectedSourceIo,
            ExpectedTargetIo = primaryFault?.ExpectedTargetIo,
            ActualSourceIo = primaryFault?.ActualSourceIo,
            ActualTargetIo = primaryFault?.ActualTargetIo,
            FaultDetailsJson = completed.FaultDetailsJson,
            FaultSummary = customerFault is null
                ? string.Empty
                : FaultDisplayFormatter.CustomerSummary(customerFault),
            MeasuredResistance = failedResistance?.ValueOhm,
            ResistanceMin = failedResistance?.MinOhm,
            ResistanceMax = failedResistance?.MaxOhm,
            CycleId = cycleId,
            PrintStatus = LabelPrintStatus.NotRequested.ToString()
        };

        LabelPrintRequest? printRequest = null;
        string labelPreparationError = string.Empty;
        if (shouldAutoPrint)
        {
            if (TryCapturePassLabel(
                    history,
                    model,
                    _productionSettings.Label,
                    out printRequest,
                    out LabelIdentity? identity,
                    out labelPreparationError))
            {
                history.LabelTemplateType = LabelProfileResolver.NormalizeTemplateType(_productionSettings.Label.TemplateType);
                try
                {
                    printRequest = await _labelPrintService.CaptureProductionRequestAsync(printRequest!, cycleToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    labelPreparationError = ex.Message;
                    printRequest = null;
                    history.PrintStatus = LabelPrintStatus.Failed.ToString();
                    AddLog($"LABEL SNAPSHOT FAILED: cycle {cycleId}; {ex.Message}; product result preserved.");
                }
                if (printRequest is not null)
                {
                    history.BarcodeValue = printRequest.Data.Barcode;
                    history.LabelSerial = printRequest.Profile.Id == LabelSettings.BcwTemplate ? printRequest.Data.Barcode : identity!.SerialText;
                    history.LabelProfile = printRequest.FormatName;
                    history.LabelPayload = printRequest.Payload;
                    history.Printer = printRequest.Printer;
                    history.LabelCopies = printRequest.Copies;
                }
            }
            else
            {
                // Tem là tác vụ phụ sau khi sản phẩm đã PASS. Cấu hình tem
                // thiếu/không hợp lệ không được phép ném ngược ra vòng đời
                // production, đổi PASS thành EquipmentError hoặc làm mất ARM
                // ProductRemoved. Vẫn lưu history với trạng thái in thất bại.
                history.PrintStatus = LabelPrintStatus.Failed.ToString();
                history.PrintMessage = string.Empty;
                AddLog($"LABEL PREPARATION FAILED: cycle {cycleId}; {labelPreparationError}. Kết quả sản phẩm vẫn PASS.");
                InvokeUi(() => LabelStatusText = $"LỖI CẤU HÌNH TEM - LOT {completedLot}: {labelPreparationError}");
            }
        }

        TestHistoryStore? historyStore = null;
        bool historySaved = false;
        ProductionCommitResult? databaseResult = null;
        try
        {
            // Constructor/migration của store cũng là persistence boundary và phải
            // nằm trong catch này; schema mismatch không được lọt ra DeviceFault.
            historyStore = HistoryStore;
            ProductionResultCommitRequest commitRequest = ProductionResultCommitRequest.Capture(
                history,
                model,
                _productionSettings,
                faultDetails,
                Resistance.ToArray(),
                _lastWaterProofMeasurements,
                ProgramIdentityService.VersionText);
            databaseResult = await ProductionPersistence.CommitTestResultAsync(
                commitRequest,
                cycleToken);
            history.Id = databaseResult.TestId;
            historySaved = true;
            if (passed)
            {
                if (databaseResult.AlreadyCommitted)
                {
                    _lotSequence.ReleaseReservation(cycleId);
                    var reconciled = (databaseResult.FileStatistics ?? databaseResult.Statistics).DailyTotal > 0
                        ? await PersistLotWithoutBlockingUiAsync(() => _lotSequence.ReconcileCommittedLotAsync(
                            (databaseResult.FileStatistics ?? databaseResult.Statistics).LastLotNo, history.ProductionBatchKey))
                        : (Success: true, Error: string.Empty);
                    if (!reconciled.Success)
                    {
                        throw new InvalidOperationException(
                            $"PASS đã tồn tại nhưng chưa thể đồng bộ LOTNO: {reconciled.Error}");
                    }
                }
                else
                {
                    var savedLot = await PersistLotWithoutBlockingUiAsync(() =>
                        _lotSequence.CommitSuccessfulPassAsync(cycleId, completedLot));
                    if (!savedLot.Success)
                        throw new InvalidOperationException(
                            $"PASS đã lưu nhưng chưa thể tăng LOT {completedLot}: {savedLot.Error}");
                }
            }
            _recordedHistoryCycleId = cycleId;
            _recordedHistoryStore = historyStore;
            await InvokeUiAsync(() =>
            {
                // SQLite commit owns the immutable cycle Part. A model switch can
                // happen while the queued writer is running; that durable result
                // must never be painted onto counters/LOT of the newly active Part.
                ProductModel? activeModel = _model;
                if (!ReferenceEquals(activeModel, cycleModel) ||
                    !IsRuntimeContext(RuntimeMode.Production, runtimeGeneration) ||
                    activeModel is null ||
                    !string.Equals(
                        PartIdentitySnapshot.Capture(activeModel).PartKey,
                        commitRequest.Part.PartKey,
                        StringComparison.Ordinal))
                {
                    return;
                }

                if (!string.Equals(history.ProductionBatchKey, _lotSequence.HistoryBatchKey, StringComparison.Ordinal))
                {
                    RefreshProductionCounterPeriod();
                    return;
                }
                ApplyProductionStatistics(databaseResult.FileStatistics ?? databaseResult.Statistics);
                ApplyPartCounter(databaseResult.ProbeCounter);
            });
            AsyncFileLogService.Current.Performance(
                $"PASS_LATENCY T_HISTORY_COMMIT cycle={cycleId} result={resultStatus}");
            string historyFault = passed ? string.Empty : $" - {failureName}";
            AddLog(
                $"History: cycle {cycleId}, LOT {completedLot} {resultStatus}{historyFault} " +
                $"đã commit atomic vào {historyStore.DatabasePath}" +
                (databaseResult.AlreadyCommitted ? " (CycleId đã tồn tại, không cộng trùng)." : "."));
        }
        catch (Exception ex)
        {
            AddLog($"LỖI LƯU DỮ LIỆU: kết quả cycle {cycleId} chưa được xác nhận trong SQLite: {ex.Message}");
            await HandlePersistenceFaultAsync(
                ex,
                $"Commit.{resultStatus}",
                productMayBePresent: true,
                stopScan: true);
            return false;
        }

        // Các định dạng cũ chỉ được sinh sau khi SQLite đã commit. Hỏng mirror
        // không được rollback hoặc cộng lại một kết quả production đã durable.
        try
        {
            string legacyPath = await Task.Run(
                () => _legacyHistory.AppendProduct(model, completed, completedLot),
                cycleToken);
            AddLog(
                $"PHT HISTORY: {resultStatus} LOT {completedLot:N0} " +
                $"đã append vào {legacyPath}.");
        }
        catch (Exception ex)
        {
            AddLog($"LEGACY_{(passed ? "PASS" : "ERROR")}_EXPORT_FAILED: {ex.Message}");
        }

        try
        {
            ProductionCommitResult committed = databaseResult!;
            await Task.Run(
                () => PartCounterStore.Mirror(model, committed.ProbeCounter),
                cycleToken);
        }
        catch (Exception ex)
        {
            AddLog($"LEGACY_MIRROR_FAILED PartCnt.txt: {ex.Message}");
        }

        if (shouldAutoPrint &&
            printRequest is null &&
            !string.IsNullOrWhiteSpace(labelPreparationError))
        {
            AddLog(
                $"LABEL BLOCKED: LOT {completedLot} không in do cấu hình tem không hợp lệ; " +
                "PASS/ProductRemoved vẫn tiếp tục bình thường.");
        }
        else if (shouldAutoPrint && printRequest is not null)
        {
            if (!historySaved)
            {
                const string message = "Không thể lưu giao dịch in vào lịch sử; first-print đã bị chặn để tránh mất traceability.";
                AddLog($"LABEL BLOCKED: {message}");
                ShowLabelWarning($"Sản phẩm đã PASS nhưng không in tem.\n\n{message}");
            }
            else
            {
                _ = PrintPassLabelSafeAsync(printRequest, historyStore!, history.Id);
            }
        }

        await InvokeUiAsync(RaiseTestStatistics);
        AddLog(
            $"Đã lưu kết quả mã hàng: LOT {completedLot}, {resultStatus}" +
            (passed ? ", " : $" - {failureName}, ") +
            $"Tổng {Total}, PASS {Pass}, FAIL {Fail}, tỷ lệ {Rate:0.00}%. " +
            $"LOTNO đã commit: {_lotSequence.NextLot}.");

        if (!passed)
        {
            AddLog(
                "[FAIL-COMMIT] " +
                $"CycleId={cycleId} Result=FAIL FaultType={primaryFault?.Code ?? failureName} " +
                $"CounterIncremented=true HistorySaved={historySaved} ResultCommitted=true");
        }

        return true;
    }

    private static bool TryCapturePassLabel(
        TestHistoryRecord history,
        ProductModel model,
        LabelSettings settings,
        out LabelPrintRequest? request,
        out LabelIdentity? identity,
        out string error)
    {
        try
        {
            request = LabelPrintRequest.Capture(history, model, settings);
            string templateType = LabelProfileResolver.NormalizeTemplateType(settings.TemplateType);
            identity = EplLabelService.BuildIdentity(
                request.Data,
                includeAlcLotSuffix: templateType == LabelSettings.LargeTemplate);
            if (templateType == LabelSettings.BcwTemplate || templateType == LabelSettings.SmallTemplate ||
                templateType == LabelSettings.SmallQrTemplate)
            {
                identity = identity with { BarcodeValue = request.Data.Barcode };
            }
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            request = null;
            identity = null;
            error = ex.Message;
            return false;
        }
    }

    private static bool ShouldAutoPrintLabel(bool passed, bool autoPrintEnabled) => passed;

    private static bool HasConfiguredLabelTransport(LabelSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.PrinterName) ||
        !string.IsNullOrWhiteSpace(settings.PrinterCom) ||
        !string.IsNullOrWhiteSpace(settings.RawDestination) ||
        !string.IsNullOrWhiteSpace(settings.ExternalHelperPath);

    private void ApplyDailyProductionStatistics(ModelProductionStatistics stats)
    {
        Total = checked((int)stats.DailyTestCount);
        Pass = checked((int)stats.DailyPassCount);
        Fail = checked((int)stats.DailyFailCount);
        UpdateDailyLotDisplay();
    }

    private void ApplyProductionStatistics(ProductionStatisticsSnapshot stats)
    {
        Total = checked((int)stats.DailyTotal);
        Pass = checked((int)stats.DailyPass);
        Fail = checked((int)stats.DailyFail);
        DailyTestCount = stats.DailyTotal;
        MonthlyTestCount = stats.MonthlyTotal;
        LifetimeTestCount = stats.LifetimeTotal;
        UpdateDailyLotDisplay();
    }

    private void UpdateDailyLotDisplay()
    {
        // LOT hiển thị là LOT PASS cuối cùng đã commit của đúng mã hàng.
        // Daily PASS chỉ là thống kê và tuyệt đối không được cộng thêm lần nữa.
        Lot = _lotSequence.NextLot.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void ApplyPartCounter(PartCounterEntry entry)
    {
        ProbeCycleCount = entry.Counter;
        Raise(nameof(ProbeReplacementThreshold));
        Raise(nameof(ProbeCycleText));
        Raise(nameof(ProbeMaintenanceDue));
        Raise(nameof(ProbeMaintenanceStatus));
        Raise(nameof(ProbeMaintenanceBackground));
    }

    private void ApplyPartCounter(ProbeCounterSnapshot entry)
    {
        ProbeCycleCount = entry.Counter;
        Raise(nameof(ProbeReplacementThreshold));
        Raise(nameof(ProbeCycleText));
        Raise(nameof(ProbeMaintenanceDue));
        Raise(nameof(ProbeMaintenanceStatus));
        Raise(nameof(ProbeMaintenanceBackground));
    }

    private void RecordProbeCycleStarted()
    {
        ProductModel? model = _model;
        if (model is null ||
            !MasterApproved ||
            IsProbeSessionActive ||
            Interlocked.CompareExchange(ref _probeCycleRecordedThisCycle, 1, 0) != 0)
        {
            return;
        }

        _probePersistenceTask = PersistProbeCycleStartedAsync(model);
    }

    public async Task WaitForLotConfigurationWritesAsync()
    {
        await _statisticsLoadTask;
        await _modelPersistenceGate.WaitAsync();
        _modelPersistenceGate.Release();
    }

    private async Task<(bool Success, string Error)> PersistLotWithoutBlockingUiAsync(
        Func<Task<(bool Success, string Error)>> persist)
    {
        // Share the existing CFG owner with LastThtPath writes. Settings and
        // explicit model selection await this barrier before taking snapshots.
        await _modelPersistenceGate.WaitAsync();
        try { return await persist(); }
        finally { _modelPersistenceGate.Release(); }
    }

    private void ScheduleSelectedModelPersistence(string? selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
            return;
        _modelPersistenceTask = PersistSelectedModelPathAsync(selectedPath);
    }

    private async Task PersistSelectedModelPathAsync(string selectedPath)
    {
        await _modelPersistenceGate.WaitAsync();
        try
        {
            if (!string.Equals(CurrentModelPath, selectedPath, StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Run(() =>
            {
                ProductionConfigService.Save(_productionSettings);
                string fullPath = ResolveModelPath(selectedPath);
                if (!string.Equals(
                        ResolveOptionalModelPath(_productionSettings.LastThtPath),
                        fullPath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _productionSettings.LastThtPath = fullPath;
                    ProductionConfigService.Save(_productionSettings);
                }
            });
        }
        catch (Exception ex)
        {
            AddLog($"Không thể lưu mã hàng gần nhất: {ex.Message}");
        }
        finally
        {
            _modelPersistenceGate.Release();
        }
    }

    private async Task PersistProbeCycleStartedAsync(ProductModel model)
    {
        await _productionPersistenceGate.WaitAsync();
        try
        {
            ProbeCounterSnapshot counter = await ProductionPersistence.IncrementProbeCounterAsync(
                PartIdentitySnapshot.Capture(model),
                ProbeReplacementThreshold,
                _lifetimeToken);
            try
            {
                await Task.Run(
                    () => PartCounterStore.Mirror(model, counter),
                    _lifetimeToken);
            }
            catch (Exception ex)
            {
                AddLog($"LEGACY_MIRROR_FAILED ProbeCycleCount: {ex.Message}");
            }

            AddLog($"SQLite ProbeCounter: {counter.PartNumber} {counter.Counter:N0}/{counter.ReplacementThreshold:N0}.");
            InvokeUi(() =>
            {
                if (!ReferenceEquals(_model, model))
                    return;
                ApplyPartCounter(counter);
            });
        }
        catch (Exception ex)
        {
            AddLog($"Không thể lưu ProbeCycleCount: {ex.Message}");
        }
        finally
        {
            _productionPersistenceGate.Release();
        }
    }

    public async Task<(bool Reset, string Message)> TryResetProbeCycleAsync(string password)
    {
        ProductModel? model = _model;
        if (model is null)
            return (false, "Chưa chọn mã hàng.");

        if (HasProductOnTestTable || _productDetectedThisCycle || _waitForProductRelease || _waitForFaultProductRemoval)
            return (false, "Không thể reset trong khi sản phẩm/JIG đang ở trong chu kỳ test.");

        if (!MasterApproved)
            return (false, "Không thể reset counter trong chu trình xác nhận MASTER.");

        if (Interlocked.CompareExchange(ref _probeMaintenanceResetActive, 1, 0) != 0)
            return (false, "Đang xử lý xác nhận thay PIN.");
        long generation = Volatile.Read(ref _runtimeGeneration);
        bool ownsGate = false;
        try
        {
            if (!await _verifyProbeMaintenancePassword(password))
                return (false, "Mật khẩu đăng nhập Cài đặt không đúng.");
            await _productionPersistenceGate.WaitAsync(_lifetimeToken);
            ownsGate = true;
            // Authentication is asynchronous. Recheck model/removal gates after it completes.
            if (!ReferenceEquals(_model, model) || generation != Volatile.Read(ref _runtimeGeneration))
                return (false, "Mã hàng đã thay đổi. Vui lòng xác nhận lại.");
            if (HasProductOnTestTable || _productDetectedThisCycle || _waitForProductRelease || _waitForFaultProductRemoval)
                return (false, "Không thể reset trong khi sản phẩm/JIG đang ở trong chu kỳ test.");
            if (!MasterApproved)
                return (false, "Không thể reset counter trong chu trình xác nhận MASTER.");
            long previous = ProbeCycleCount;
            ProbeCounterSnapshot reset = await ProductionPersistence.ResetProbeCounterAsync(
                PartIdentitySnapshot.Capture(model),
                ProbeReplacementThreshold,
                "PROBE_ADMIN",
                _productionSettings.DeviceName,
                _lifetimeToken);
            try
            {
                await Task.Run(
                    () => PartCounterStore.Mirror(model, reset),
                    _lifetimeToken);
            }
            catch (Exception ex)
            {
                AddLog($"LEGACY_MIRROR_FAILED sau reset Probe Pin: {ex.Message}");
            }

            if (ReferenceEquals(_model, model) && generation == Volatile.Read(ref _runtimeGeneration))
            {
                ApplyPartCounter(reset);
                Interlocked.Exchange(ref _probeCycleRecordedThisCycle, 0);
            }
            string message = $"Đã lưu thay Probe Pin vào SQLite. Counter {previous:N0} → 0.";
            AddLog(
                $"MAINTENANCE: PROBE PIN REPLACED; part={reset.PartNumber}; " +
                $"previous={previous}; database={HistoryStore.DatabasePath}; admin=PROBE_ADMIN.");
            return (true, message);
        }
        catch (Exception ex)
        {
            AddLog($"Không thể lưu reset Probe Pin: {ex.Message}");
            return (false, "Chưa lưu được thay đổi Probe Pin. Vui lòng thử lại.");
        }
        finally
        {
            if (ownsGate) _productionPersistenceGate.Release();
            Interlocked.Exchange(ref _probeMaintenanceResetActive, 0);
        }
    }

    private async Task PrintPassLabelSafeAsync(
        LabelPrintRequest request,
        TestHistoryStore historyStore,
        long historyId, bool explicitBcwReprint = false)
    {
        try
        {
            if (!await ProductionPersistence.TryBeginFirstPrintAsync(
                    historyId, request.CycleId, _lifetimeToken))
            {
                AddLog($"LABEL DUPLICATE BLOCKED: cycle {request.CycleId} đã có first-print transaction.");
                return;
            }

            // LOT đã được commit ngay sau SQLite PASS. In tem là tác vụ
            // downstream độc lập: một tem lỗi không được giữ reservation cũ
            // rồi khóa toàn bộ LOT/tem của các sản phẩm PASS tiếp theo.
            LabelPrintTransportResult result = await _labelPrintService.PrintPassLabelAsync(
                request, _lifetimeToken,
                explicitReprint: explicitBcwReprint,
                beforeBcwSend: effective => ProductionPersistence.SaveBcwLabelSnapshotAsync(historyId, request.CycleId, effective, _lifetimeToken),
                productionSnapshot: !explicitBcwReprint);
            request = result.EffectiveRequest ?? request;

            LabelPrintStatus status = result.Printed
                ? LabelPrintStatus.Printed
                : LabelPrintStatus.Failed;
            DateTime? printedAt = result.Printed ? DateTime.Now : null;
            await UpdateLabelPrintOutcomeSafeAsync(
                historyStore,
                historyId,
                request.CycleId,
                status,
                printedAt,
                string.Empty,
                status == LabelPrintStatus.Printed ? request.Data.Barcode : null);
            AddLog($"LABEL {(result.Printed ? "SENT" : "FAILED")}: cycle {request.CycleId}; {result.Message}");

            if (result.Printed)
            {
                InvokeUi(UpdateDailyLotDisplay);
                SetSuccessfulLabelContext(new LabelPrintContext(request, historyStore, historyId));
            }

            if (!result.Printed)
            {
                SetFailedLabelContext(new LabelPrintContext(request, historyStore, historyId), result.Message);
            }
        }
        catch (OperationCanceledException)
        {
            const string message = "Giao dịch in bị hủy; trạng thái tem vật lý chưa thể xác định. Không tự retry.";
            await UpdateLabelPrintOutcomeSafeAsync(
                historyStore, historyId, request.CycleId, LabelPrintStatus.Unknown, null, string.Empty);
            AddLog($"LABEL UNKNOWN: cycle {request.CycleId}; {message}");
            SetUnknownLabelStatus(request, message);
        }
        catch (Exception ex)
        {
            string message = $"Printer/driver/transport error: {ex.Message}. Trạng thái tem vật lý chưa xác định; không tự retry.";
            await UpdateLabelPrintOutcomeSafeAsync(
                historyStore, historyId, request.CycleId, LabelPrintStatus.Unknown, null, string.Empty);
            AddLog($"LABEL UNKNOWN: cycle {request.CycleId}; {message}");
            SetUnknownLabelStatus(request, message);
        }
    }

    private async Task RetryLastFailedLabelAsync()
    {
        LabelPrintContext? context;
        lock (_labelStateGate)
            context = _failedLabelPrint;

        if (context is null)
            return;

        try
        {
            ProductModel? model = _model;
            if (model is null) return;
            LabelPrintRequest request = CaptureManualLabelRequest(context.Request, model, context.Request.Data.LotNo);
            await PrintPassLabelSafeAsync(request, context.HistoryStore, context.HistoryId, explicitBcwReprint: true);
        }
        catch (Exception ex)
        {
            AddLog($"LABEL RETRY ERROR: {ex}");
            ShowLabelWarning($"Chưa tạo lại được tem: {ex.Message}");
        }
    }

    private LabelPrintRequest CaptureManualLabelRequest(LabelPrintRequest previous, ProductModel model, long lotNo)
    {
        if (!string.Equals(previous.Data.PartNumber, model.PartNumber, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tem in lại không thuộc mã hàng đang chọn.");

        // Manual printing uses the saved, currently selected format even when
        // LOT is unchanged. Automatic PASS requests remain immutable snapshots.
        // An existing BCW label keeps its allocated serial and exact payload.
        if (previous.Profile.Id == LabelSettings.BcwTemplate &&
            LabelProfileResolver.NormalizeTemplateType(_productionSettings.Label.TemplateType) == LabelSettings.BcwTemplate)
            return previous with
            {
                PrinterName = _productionSettings.Label.PrinterName,
                PrinterCom = _productionSettings.Label.PrinterCom,
                RawDestination = _productionSettings.Label.RawDestination,
                BaudRate = _productionSettings.Label.BaudRate,
                WriteTimeoutMs = _productionSettings.Label.WriteTimeoutMs
            };

        return LabelPrintRequest.Capture(new TestHistoryRecord
        {
            CycleId = previous.CycleId,
            ModelName = previous.ModelName,
            ModelFile = previous.ModelFile,
            LotNo = lotNo,
            Finished = lotNo == previous.Data.LotNo ? previous.Data.TestedAt : DateTime.Now
        }, model, _productionSettings.Label);
    }

    private async Task ReprintLastSuccessfulLabelAsync()
    {
        LabelPrintContext? context;
        lock (_labelStateGate)
            context = _lastSuccessfulLabelPrint;

        if (context is null)
            return;

        try
        {
            ProductModel? model = _model;
            long generation = Volatile.Read(ref _runtimeGeneration);
            RefreshProductionCounterPeriod();
            await _statisticsLoadTask;
            if (model is null || !ReferenceEquals(model, _model) ||
                generation != Volatile.Read(ref _runtimeGeneration) || IsPersistenceFault)
                return;

            lock (_labelStateGate)
                context = _lastSuccessfulLabelPrint;
            if (context is null) return;
            if (!string.Equals(context.Request.Data.PartNumber, model.PartNumber, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Tem bản sao không thuộc mã hàng đang chọn.");

            // TestView copies follow the current base and committed progress.
            // Keep historical payloads intact; BCW retains its reserved serial.
            long copyLot = Pass > 0 && context.Request.Profile.Id != LabelSettings.BcwTemplate
                ? _lotSequence.NextLot : context.Request.Data.LotNo;
            context = context with { Request = CaptureManualLabelRequest(context.Request, model, copyLot) };

            LabelPrintTransportResult result = await _labelPrintService.PrintPassLabelAsync(
                context.Request, _lifetimeToken, explicitReprint: true);
            if (!result.Printed)
            {
                InvokeUi(() => LabelStatusText = $"LỖI IN LẠI TEM - LOT {context.Request.Data.LotNo}");
                ShowLabelWarning(
                    $"Chưa in lại được tem LOT {context.Request.Data.LotNo}. " +
                    "Kiểm tra cáp, cổng COM hoặc hàng đợi máy in Windows.");
                return;
            }

            await ProductionPersistence.IncrementLabelReprintAsync(
                context.HistoryId,
                context.Request.CycleId,
                DateTime.Now,
                $"LOT bản sao {context.Request.Data.LotNo}; {result.Message}",
                _lifetimeToken);
            InvokeUi(() => LabelStatusText = $"TEM: ĐÃ GỬI LẠI LOT {context.Request.Data.LotNo}");
            AddLog($"LABEL REPRINT SENT: cycle {context.Request.CycleId}; LOT {context.Request.Data.LotNo}; không tăng LOT.");
        }
        catch (Exception ex)
        {
            AddLog($"LABEL REPRINT ERROR: {ex}");
            InvokeUi(() => LabelStatusText = $"LỖI IN LẠI TEM - LOT {context?.Request.Data.LotNo}");
            ShowLabelWarning(
                $"Chưa in lại được tem LOT {context?.Request.Data.LotNo}. Kiểm tra cáp, cổng COM hoặc hàng đợi máy in Windows.");
        }
    }

    private void SetFailedLabelContext(LabelPrintContext context, string message)
    {
        lock (_labelStateGate)
            _failedLabelPrint = context;

        InvokeUi(() =>
        {
            LabelStatusText = $"TEM: ĐÃ LƯU DỮ LIỆU LOT {context.Request.Data.LotNo}";
            Raise(nameof(CanRetryLabel));
            RetryLabelCommand.RaiseCanExecuteChanged();
        });
    }

    private void SetSuccessfulLabelContext(LabelPrintContext context)
    {
        lock (_labelStateGate)
        {
            if (string.Equals(
                    _failedLabelPrint?.Request.CycleId,
                    context.Request.CycleId,
                    StringComparison.Ordinal))
            {
                _failedLabelPrint = null;
            }
            _lastSuccessfulLabelPrint = context;
        }

        InvokeUi(() =>
        {
            LabelStatusText = $"TEM: ĐÃ GỬI LOT {context.Request.Data.LotNo}";
            Raise(nameof(CanRetryLabel));
            Raise(nameof(CanReprintLabel));
            RetryLabelCommand.RaiseCanExecuteChanged();
            ReprintLabelCommand.RaiseCanExecuteChanged();
        });
    }

    private void SetUnknownLabelStatus(LabelPrintRequest request, string message)
    {
        lock (_labelStateGate)
            _failedLabelPrint = null;

        InvokeUi(() =>
        {
            LabelStatusText = $"TEM: ĐÃ LƯU DỮ LIỆU LOT {request.Data.LotNo}";
            Raise(nameof(CanRetryLabel));
            RetryLabelCommand.RaiseCanExecuteChanged();
        });
    }

    private async Task UpdateLabelPrintOutcomeSafeAsync(
        TestHistoryStore historyStore,
        long historyId,
        string cycleId,
        LabelPrintStatus status,
        DateTime? printTimestamp,
        string message,
        string? printedBarcode = null)
    {
        try
        {
            await ProductionPersistence.UpdateLabelPrintOutcomeAsync(
                historyId,
                cycleId,
                status,
                printTimestamp,
                message,
                printedBarcode,
                _lifetimeToken);
        }
        catch (Exception ex)
        {
            AddLog($"LABEL HISTORY ERROR: cycle {cycleId}; không thể lưu {status}: {ex.Message}");
        }
    }

    private void ShowLabelWarning(string message) =>
        InvokeUi(() => LocalizedMessageBox.Show(TestViewLanguage,
            message,
            "Lỗi in tem",
            MessageBoxButton.OK,
            MessageBoxImage.Warning));

    private void RefreshFaults() => RefreshFaultsFromSnapshot(rowsSnapshot: null);

    private bool IsMasterInstallationPresentation =>
        IsMasterSequenceActive && !_dailyMasterAwaitingRemoval &&
        Volatile.Read(ref _masterWaterProofSequenceActive) == 0 &&
        MasterState is MasterSequenceState.WaitingGoodMaster or MasterSequenceState.TestingGoodMaster or
            MasterSequenceState.WaitingBadMaster or MasterSequenceState.TestingBadMaster;

    private void RefreshFaultsFromSnapshot(TestEnginePresentationSnapshot? rowsSnapshot)
    {
        long refreshStarted = Stopwatch.GetTimestamp();
        if (IsRuntimeMode(RuntimeMode.Production) &&
            Volatile.Read(ref _probeSessionActive) == 0 &&
            _engine.LastFrameValid && _engine.HasWiringFault)
            LatchElectricalFaultAlarm();
        if (IsRuntimeMode(RuntimeMode.Probe) ||
            Volatile.Read(ref _probeSessionActive) != 0)
        {
            // Probe chạy song song: không đụng vào Faults (bảng cấu hình Production).
            // Chỉ tắt cảnh báo dây để Probe không bị hiểu nhầm là lỗi sản phẩm.
            _sound.SetWiringFaultAlarm(false);
            RaiseTestStatistics();
            return;
        }

        IReadOnlyList<FaultRow> desiredRows;
        if (Volatile.Read(ref _wiringFaultHandlingStarted) != 0 &&
            (_waitForFaultProductRemoval ||
             CurrentProductionPhase == ProductionPhase.WaitingFaultConfirmation))
        {
            desiredRows = _latchedWiringFaultRows;
        }
        else if (!MasterApproved && IsMasterBadPhase)
        {
            bool liveMasterWires = MasterState is MasterSequenceState.WaitingBadMaster or MasterSequenceState.TestingBadMaster;
            if (liveMasterWires)
            {
                bool started = _engine.HasRealtimePresentationProductActivity || _masterDetectedFaultDetails.Count > 0;
                if (_presentationCycleStarted != started)
                {
                    _presentationCycleStarted = started;
                    RaiseCenterPresentation();
                }
            }
            // Master lỗi dùng cùng bảng lỗi sản xuất, nhưng trước khi có mẫu
            // thật trên JIG bảng phải hoàn toàn trống.
            desiredRows = _presentationCycleStarted
                ? !liveMasterWires && _masterDetectedFaultDetails.Count > 0
                    ? BuildMasterFaultGridRows()
                    : rowsSnapshot?.Rows ?? _engine.BuildRows()
                : Array.Empty<FaultRow>();
        }
        else
        {
            bool masterCycleActive = !MasterApproved && IsMasterSequenceActive;
            ProductionElectricalSnapshot presentationElectrical =
                rowsSnapshot?.Electrical ?? _engine.GetProductionElectricalSnapshot();
            bool hasProductEvidence = presentationElectrical.ProductEvidence;
            // Presentation follows the merged realtime SOURCE view. Lifecycle
            // ProductEvidence remains debounced and authoritative for
            // PASS/FAIL/relay/ProductRemoved.
            bool hasRealtimePresentationActivity =
                (CurrentProductionPhase is ProductionPhase.Continuity or ProductionPhase.WaterProof || IsWaterProofRetestConnectionPresentation ||
                 IsMasterInstallationPresentation)
                    ? _engine.HasRealtimePresentationProductActivity
                    : hasProductEvidence;
            bool probeOwnsPresentation = IsProbeOwningProductionPresentation();
            bool confirmedWiringFaultPresentation =
                presentationElectrical.HasConfirmedWiringFault &&
                _engine.LastFrameValid &&
                _engine.HasWiringFault;
            if (!_presentationCycleStarted &&
                (_cycleActive || masterCycleActive || confirmedWiringFaultPresentation) &&
                !probeOwnsPresentation &&
                (hasRealtimePresentationActivity || confirmedWiringFaultPresentation))
            {
                _presentationCycleStarted = true;
                RaiseCenterPresentation();
            }
            else if ((CurrentProductionPhase is ProductionPhase.Continuity or ProductionPhase.WaterProof || IsMasterInstallationPresentation) &&
                     !hasRealtimePresentationActivity &&
                     !confirmedWiringFaultPresentation &&
                     !probeOwnsPresentation &&
                     CurrentProbePresentationState is ProbePresentationState.Inactive or ProbePresentationState.Released &&
                     _presentationCycleStarted)
            {
                _presentationCycleStarted = false;
                RaiseCenterPresentation();
            }

            if (_waitForProductRelease &&
                     Volatile.Read(ref _passRemovalStarted) == 0 &&
                     !_waterProofEquipmentErrorAwaitingRemoval)
            {
                // PASS sticky: khi sản phẩm vẫn nguyên vẹn trên JIG, không hiện
                // RET1/RETxx. Removal rows chỉ bắt đầu xuất hiện sau khi một
                // expected connection thực sự mất.
                desiredRows = Array.Empty<FaultRow>();
            }
            else if (_waitForProductRelease || _waitForFaultProductRemoval)
            {
                // Sau khi việc tháo đã bắt đầu, đảo ý nghĩa bảng sang
                // "connection còn trên jig" để operator biết phần nào chưa tháo.
                desiredRows = rowsSnapshot is { Removal: true }
                    ? rowsSnapshot.Rows
                    : _engine.BuildRemovalRows();
            }
            else
            {
                desiredRows = _presentationCycleStarted
                    ? rowsSnapshot is { Removal: false }
                        ? rowsSnapshot.Rows
                        : _engine.BuildRows()
                    : Array.Empty<FaultRow>();
            }

        }

        FaultRow[] probeRows = ProbeContacts.ToArray();
        if (probeRows.Length > 0 && IsRuntimeMode(RuntimeMode.Production))
            desiredRows = probeRows.Concat(desiredRows).ToArray();

        long synchronizeStarted = Stopwatch.GetTimestamp();
        SynchronizeFaultRows(desiredRows);
        double synchronizeMs = Stopwatch.GetElapsedTime(synchronizeStarted).TotalMilliseconds;
        double refreshMs = Stopwatch.GetElapsedTime(refreshStarted).TotalMilliseconds;
        if (synchronizeMs > 16 || refreshMs > 16)
        {
            AsyncFileLogService.Current.Performance(
                $"UI_PERF_WARNING phase=FAULT_ROWS rows={desiredRows.Count} " +
                $"sync_ms={synchronizeMs:0.###} total_ms={refreshMs:0.###}");
        }

        RaiseTestStatistics();

        // Confirmed electrical errors already hold TESTPOINT above. Master
        // faults remain validation data, never production FAIL/counters/relays;
        // presentation cleanup cannot release the sound before full removal.
        if (!MasterApproved)
        {
            _sound.SetWiringFaultAlarm(
                IsRuntimeMode(RuntimeMode.Production) && !IsDeviceFault && !IsPersistenceFault &&
                !_dailyMasterAwaitingRemoval &&
                MasterState is (MasterSequenceState.WaitingGoodMaster or MasterSequenceState.TestingGoodMaster) &&
                ShouldKeepWiringFaultAlarm());
            return;
        }

        // Chỉ phát TESTPOINT khi đang ở chu kỳ production và chưa bước vào
        // giai đoạn chờ tháo sản phẩm. HandleWiringFaultAsync giữ âm lặp cho
        // tới khi popup được xác nhận.
        if (!_waitForFaultProductRemoval)
        {
            // Safety alarm follows the authoritative confirmed engine state,
            // never the asynchronously rendered Faults collection. On a fast
            // FAIL transition the UI rows can still be empty for one dispatcher
            // turn; using WiringFaultCount there stopped TESTPOINT after 30-40 ms.
            bool confirmedWiringFault = ShouldKeepWiringFaultAlarm();
            _sound.SetWiringFaultAlarm(
                confirmedWiringFault &&
                (_cycleActive || _sound.IsWiringFaultAlarmActive));
        }
        else if (IsAwaitingDiscardAfterFullRemoval && !_sound.IsElectricalFaultAlarmHeld)
        {
            // The electrical product is already removed. Keep the discard
            // interlock, but do not restart TESTPOINT from the latched FAIL.
            _sound.SetWiringFaultAlarm(false);
        }
        else if (!_productionSettings.WiringFaultConfirmationEnabled)
        {
            // A committed wiring FAIL keeps one continuous alarm until the
            // product has been fully removed, even while one pair releases.
            _sound.SetWiringFaultAlarm(
                Volatile.Read(ref _wiringFaultHandlingStarted) != 0 || ShouldKeepWiringFaultAlarm());
        }
        else
            _sound.SetWiringFaultAlarm(false);


    }

    private bool ShouldKeepWiringFaultAlarm()
    {
        bool alarmActive = _sound.IsWiringFaultAlarmActive;
        bool frameValid = _engine.LastFrameValid;
        bool confirmedFault = _engine.HasWiringFault;
        bool candidateFault = false;
        if (alarmActive && frameValid && !confirmedFault)
        {
            PassGateDiagnostics gate = _engine.GetPassGateDiagnostics();
            candidateFault = gate.WrongCandidateCount > 0 || gate.ShortCandidateCount > 0;
        }

        return ShouldContinueWiringFaultAlarm(
            alarmActive, frameValid, confirmedFault, candidateFault);
    }

    private void LatchElectricalFaultAlarm()
    {
        if (!_sound.IsElectricalFaultAlarmHeld)
        {
            Volatile.Write(ref _faultAlarmEmptyFrames, 0);
            Volatile.Write(ref _faultAlarmFrameRuntimeGeneration, -1);
        }
        _sound.HoldElectricalFaultAlarm();
    }

    private void ObserveElectricalFaultAlarmFrame(ScanFrame frame, long generation)
    {
        if (!_sound.IsElectricalFaultAlarmHeld) return;
        if (Volatile.Read(ref _faultAlarmFrameRuntimeGeneration) != generation)
        {
            Volatile.Write(ref _faultAlarmFrameRuntimeGeneration, generation);
            _faultAlarmFrameScanGeneration = 0;
            _faultAlarmFrameSequence = 0;
            Volatile.Write(ref _faultAlarmEmptyFrames, 0);
        }
        if (frame.Mode != BoardScanMode.Production || !frame.Complete ||
            frame.UnknownBytes != 0 || !frame.TerminatorKnown ||
            (frame.ExpectedIoCount != 0 && frame.ExpectedIoCount != _board.Capacity.TotalIoCapacity) ||
            (frame.ScanUnitCount != 0 && frame.ScanUnitCount != _board.Capacity.ScanCardCount))
        {
            Volatile.Write(ref _faultAlarmEmptyFrames, 0);
            return;
        }
        if (frame.ScanGeneration != 0 && _faultAlarmFrameScanGeneration != 0 &&
            frame.ScanGeneration < _faultAlarmFrameScanGeneration) return;
        bool sameScan = frame.ScanGeneration == 0 || _faultAlarmFrameScanGeneration == 0 ||
            frame.ScanGeneration == _faultAlarmFrameScanGeneration;
        if (sameScan && frame.Sequence > 0 && _faultAlarmFrameSequence > 0 &&
            frame.Sequence <= _faultAlarmFrameSequence) return;
        if (!sameScan) Volatile.Write(ref _faultAlarmEmptyFrames, 0);
        _faultAlarmFrameScanGeneration = frame.ScanGeneration;
        _faultAlarmFrameSequence = frame.Sequence;
        bool empty = frame.ActiveIo.Count == 0 &&
            !frame.Connections.Any(source => source.Value.Any(target => target != source.Key));
        Volatile.Write(ref _faultAlarmEmptyFrames,
            empty ? Math.Min(2, Volatile.Read(ref _faultAlarmEmptyFrames) + 1) : 0);
    }

    private bool IsAwaitingDiscardAfterFullRemoval =>
        _model?.HasDiscardInterlock == true && _waitForFaultProductRemoval &&
        Volatile.Read(ref _faultProductRemoved) != 0 &&
        Volatile.Read(ref _discardRequiredForFault) != 0;

    private void TryReleaseElectricalFaultAlarmAfterRemoval()
    {
        if (!_sound.IsElectricalFaultAlarmHeld || Volatile.Read(ref _faultAlarmEmptyFrames) < 2 ||
            Volatile.Read(ref _faultAlarmFrameRuntimeGeneration) != Volatile.Read(ref _runtimeGeneration) ||
            IsDeviceFault || IsPersistenceFault || Volatile.Read(ref _probeSessionActive) != 0) return;
        if (IsAwaitingDiscardAfterFullRemoval)
        {
            _sound.ReleaseElectricalFaultAlarmAfterRemoval();
            AddLog("TESTPOINT: đã xác nhận tháo hết sản phẩm lỗi; dừng cảnh báo điện, giữ khóa chờ cảm biến thùng NG.");
            return;
        }
        if (IsProductRemovalPending ||
            _waitForProductRelease || _waitForFaultProductRemoval ||
            Volatile.Read(ref _discardRequiredForFault) != 0 ||
            Volatile.Read(ref _discardContactClosed) != 0) return;
        bool ready = ResultStatusText == "LẮP SẢN PHẨM" ||
            (IsMasterSequenceActive && MasterState is
                MasterSequenceState.WaitingGoodMaster or MasterSequenceState.WaitingBadMaster);
        if (!ready) return;
        _sound.ReleaseElectricalFaultAlarmAfterRemoval();
        AddLog("TESTPOINT: hai frame sạch và đã trở về chờ lắp sản phẩm/mẫu; dừng cảnh báo điện.");
    }

    // Chỉ confirmed fault được khởi động âm. Khi âm đã phát, candidate kế tiếp
    // hoặc một frame không hợp lệ không đủ bằng chứng để ngắt âm giữa hai cặp.
    private static bool ShouldContinueWiringFaultAlarm(
        bool alarmActive,
        bool frameValid,
        bool confirmedFault,
        bool candidateFault) =>
        (frameValid && confirmedFault) ||
        (alarmActive && (!frameValid || candidateFault));

    private void SynchronizeFaultRows(IReadOnlyList<FaultRow> desiredRows)
    {
        // A queued pre-PASS snapshot or Probe release must not restore installation
        // rows during the committed PASS/relay/removal-baseline presentation.
        // Explicit Probe contacts remain visible; real removal rows resume once
        // PASS changes to the product-removal presentation.
        if (IsFinalPassPresentation)
            desiredRows = desiredRows.Where(row => row.Kind == FaultKind.Probe).ToArray();
        bool showIo = desiredRows.Count == 0 || desiredRows.Any(row => !row.IsWrongWiringGuide ||
            string.IsNullOrWhiteSpace(row.Connector) || string.IsNullOrWhiteSpace(row.Pin));
        if (_showFaultIoColumns != showIo)
        {
            _showFaultIoColumns = showIo;
            Raise(nameof(ShowFaultIoColumns));
        }
        UpdateCachedFaultCounts(desiredRows);
        try
        {
            // HTDRV_UI_DELTA_10CARD_2026-09-05: collection được đồng bộ vi sai;
            // không Clear/Add lại toàn bảng khi chỉ một network thay đổi.
            // Lần đầu hiện model lớn chỉ gửi một Reset notification. Sau đó mọi
            // frame đều chạy delta; không Reset lại DataGrid.
            // Snapshot đầu tiên/xóa toàn bộ chỉ phát một Reset để DataGrid
            // virtualized dựng hoặc giải phóng row đúng một lần. Sau đó giữ
            // delta cho cả bảng lớn: một dây đạt chỉ Remove đúng endpoint của
            // dây đó, không rebuild hàng trăm row còn lại.
            if (Faults.Count == 0)
            {
                if (desiredRows.Count > 0)
                    Faults.ReplaceAll(desiredRows);
                return;
            }

            if (desiredRows.Count == 0)
            {
                Faults.ReplaceAll(Array.Empty<FaultRow>());
                return;
            }

            // Đường nóng Production: các row tĩnh được cache từ lúc SetModel.
            // Khi một network PASS, desiredRows chỉ là collection hiện tại đã
            // bỏ vài object nhưng vẫn giữ nguyên thứ tự. Xóa trực tiếp bằng
            // reference để không dựng RowKey string và hai dictionary cho cả
            // bảng 500/640 IO. Mọi trường hợp add/replace/reorder vẫn đi qua
            // bộ đồng bộ tổng quát phía dưới, nên presentation không đổi.
            if (TryRemoveMissingFaultRowsInOrder(desiredRows))
                return;

            // Khi một dây vừa mất tiếp xúc, các row cache của dây đó xuất hiện
            // lại đúng vị trí cũ. Đây là phép chèn thuần theo thứ tự, xử lý O(n)
            // và không reset toàn DataGrid 300-640 dòng.
            if (TryInsertMissingFaultRowsInOrder(desiredRows))
                return;

            // Xóa key thừa TRƯỚC khi căn vị trí. Nếu BG01 ở đầu bảng PASS,
            // cách cũ Move toàn bộ BG02..BG200 lên rồi mới xóa đuôi. Cách này
            // chỉ phát đúng các Remove của BG01, các row sau tự dịch chỉ số.
            Dictionary<string, int> desiredCounts = new(StringComparer.Ordinal);
            foreach (FaultRow desired in desiredRows)
            {
                string key = RowKey(desired);
                desiredCounts[key] = desiredCounts.GetValueOrDefault(key) + 1;
            }

            Dictionary<string, int> currentCounts = new(StringComparer.Ordinal);
            foreach (FaultRow current in Faults)
            {
                string key = RowKey(current);
                currentCounts[key] = currentCounts.GetValueOrDefault(key) + 1;
            }

            int sharedRows = 0;
            foreach ((string key, int desiredCount) in desiredCounts)
                sharedRows += Math.Min(desiredCount, currentCounts.GetValueOrDefault(key));

            int structuralChanges =
                (Faults.Count - sharedRows) + (desiredRows.Count - sharedRows);
            int largeChangeThreshold = Math.Max(32, Math.Max(Faults.Count, desiredRows.Count) / 4);
            if (structuralChanges > largeChangeThreshold)
            {
                Faults.ReplaceAll(desiredRows);
                return;
            }

            if (structuralChanges == 0)
            {
                bool reordered = false;
                for (int index = 0; index < desiredRows.Count; index++)
                {
                    if (!string.Equals(RowKey(Faults[index]), RowKey(desiredRows[index]), StringComparison.Ordinal))
                    {
                        reordered = true;
                        break;
                    }
                }

                if (reordered)
                {
                    Faults.ReplaceAll(desiredRows);
                    return;
                }
            }

            for (int currentIndex = Faults.Count - 1; currentIndex >= 0; currentIndex--)
            {
                string key = RowKey(Faults[currentIndex]);
                int allowed = desiredCounts.GetValueOrDefault(key);
                if (currentCounts[key] <= allowed)
                    continue;

                Faults.RemoveAt(currentIndex);
                currentCounts[key]--;
            }

            for (int desiredIndex = 0; desiredIndex < desiredRows.Count; desiredIndex++)
            {
                FaultRow desired = desiredRows[desiredIndex];
                string desiredKey = RowKey(desired);

                if (desiredIndex < Faults.Count &&
                    string.Equals(RowKey(Faults[desiredIndex]), desiredKey, StringComparison.Ordinal))
                {
                    Faults[desiredIndex].Status = desired.Status;
                    continue;
                }

                int matchingIndex = -1;
                for (int currentIndex = desiredIndex + 1; currentIndex < Faults.Count; currentIndex++)
                {
                    if (string.Equals(RowKey(Faults[currentIndex]), desiredKey, StringComparison.Ordinal))
                    {
                        matchingIndex = currentIndex;
                        break;
                    }
                }

                if (matchingIndex >= 0)
                {
                    Faults.Move(matchingIndex, desiredIndex);
                    Faults[desiredIndex].Status = desired.Status;
                }
                else
                {
                    Faults.Insert(desiredIndex, desired);
                }
            }

            while (Faults.Count > desiredRows.Count)
                Faults.RemoveAt(Faults.Count - 1);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // Đây là lỗi đồng bộ giao diện, không phải bằng chứng card/IO chập
            // chờn. Tự dựng lại bảng và tiếp tục scan; không khóa phần cứng và
            // không yêu cầu operator khởi tạo lại thiết bị.
            AsyncFileLogService.Current.Error(
                $"FAULT ROW UI RECOVERY desired={desiredRows.Count} current={Faults.Count}: {ex}");
            Faults.ReplaceAll(desiredRows);
            AddLog("Danh sách lỗi CLIP/I/O đã tự đồng bộ lại; thiết bị tiếp tục chạy, không cần khởi tạo lại.");
        }
    }

    private bool TryRemoveMissingFaultRowsInOrder(IReadOnlyList<FaultRow> desiredRows)
    {
        if (desiredRows.Count >= Faults.Count)
            return false;

        int desiredIndex = 0;
        for (int currentIndex = 0;
             currentIndex < Faults.Count && desiredIndex < desiredRows.Count;
             currentIndex++)
        {
            if (ReferenceEquals(Faults[currentIndex], desiredRows[desiredIndex]))
                desiredIndex++;
        }

        // Không phải phép xóa thuần theo thứ tự: để thuật toán key-based hiện
        // tại xử lý add/replace/move và các fault row động.
        if (desiredIndex != desiredRows.Count)
            return false;

        // Một thay đổi lớn mà phát từng Remove sẽ bắt DataGrid layout lại nhiều
        // lần trên cùng một frame. Một Reset duy nhất rẻ hơn và vẫn giữ snapshot
        // cuối cùng chính xác; delta nhỏ tiếp tục dùng RemoveAt để giữ scroll.
        if (Faults.Count - desiredRows.Count > 8)
        {
            Faults.ReplaceAll(desiredRows);
            return true;
        }

        desiredIndex = desiredRows.Count - 1;
        for (int currentIndex = Faults.Count - 1; currentIndex >= 0; currentIndex--)
        {
            if (desiredIndex >= 0 &&
                ReferenceEquals(Faults[currentIndex], desiredRows[desiredIndex]))
            {
                desiredIndex--;
                continue;
            }

            Faults.RemoveAt(currentIndex);
        }

        return true;
    }

    private bool TryInsertMissingFaultRowsInOrder(IReadOnlyList<FaultRow> desiredRows)
    {
        int addedCount = desiredRows.Count - Faults.Count;
        if (addedCount <= 0 ||
            addedCount > Math.Max(32, desiredRows.Count / 4))
        {
            return false;
        }

        int currentIndex = 0;
        for (int desiredIndex = 0;
             desiredIndex < desiredRows.Count && currentIndex < Faults.Count;
             desiredIndex++)
        {
            if (ReferenceEquals(desiredRows[desiredIndex], Faults[currentIndex]))
                currentIndex++;
        }

        // Không phải phép chèn thuần của các row cache theo thứ tự. Fault động,
        // replace hoặc reorder tiếp tục dùng bộ đồng bộ key-based tổng quát.
        if (currentIndex != Faults.Count)
            return false;

        // Tương tự đường xóa: tránh hàng chục/hàng trăm CollectionChanged/Add
        // khiến WPF đo và layout DataGrid lặp lại trong một lần cập nhật.
        if (addedCount > 8)
        {
            Faults.ReplaceAll(desiredRows);
            return true;
        }

        currentIndex = 0;
        for (int desiredIndex = 0; desiredIndex < desiredRows.Count; desiredIndex++)
        {
            FaultRow desired = desiredRows[desiredIndex];
            if (currentIndex < Faults.Count &&
                ReferenceEquals(Faults[currentIndex], desired))
            {
                currentIndex++;
                continue;
            }

            Faults.Insert(currentIndex, desired);
            currentIndex++;
        }

        return true;
    }

    private static string RowKey(FaultRow row) => row.PresentationKey;

    private void UpdateCachedFaultCounts(IReadOnlyList<FaultRow> rows)
    {
        int open = 0;
        int wrong = 0;
        int shortCount = 0;
        foreach (FaultRow row in rows)
        {
            switch (row.Kind)
            {
                case FaultKind.MissingConnection:
                    open++;
                    break;
                case FaultKind.WrongWiring:
                    wrong++;
                    break;
                case FaultKind.Short:
                    shortCount++;
                    break;
            }
        }

        // Blank-model connections are a display count only, never engine faults.
        if (IsIoMappingMode && rows.Any(row => row.IsLiveTopologyPresentation))
            wrong = _displayedLiveTopologyPairCount;

        bool openChanged = _cachedOpenCount != open;
        bool wrongChanged = _cachedWrongCount != wrong;
        bool shortChanged = _cachedShortCount != shortCount;
        int previousWiring = _cachedWrongCount + _cachedShortCount;

        _cachedOpenCount = open;
        _cachedWrongCount = wrong;
        _cachedShortCount = shortCount;

        if (openChanged)
            Raise(nameof(OpenCount));
        if (wrongChanged)
        {
            Raise(nameof(WrongCount));
            Raise(nameof(WrongCountText));
        }
        if (shortChanged)
            Raise(nameof(ShortCount));
        if (previousWiring != wrong + shortCount)
            Raise(nameof(WiringFaultCount));
        if (openChanged || wrongChanged || shortChanged)
            Raise(nameof(CurrentFaultCount));
    }

    private void RaiseTestStatistics()
    {
        Raise(nameof(PassedNetworkCount));
        Raise(nameof(ExpectedNetworkCount));
        Raise(nameof(NetworkProgress));
        Raise(nameof(IsMasterSampleAccepted));
        Raise(nameof(MasterSampleProgressText));
        Raise(nameof(MasterDetectedFaultCount));
        Raise(nameof(MasterRequiredFaultCount));
        Raise(nameof(WrongCountText));
        RaiseActiveFault();
    }

    private void RaiseActiveFault()
    {
        _visiblePrimaryFaultSnapshotValid = false;
        _visiblePrimaryFaultSnapshot = null;
        Raise(nameof(ResultStatusText));
        Raise(nameof(ActiveFaultTitle));
        Raise(nameof(ActiveFaultMessage));
        Raise(nameof(ActiveFaultExpectedText));
        Raise(nameof(ActiveFaultActualText));
        Raise(nameof(ActiveFaultBackground));
        Raise(nameof(ActiveFaultForeground));
    }

    public void AddExternalLog(string message) => AddLog(message);

    private void OnResistanceChannelMeasurementStarted(ResistanceStep step)
    {
        _sound.PlayClick();
        AsyncFileLogService.Current.Test(
            $"[RESISTANCE-SOUND] CLICK channel={step.Channel} name={step.Name}");
    }

    private void AddLog(string text)
    {
        AsyncFileLogService.Current.Test(text);
    }

    private void ShowBoardUnavailablePresentation(bool force = false)
    {
        int alreadyApplied = Interlocked.Exchange(ref _boardUnavailablePresentationApplied, 1);
        if (!force && alreadyApplied != 0)
            return;

        InvokeUi(() =>
        {
            // Snapshot frame cuối không còn đáng tin cậy sau khi bo mất kết nối.
            // Giữ bảng continuity/header hiện hữu nhưng không để row cũ khiến
            // người vận hành hiểu nhầm là trạng thái phần cứng hiện tại.
            SelectedOperationTabIndex = 0;
            SynchronizeFaultRows(Array.Empty<FaultRow>());
            ResetProductPresentationCycle();
        });
    }

    private async Task ObserveDetachedTaskAsync(Task task, string source)
    {
        long generation = Volatile.Read(ref _runtimeGeneration);
        try { await task; }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportSoftwareObserverError(ex, source);
            InvokeUi(() =>
            {
                // Do not arm, eject, commit a result or overwrite a final PASS.
                // Existing lifecycle gates remain authoritative after a failed task.
                if (!_lifetimeCts.IsCancellationRequested && generation == Volatile.Read(ref _runtimeGeneration) &&
                    !IsDeviceFault && !IsPersistenceFault && !IsFinalPassPresentation)
                    State = "LỖI XỬ LÝ PHẦN MỀM - HÃY KIỂM TRA VÀ THỬ LẠI";
            });
        }
    }

    private static void InvokeUi(Action action)
    {
        void RunObserver()
        {
            try { action(); }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
            {
                ReportSoftwareObserverError(ex, "InvokeUi");
            }
        }
        var dispatcher =
            Application.Current?.Dispatcher;

        if (dispatcher is null ||
            dispatcher.CheckAccess())
        {
            RunObserver();
            return;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        try { dispatcher.BeginInvoke(RunObserver); }
        catch (InvalidOperationException ex) { ReportSoftwareObserverError(ex, "InvokeUi.Dispatch"); }
    }
}
