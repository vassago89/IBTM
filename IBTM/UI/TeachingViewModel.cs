using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IBTM.BackupPlate;
using IBTM.BoltFastening;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.PcbPlacement;
using IBTM.PcbSupply;
using IBTM.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IBTM.UI;

public enum TeachingMoveMode
{
    [Description("Jog (hold)")]
    Jog,
    [Description("Step (click)")]
    Step,
}

public enum TeachingDirection
{
    [Description("X−")]
    XMinus,
    [Description("X+")]
    XPlus,
    [Description("Y−")]
    YMinus,
    [Description("Y+")]
    YPlus,
    [Description("Z−")]
    ZMinus,
    [Description("Z+")]
    ZPlus,
}

public enum TeachingMotionHint
{
    [Description("")]
    None,
    [Description("Unit disabled in Settings")]
    UnitDisabled,
    [Description("Raise NG pickup before XY movement")]
    RaiseNgPickup,
    [Description("Check LVDT up and shuttle down")]
    InspectionXyBlocked,
    [Description("Raise placement handler")]
    RaisePlacementCylinders,
    [Description("Raise both fastening heads")]
    RaiseFasteningHeads,
    [Description("Raise fastening heads and pickup table")]
    RaiseFasteningTooling,
    [Description("Home this unit first")]
    HomeRequired,
    [Description("Axis servo OFF")]
    ServoOff,
    [Description("Clear axis alarm / E-stop")]
    AxisFault,
    [Description("Motion feedback unavailable")]
    MotionUnavailable,
    [Description("Teach Carrier Pickup (S3) X/Y first")]
    NgPickupPositionRequired,
    [Description("Register both fiducials")]
    RegisterFiducials,
    [Description("Set camera resolution")]
    SetCameraResolution,
    [Description("Lower the inspection backup before measuring")]
    LowerInspectionBackup,
}

public enum ManualControlBlock
{
    [Description("")]
    None,
    [Description("Switch to MANUAL")]
    AutoMode = 4,
    [Description("Wait for operation to stop")]
    Busy,
}

public partial class TeachingViewModel : ObservableObject
{
    private readonly ILogger<TeachingViewModel> _logger;
    private readonly MachineSettings _settings;
    private readonly IAsyncRelayCommand[] _commands;
    private readonly PcbSupplier _pcbSupply;
    private readonly PcbPlacer _pcbPlacement;
    private readonly BoltFasteningStation _fasteningStation;
    private readonly IAxisMotion _backupMotion;
    private readonly MachineStore _store;
    private readonly InspectionImageLoader _images;
    private CancellationTokenSource _viewCancellation;
    private readonly IReadOnlyDictionary<HardwareArea, TeachingIoGroup[]> _teachingIoGroups;
    private readonly object _liveImageGate;
    private ImageFrame? _pendingLiveFrame;
    private bool _liveImageUpdateQueued;
    private CancellationTokenSource _recipeImageCancellation;
    private Task _liveImageUpdate;
    private Task _cameraStop;
    private Task _recipeImageUpdate;
    private long _activationStarted;
    private long _inspectionCarrierVersion;
    private (BackupPlateStation.Job, long) InspectionWork => (Inspection.Station.CurrentJob, Interlocked.Read(ref _inspectionCarrierVersion));

    public TeachingViewModel(
        MachineSettings settings,
        PcbSupplier pcbSupply,
        PcbPlacer pcbPlacement,
        BoltFasteningStation fasteningStation,
        [FromKeyedServices(MotionGroup.BoltFasteningBackup)] IAxisMotion backupMotion,
        InspectionStation inspectionStation,
        MachineState state,
        MachineController machine,
        OperationCancellation operations,
        RecipeEditorViewModel recipeEditor,
        RecipeManager recipes,
        MachineStore store,
        InspectionImageLoader images,
        IoSignals io,
        ILogger<TeachingViewModel> logger)
    {
        _liveImageUpdate = Task.CompletedTask;
        _cameraStop = Task.CompletedTask;
        _recipeImageUpdate = Task.CompletedTask;
        _logger = logger;
        _settings = settings;
        _liveImageGate = new();
        _viewCancellation = new();
        _teachingIoGroups = new Dictionary<HardwareArea, TeachingIoGroup[]>
        {
            [HardwareArea.PcbSupply] = [
                new(settings.PcbSupplyHardware, io, machine),
            ],
            [HardwareArea.PcbPlacementHandler] = [
                new(settings.PcbPlacementStationHardware, io, machine),
                new(settings.PcbPlacementHandlerHardware, io, machine),
            ],
            [HardwareArea.BoltFastening] = [
                new(settings.BoltFasteningStationHardware, io, machine),
                new(settings.BoltFasteningHardware, io, machine),
                new(settings.IoBoltHardware, io, machine),
                new(settings.BoltFeederHardware, io, machine),
            ],
            [HardwareArea.InspectionGantry] = [
                new(settings.InspectionGantryHardware, io, machine),
                new(settings.InspectionStationHardware, io, machine),
                new(settings.NgCarrierTransferHardware, io, machine),
                new(settings.NgShuttleHardware, io, machine),
            ],
        };
        InspectionProbe = _teachingIoGroups[HardwareArea.InspectionGantry]
            .SelectMany(group => group.Outputs).Single(row => row.Io.Signal == OutputIo.InspectionProbeDown);
        foreach (var unit in _teachingIoGroups)
        {
            foreach (var row in unit.Value.SelectMany(group => group.Outputs))
            {
                row.ViewCancellation = unit.Key == SelectedTeachingUnit
                    ? _viewCancellation.Token
                    : new(canceled: true);
            }
        }
        MoveModes = Enum.GetValues<TeachingMoveMode>();
        _recipeImageCancellation = new();
        FilteredPoints = [];
        TeachingUnits = [
            HardwareArea.PcbSupply,
            HardwareArea.PcbPlacementHandler,
            HardwareArea.BoltFastening,
            HardwareArea.InspectionGantry,
        ];
        HeatSinkSlots = Enum.GetValues<HeatSinkSlot>();

        State = state;
        Machine = machine;
        RecipeEditor = recipeEditor;
        Operations = operations;
        _store = store;
        _images = images;

        TeachCurrentPositionCommand = new AsyncRelayCommand(TeachCurrentPositionAsync, () => IsTeachCurrentPositionAllowed);
        RecordInspectionPositionCommand = new AsyncRelayCommand(RecordInspectionPositionAsync, () => IsRecordInspectionPositionAllowed);
        MoveToPointCommand = new AsyncRelayCommand(MoveToPointAsync, () => IsMoveToPointAllowed);
        JogCommand = new AsyncRelayCommand<TeachingDirection>(JogAsync);
        StepCommand = new AsyncRelayCommand<TeachingDirection>(StepAsync);
        JogStopCommand = new RelayCommand(JogStop);
        HomeCommand = new AsyncRelayCommand(HomeAsync, () => IsHomeAllowed);
        MoveToHorizontalZCommand = new AsyncRelayCommand(MoveToHorizontalZAsync, () => IsMoveToHorizontalZAllowed);

        ToggleLiveViewCommand = new AsyncRelayCommand(ToggleLiveViewAsync, () => IsToggleLiveViewAllowed);
        InspectDataMatrixCommand = new AsyncRelayCommand(InspectDataMatrixAsync, () => IsDataMatrixInspectionAllowed);
        RegisterFiducialCommand = new AsyncRelayCommand(RegisterFiducialAsync, () => IsFiducialCaptureAllowed && RecipeEditor.IsSaveAllowed);
        FindFiducialCommand = new AsyncRelayCommand(FindFiducialAsync, () => IsFiducialCaptureAllowed);
        CheckAlignmentCommand = new AsyncRelayCommand(CheckAlignmentAsync, () => IsAlignmentTestAllowed);
        MeasureHeightCommand = new AsyncRelayCommand(MeasureHeightAsync, () => IsHeightTestAllowed);
        StopInspectionTestCommand = new RelayCommand(StopInspectionTest, () => IsInspectionTestRunning);
        ApplyLightCommand = new AsyncRelayCommand(ApplyLightAsync, () => IsApplyLightAllowed);
        AddBoltPointCommand = new AsyncRelayCommand(AddBoltPointAsync, () => IsAddBoltPointAllowed);
        RemoveBoltPointCommand = new RelayCommand(RemoveBoltPoint, () => IsRemoveBoltPointAllowed);
        MoveFasteningEarlierCommand = new RelayCommand(MoveFasteningEarlier, () => IsFasteningMoveAllowed(-1));
        MoveFasteningLaterCommand = new RelayCommand(MoveFasteningLater, () => IsFasteningMoveAllowed(1));
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => IsSaveAllowed);
        ReturnFromPickupCommand = new AsyncRelayCommand(ReturnFromPickupAsync, () => IsReturnFromPickupAllowed);

        _commands = [
            ToggleLiveViewCommand,
            InspectDataMatrixCommand,
            RegisterFiducialCommand,
            FindFiducialCommand,
            CheckAlignmentCommand,
            MeasureHeightCommand,
            AddBoltPointCommand,
            ApplyLightCommand,
            JogCommand,
            HomeCommand,
            StepCommand,
            MoveToHorizontalZCommand,
            MoveToPointCommand,
            ReturnFromPickupCommand,
            TeachCurrentPositionCommand,
            RecordInspectionPositionCommand,
            SaveCommand,
        ];
        foreach (var command in _commands)
            command.PropertyChanged += OnCommandChanged;

        _pcbSupply = pcbSupply;
        _pcbPlacement = pcbPlacement;
        _fasteningStation = fasteningStation;
        _backupMotion = backupMotion;
        Inspection = inspectionStation;
        foreach (var input in io.Inputs.Values)
        {
            if (input.Signal is InputIo.InspectionHeatSink1Present or InputIo.InspectionHeatSink2Present)
                input.PropertyChanged += OnInspectionCarrierChanged;
        }
        Recipes = recipes;
        LiveLightLevel = Recipes.Current.BoltInspection.LightLevel;
        CarrierImages = [];
        MoveMode = TeachingMoveMode.Step;

        inspectionStation.FrameReady += UpdateLiveImage;
        inspectionStation.LiveViewChanged += OnLiveViewChanged;
        inspectionStation.Changed += RefreshManualControls;
        state.PropertyChanged += OnMachineStateChanged;
        recipes.Changed += OnRecipeChanged;
        recipeEditor.PropertyChanged += OnRecipeEditorChanged;
        recipeEditor.LoadCommand.PropertyChanged += OnRecipeEditorChanged;

        RefreshTeachingPoints();
        ShowRecipeImages();
    }

    private void OnRecipeEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RecipeEditor.IsSaveAllowed) or nameof(IAsyncRelayCommand.IsRunning))
            RefreshManualControls();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInspectionSelected))]
    [NotifyPropertyChangedFor(nameof(ActiveMotionGroup))]
    [NotifyPropertyChangedFor(nameof(TeachingIoGroups))]
    public partial HardwareArea SelectedTeachingUnit { get; set; } = HardwareArea.InspectionGantry;

    public bool IsBusy => Array.Exists(_commands, static command => command.IsRunning);

    public InspectionStation Inspection { get; }

    public RecipeEditorViewModel RecipeEditor { get; }

    public RecipeManager Recipes { get; }

    public HardwareArea[] TeachingUnits { get; }

    public bool IsInspectionSelected => SelectedTeachingUnit == HardwareArea.InspectionGantry;

    public bool IsFasteningSelected => SelectedTeachingUnit == HardwareArea.BoltFastening;

    partial void OnSelectedTeachingUnitChanging(HardwareArea value)
    {
        if (PositionUpdatesActive)
            UnsubscribeMotionChanges();
    }

    partial void OnSelectedTeachingUnitChanged(HardwareArea value)
    {
        if (PositionUpdatesActive)
            SubscribeMotionChanges();
        CancelTeaching();

        if (Inspection.IsLiveView || ToggleLiveViewCommand.IsRunning)
            _ = RequestCameraStopAsync();

        RefreshTeachingPoints();
        ShowRecipeImages();
        OnPropertyChanged(nameof(Motion));
        OnPropertyChanged(nameof(MoveToHorizontalZLabel));
        OnPropertyChanged(nameof(BoltPointEditorVisible));
        OnPropertyChanged(nameof(IsFasteningSelected));
        RefreshManualControls();
    }

    public void Activate()
    {
        var started = Stopwatch.GetTimestamp();
        _activationStarted = started;
        _logger.LogInformation("Teaching open: unit={Unit}, PCB={Pcb}, recipe={Recipe}, bolts={Bolts}, images={Images}; begin.",
            SelectedTeachingUnit, SelectedPcb, Recipes.Current.Name, Recipes.Current.Pcb.BoltPoints.Count, Recipes.Current.CarrierImages.Count);
        CameraError = null;
        _ = RecipeEditor.RefreshCommand.ExecuteAsync(null);
        var pointsStarted = Stopwatch.GetTimestamp();
        RefreshTeachingPoints();
        _logger.LogInformation("Teaching open: point lists refreshed, points={Points}, elapsed={ElapsedMs:F1} ms.",
            FilteredPoints.Count, Stopwatch.GetElapsedTime(pointsStarted).TotalMilliseconds);
        if (!PositionUpdatesActive)
            SubscribeMotionChanges();
        PositionUpdatesActive = true;
        OnPropertyChanged(nameof(Motion));
        ShowRecipeImages();
        RefreshManualControls();
        _logger.LogInformation("Teaching open: activation finished, elapsed={ElapsedMs:F1} ms; image loading may continue.",
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    public void ReportViewReady(double xamlMilliseconds, double layoutMilliseconds)
    {
        _logger.LogInformation("Teaching open: UI ready; XAML construction={XamlMs:F1} ms, loaded to dispatcher idle={LayoutMs:F1} ms, since activation={TotalMs:F1} ms.",
            xamlMilliseconds, layoutMilliseconds, Stopwatch.GetElapsedTime(_activationStarted).TotalMilliseconds);
    }

    public void Deactivate()
    {
        UnsubscribeMotionChanges();
        PositionUpdatesActive = false;
        // Page/application shutdown must still receive an unconfirmed device stop.
        try
        {
            CancelTeaching(reportDeviceFailure: false);
        }
        finally
        {
            _recipeImageCancellation.Cancel();
            CarrierImages = [];
            _ = RequestCameraStopAsync();
        }
    }

    public async Task ShutdownAsync()
    {
        IAsyncRelayCommand[] commands = [
            .. _commands,
            .. _teachingIoGroups.Values.SelectMany(groups => groups)
                .SelectMany(group => group.Outputs)
                .Select(row => row.ToggleOutputCommand),
        ];
        var pending = CommandShutdown.Capture(commands);
        Task deactivated;
        try
        {
            Deactivate();
            deactivated = Task.CompletedTask;
        }
        catch (Exception exception)
        {
            deactivated = Task.FromException(exception);
        }

        var commandsStopped = CommandShutdown.CancelAndWaitAsync(
            commands,
            deactivated,
            pending);
        try
        {
            await commandsStopped;
        }
        finally
        {
            Task imageUpdate;
            lock (_liveImageGate)
            {
                imageUpdate = _liveImageUpdate;
            }

            // Commands can queue image work while stopping. Capture it after they drain,
            // and preserve their failure alongside any image/camera shutdown failures.
            await CommandShutdown.WaitAsync(commandsStopped, imageUpdate, _recipeImageUpdate, _cameraStop);
        }
    }

    public ManualControlBlock ManualBlock
    {
        get
        {
            if (State.SetupEditingEnabled)
                return ManualControlBlock.None;
            if (State.AutoMode)
                return ManualControlBlock.AutoMode;
            return ManualControlBlock.Busy;
        }
    }

    public IReadOnlyList<TeachingIoGroup> TeachingIoGroups => _teachingIoGroups[SelectedTeachingUnit];

    public TeachingOutputRow InspectionProbe { get; }

    private MachineController Machine { get; }

    public MachineState State { get; }

    private OperationCancellation Operations { get; }

    private bool PositionUpdatesActive { get; set; }

    private void CancelTeaching(bool reportDeviceFailure = true)
    {
        var cancellation = _viewCancellation;
        _viewCancellation = new CancellationTokenSource();
        try
        {
            cancellation.Cancel();
        }
        catch (Exception exception) when (reportDeviceFailure
            && (exception is IOException or MotionException
                || exception is AggregateException aggregate
                    && aggregate.Flatten().InnerExceptions.Any(error => error is IOException or MotionException)))
        {
            if (!State.IsError)
                State.SetError(MachineAlarm.StopFailed, exception);
            else
                _logger.LogError(exception, "Teaching STOP also failed.");
        }
        finally
        {
            cancellation.Dispose();
            foreach (var row in TeachingIoGroups.SelectMany(group => group.Outputs))
            {
                row.ViewCancellation = _viewCancellation.Token;
                row.Refresh();
            }
        }
    }

    private void OnMachineStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshManualControls();
    }

    private void OnInspectionCarrierChanged(object? sender, PropertyChangedEventArgs e)
    {
        var selectedInput = SelectedPcb == HeatSinkSlot.HeatSink1
            ? InputIo.InspectionHeatSink1Present : InputIo.InspectionHeatSink2Present;
        if (sender is IoInputStatus input && input.Signal == selectedInput)
        {
            Interlocked.Increment(ref _inspectionCarrierVersion);
            RefreshManualControls();
        }
    }

    private void OnTeachingMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MotionStatus.Position) or nameof(AxisStatus.State))
            RefreshManualControls();
    }

    private void SubscribeMotionChanges()
    {
        Motion.PropertyChanged += OnTeachingMotionChanged;
        foreach (var axis in Motion.Axes.Values)
            axis.PropertyChanged += OnTeachingMotionChanged;
    }

    private void UnsubscribeMotionChanges()
    {
        Motion.PropertyChanged -= OnTeachingMotionChanged;
        foreach (var axis in Motion.Axes.Values)
            axis.PropertyChanged -= OnTeachingMotionChanged;
    }

    private void OnCommandChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IAsyncRelayCommand.IsRunning))
            return;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsInspectionTestRunning));
        StopInspectionTestCommand.NotifyCanExecuteChanged();
        CheckAlignmentCommand.NotifyCanExecuteChanged();
        MeasureHeightCommand.NotifyCanExecuteChanged();
        ToggleLiveViewCommand.NotifyCanExecuteChanged();
    }

    private void RefreshManualControls()
    {
        if (!PositionUpdatesActive)
            return;
        // Device feedback can arrive on a worker; WPF command subscribers require the UI thread.
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(RefreshManualControls);
            return;
        }
        OnPropertyChanged(nameof(HomeBlock));
        if (!State.ManualMode
            && (Inspection.IsLiveView || ToggleLiveViewCommand.IsRunning))
        {
            _ = RequestCameraStopAsync();
        }

        HomeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsJogXAllowed));
        OnPropertyChanged(nameof(IsJogYAllowed));
        OnPropertyChanged(nameof(IsJogZAllowed));
        OnPropertyChanged(nameof(IsStepXMinusAllowed));
        OnPropertyChanged(nameof(IsStepXPlusAllowed));
        OnPropertyChanged(nameof(IsStepYMinusAllowed));
        OnPropertyChanged(nameof(IsStepYPlusAllowed));
        OnPropertyChanged(nameof(IsStepZMinusAllowed));
        OnPropertyChanged(nameof(IsStepZPlusAllowed));
        MoveToHorizontalZCommand.NotifyCanExecuteChanged();
        foreach (var row in TeachingIoGroups.SelectMany(group => group.Outputs))
            row.Refresh();
        TeachCurrentPositionCommand.NotifyCanExecuteChanged();
        MoveToPointCommand.NotifyCanExecuteChanged();
        RecordInspectionPositionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ManualBlock));
        OnPropertyChanged(nameof(MotionHint));
        SaveCommand.NotifyCanExecuteChanged();
        ReturnFromPickupCommand.NotifyCanExecuteChanged();
        RefreshCameraCommands();
        OnPropertyChanged(nameof(IsAddBoltPointAllowed));
        AddBoltPointCommand.NotifyCanExecuteChanged();
        RegisterFiducialCommand.NotifyCanExecuteChanged();
        FindFiducialCommand.NotifyCanExecuteChanged();
        RemoveBoltPointCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsHeightTestSelected));
        CheckAlignmentCommand.NotifyCanExecuteChanged();
        MeasureHeightCommand.NotifyCanExecuteChanged();
        MoveFasteningEarlierCommand.NotifyCanExecuteChanged();
        MoveFasteningLaterCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    public partial FasteningHead NewFasteningHead { get; set; } = FasteningHead.Shooting;

    [ObservableProperty]
    public partial HeatSinkSlot SelectedPcb { get; set; } = HeatSinkSlot.HeatSink1;

    partial void OnSelectedPcbChanged(HeatSinkSlot value)
    {
        RefreshTeachingPoints();
        RefreshManualControls();
    }

    [ObservableProperty]
    public partial IReadOnlyList<TeachingPoint> FilteredPoints { get; set; }

    [ObservableProperty]
    public partial TeachingPoint? SelectedPoint { get; set; }

    partial void OnSelectedPointChanging(TeachingPoint? value)
    {
        if (PositionUpdatesActive)
            UnsubscribeMotionChanges();
    }

    partial void OnSelectedPointChanged(TeachingPoint? oldValue, TeachingPoint? newValue)
    {
        CancelTeaching();
        InspectDataMatrixCommand.Cancel();
        DataMatrixTestResult = null;
        CameraError = null;
        FiducialImage = null;
        DetectedFiducial = null;
        FiducialMessage = null;
        HeightTestResult = null;
        HeightTestSuccess = null;
        HeightTestSample = null;
        HeightTestReference = null;
        AlignmentTestResult = null;
        InspectionTestMessage = null;
        InspectionTestError = null;
        OnPropertyChanged(nameof(IsFiducialSelected));
        OnPropertyChanged(nameof(FiducialReferenceDiameterMm));
        OnPropertyChanged(nameof(FiducialReferenceRadiusPixels));
        OnPropertyChanged(nameof(FiducialRegistration));
        if (PositionUpdatesActive)
            SubscribeMotionChanges();
        OnPropertyChanged(nameof(ActiveMotionGroup));
        OnPropertyChanged(nameof(Motion));
        OnPropertyChanged(nameof(MoveToHorizontalZLabel));
        if (!Inspection.IsLiveView)
        {
            LiveLightLevel = (SelectedBarcode is { } pcb
                ? Recipes.Current.BoltInspection.GetDataMatrix(pcb).LightLevel
                : newValue?.Fiducial?.LightLevel ?? newValue?.Position.Bolt?.LightLevel)
                ?? Recipes.Current.BoltInspection.LightLevel;
        }
        OnPropertyChanged(nameof(CameraImage));
        OnPropertyChanged(nameof(CameraError));
        RefreshManualControls();
        OnPropertyChanged(nameof(SelectedBarcode));
        OnPropertyChanged(nameof(IsDataMatrixSelected));
        OnPropertyChanged(nameof(LiveDataMatrixRegion));
    }

    [ObservableProperty]
    public partial string? SaveError { get; set; }

    public HeatSinkSlot[] HeatSinkSlots { get; }

    public HeatSinkSlot? SelectedBarcode => SelectedPoint?.Position.Target == TeachingTarget.DataMatrix ? SelectedPcb : null;

    public bool IsDataMatrixSelected => SelectedBarcode is not null;

    public bool BoltPointEditorVisible => IsFasteningSelected || IsInspectionSelected;

    private TeachingPoint? NextTeachingPoint
    {
        get
        {
            if (!IsInspectionSelected)
                return null;
            if (Recipes.Current.FindInspectionImage(SelectedPcb, boltId: null)?.Center is null)
                return FilteredPoints.FirstOrDefault(
                    point => point.Position.Target == TeachingTarget.DataMatrix);
            return Recipes.Current.CarrierImages.Count == 0
                ? null
                : FilteredPoints.FirstOrDefault(
                    point => point.Position.Bolt is { InspectionPosition: null });
        }
    }

    private void RefreshTeachingPoints()
    {
        var selectedTarget = SelectedPoint?.Position.Target;
        var selectedBolt = SelectedPoint?.Position.Bolt;
        var unitMotionGroup = IsFasteningSelected ? MotionGroup.BoltFastening : ActiveMotionGroup;
        var bolts = IsFasteningSelected || IsInspectionSelected
            ? Recipes.Current.Pcb.GetFasteningPoints(_settings.BoltFastening.FirstFasteningHead)
                .Where(bolt => bolt.HeatSink == SelectedPcb).ToArray()
            : [];
        TeachingPoint Point(TeachingTarget target, TeachMode mode, BoltPoint? bolt = null)
        {
            var group = target is TeachingTarget.BackupTransferHeight or TeachingTarget.BackupFasteningHeight
                ? MotionGroup.BoltFasteningBackup : unitMotionGroup;
            return new(new(target, group, mode) { Bolt = bolt }, _settings, Recipes, SelectedPcb);
        }
        TeachingPoint[] points = SelectedTeachingUnit switch
        {
            HardwareArea.PcbSupply => [
                Point(TeachingTarget.SafeZ, TeachMode.ZOnly),
                Point(TeachingTarget.SupplyPcb1Pick, TeachMode.Full),
                Point(TeachingTarget.SupplyPcb2Pick, TeachMode.Full),
                Point(TeachingTarget.SupplyHandoff, TeachMode.Full),
            ],
            HardwareArea.PcbPlacementHandler => [
                Point(TeachingTarget.PlacementHandoff, TeachMode.Full),
                Point(TeachingTarget.PlacementReceiveZ, TeachMode.ZOnly),
                Point(TeachingTarget.HeatSink1PcbPlacement, TeachMode.Full),
                Point(TeachingTarget.HeatSink2PcbPlacement, TeachMode.Full),
            ],
            HardwareArea.BoltFastening => [
                Point(TeachingTarget.SafeZ, TeachMode.ZOnly),
                Point(TeachingTarget.PickupHeadPreliminaryZ, TeachMode.ZOnly),
                Point(TeachingTarget.PickupHeadFasteningZ, TeachMode.ZOnly),
                Point(TeachingTarget.ShootingHeadFasteningZ, TeachMode.ZOnly),
                Point(TeachingTarget.BoltPickup, TeachMode.Full),
                .. bolts.Select(bolt => Point(TeachingTarget.BoltPosition, TeachMode.XYOnly, bolt)),
                Point(TeachingTarget.BackupTransferHeight, TeachMode.ZOnly),
                Point(TeachingTarget.BackupFasteningHeight, TeachMode.ZOnly),
            ],
            HardwareArea.InspectionGantry => [
                Point(TeachingTarget.InspectionWaiting, TeachMode.XYOnly),
                Point(TeachingTarget.NgCarrierPickup, TeachMode.XYOnly),
                Point(TeachingTarget.NgShuttlePlace, TeachMode.XYOnly),
                Point(TeachingTarget.DataMatrix, TeachMode.Image),
                Point(TeachingTarget.Fiducial1, TeachMode.XYOnly),
                Point(TeachingTarget.Fiducial2, TeachMode.XYOnly),
                Point(TeachingTarget.HeightReference1, TeachMode.XYOnly),
                Point(TeachingTarget.HeightReference2, TeachMode.XYOnly),
                Point(TeachingTarget.HeightReference3, TeachMode.XYOnly),
                .. bolts.Select(bolt => Point(TeachingTarget.BoltReference, TeachMode.Image, bolt)),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(SelectedTeachingUnit)),
        };
        FilteredPoints = points
            .OrderBy(point => point.Position.Target switch
            {
                TeachingTarget.DataMatrix => 0,
                TeachingTarget.BoltPosition or TeachingTarget.BoltReference => 1,
                TeachingTarget.BackupTransferHeight or TeachingTarget.BackupFasteningHeight => 4,
                _ => 3,
            })
            .ThenBy(point => point.Group)
            .ThenBy(point => point.Position.Target == TeachingTarget.PlacementHandoff ? 0 : 1)
            .ToArray();
        if (IsFasteningSelected && selectedTarget == TeachingTarget.BoltReference)
            selectedTarget = TeachingTarget.BoltPosition;
        else if (IsInspectionSelected && selectedTarget == TeachingTarget.BoltPosition)
            selectedTarget = TeachingTarget.BoltReference;
        SelectedPoint = FilteredPoints.FirstOrDefault(
            point => selectedBolt is not null
                ? point.Position.Bolt?.Id == selectedBolt.Id && point.Position.Target == selectedTarget
                : point.Position.Target == selectedTarget)
            ?? NextTeachingPoint
                ?? FilteredPoints.FirstOrDefault();
    }

    public IRelayCommand MoveFasteningEarlierCommand { get; }

    private void MoveFasteningEarlier()
    {
        MoveFasteningPoint(-1);
    }

    public IRelayCommand MoveFasteningLaterCommand { get; }

    private void MoveFasteningLater()
    {
        MoveFasteningPoint(1);
    }

    private bool IsFasteningMoveAllowed(int offset)
    {
        if (!State.SetupEditingEnabled || !IsInspectionSelected
            || SelectedPoint?.Position is not { Target: TeachingTarget.BoltReference, Bolt: { } selected })
            return false;
        var bolts = Recipes.Current.Pcb.GetFasteningPoints(_settings.BoltFastening.FirstFasteningHead).ToList();
        var index = bolts.FindIndex(bolt => bolt.Id == selected.Id);
        var target = index + offset;
        return index >= 0 && target >= 0 && target < bolts.Count
            && bolts[target].Head == selected.Head
            && bolts[target].HeatSink == selected.HeatSink;
    }

    private void MoveFasteningPoint(int offset)
    {
        if (!IsFasteningMoveAllowed(offset))
            return;
        var pcb = Recipes.Current.Pcb;
        var bolts = pcb.GetFasteningPoints(_settings.BoltFastening.FirstFasteningHead).ToList();
        var index = bolts.FindIndex(bolt => bolt.Id == SelectedPoint!.Position.Bolt!.Id);
        (bolts[index], bolts[index + offset]) = (bolts[index + offset], bolts[index]);
        pcb.FasteningOrder = bolts.Select(bolt => bolt.Id).ToList();
        RefreshTeachingPoints();
    }

    private void RefreshPointPositions()
    {
        foreach (var point in FilteredPoints)
            point.Refresh();
    }

    private void OnRecipeChanged()
    {
        OnPropertyChanged(nameof(Recipes));
        CameraError = null;
        if (Inspection.IsLiveView || ToggleLiveViewCommand.IsRunning)
            _ = RequestCameraStopAsync();
        SelectedPoint = null;
        if (SelectedPcb == HeatSinkSlot.HeatSink1)
            RefreshTeachingPoints();
        else
            SelectedPcb = HeatSinkSlot.HeatSink1;
        ShowRecipeImages();
    }

    public IAsyncRelayCommand AddBoltPointCommand { get; }

    private async Task AddBoltPointAsync(CancellationToken cancellationToken)
    {
        if (!IsAddBoltPointAllowed)
            return;
        var bolt = new BoltPoint
        {
            HeatSink = SelectedPcb,
            Head = NewFasteningHead,
        };
        var layout = Recipes.Current.Pcb;
        layout.BoltPoints.Add(bolt);
        RefreshTeachingPoints();
        SelectedPoint = FilteredPoints.First(
            point => point.Position.Target == TeachingTarget.BoltReference
                && ReferenceEquals(point.Position.Bolt, bolt));
        if (!await CaptureTeachingImageAsync(recordPosition: true, cancellationToken))
        {
            var error = CameraError;
            layout.BoltPoints.Remove(bolt);
            RefreshTeachingPoints();
            CameraError = error;
        }
    }

    private bool IsInspectionCaptureAllowed => State.SetupEditingEnabled && IsInspectionSelected
        && !State.IsRunning
        && Machine.IsManualMotionReady(ActiveMotionGroup, live: false)
        && Motion.Axes.Values.All(axis => axis.State is { InMotion: false, InPosition: true });

    private bool AreTeachingMarksRegistered => Recipes.Current.BoltInspection.GetFiducials(SelectedPcb)
        is { First.IsRegistered: true, Second.IsRegistered: true };

    private bool IsTeachingAlignmentReady => _settings.InspectionGantry.CameraResolution.HasValue && AreTeachingMarksRegistered;

    public bool IsAddBoltPointAllowed => IsInspectionCaptureAllowed && RecipeEditor.IsSaveAllowed
        && IsTeachingAlignmentReady && Inspection.IsHorizontalMoveAllowed;

    public IRelayCommand RemoveBoltPointCommand { get; }

    private void RemoveBoltPoint()
    {
        if (!IsRemoveBoltPointAllowed)
            return;
        if (SelectedPoint?.Position.Bolt is not { } selectedBolt)
            return;
        var boltId = selectedBolt.Id;
        Recipes.Current.Pcb.BoltPoints.Remove(selectedBolt);
        Recipes.Current.Pcb.FasteningOrder.RemoveAll(id => id == boltId);
        Recipes.Current.CarrierImages.RemoveAll(fov =>
            !fov.IsBarcode && fov.BoltId == boltId && fov.HeatSink == SelectedPcb);
        CarrierImages = CarrierImages.Where(image =>
            image.Metadata.IsBarcode || image.Metadata.BoltId != boltId || image.Metadata.HeatSink != SelectedPcb)
            .ToArray();
        RefreshTeachingPoints();
    }

    public bool IsRemoveBoltPointAllowed
    {
        get
        {
            return State.SetupEditingEnabled
                && IsInspectionSelected
                && SelectedPoint?.Position.Target == TeachingTarget.BoltReference;
        }
    }

    public IAsyncRelayCommand TeachCurrentPositionCommand { get; }
    public IAsyncRelayCommand RecordInspectionPositionCommand { get; }

    private async Task<AxisPosition> MeasureRecipePositionAsync(HeatSinkSlot pcb, AxisPosition cameraPosition, CancellationToken cancellationToken)
    {
        var resumeLive = Inspection.IsLiveView;
        var alignment = await MeasureTeachingAlignmentAsync(pcb, cancellationToken);
        await Inspection.MoveToAsync(cameraPosition, cancellationToken: cancellationToken);
        if (resumeLive)
            await Inspection.StartLiveViewAsync(cancellationToken, LiveLightLevel);
        cancellationToken.ThrowIfCancellationRequested();
        return alignment.Transform(cameraPosition, inverse: true);
    }

    public bool IsRecordInspectionPositionAllowed => SelectedPoint is { Inspection: { } inspection } point
        && (!inspection.IsDataMatrix || inspection.Metadata is not null)
        && IsInspectionSelected && IsTeachingAlignmentReady && State.SetupEditingEnabled && !State.IsRunning
        && Machine.IsManualMotionReady(MotionGroup.InspectionGantry, live: false) && Inspection.IsHorizontalMoveAllowed
        && IsReadTeachingPositionAllowed(point, live: false);

    private Task RecordInspectionPositionAsync(CancellationToken cancellationToken)
    {
        if (!IsRecordInspectionPositionAllowed || SelectedPoint is not { } point)
            return Task.CompletedTask;
        return RecordPositionAsync(point, cancellationToken);
    }

    private async Task TeachCurrentPositionAsync(CancellationToken cancellationToken)
    {
        if (SelectedPoint is not { } point)
            return;
        if (point.Position.Mode == TeachMode.Image)
        {
            if (IsRecordImagePositionAllowed)
                await CaptureTeachingImageAsync(
                    recordPosition: IsDataMatrixSelected && point.Inspection?.Position is null, cancellationToken);
            return;
        }
        await RecordPositionAsync(point, cancellationToken);
    }

    private async Task RecordPositionAsync(TeachingPoint point, CancellationToken cancellationToken)
    {
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            if (!State.SetupEditingEnabled)
                return;
            var work = InspectionWork;
            using var operation = Machine.BeginManualOperation(
                () => point.UsesFiducialAlignment
                    ? Machine.IsManualMotionReady(MotionGroup.InspectionGantry) && work == InspectionWork
                    : State.ManualMode,
                cancellationToken,
                viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            operation.Token.ThrowIfCancellationRequested();
            if (!Motion.Feedback.IsReady || !IsReadTeachingPositionAllowed(point, live: true))
            {
                SaveError = UiText.Get("Home the selected axes and wait for them to stop.");
                return;
            }
            SaveError = null;
            if (point.UsesFiducialAlignment && !AreTeachingMarksRegistered)
            {
                SaveError = UiText.Get("Register both fiducials");
                return;
            }
            if (point.ReferencePhotoTarget is InspectionReferencePoint.HeightReference1
                or InspectionReferencePoint.HeightReference2 or InspectionReferencePoint.HeightReference3)
            {
                var pcb = SelectedPcb;
                await _cameraStop;
                var captured = await Inspection.CaptureCarrierImageAsync(operation.Token, LiveLightLevel);
                var reference = await MeasureRecipePositionAsync(pcb, captured.Center, operation.Token);
                var images = await WithReferencePhotoAsync(pcb, point.ReferencePhotoTarget.Value,
                    InspectionPreviewViewModel.CreateBitmap(captured.Frame), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                point.Teach(reference.X, reference.Y, 0);
                if (await RecipeEditor.SaveAsync(images, operation.Token))
                    CarrierImages = images;
                else
                    SaveError = RecipeEditor.Error ?? UiText.Get("Cancelled");
                return;
            }
            var current = Motion.Feedback.Position;
            operation.Token.ThrowIfCancellationRequested();
            if (point.Inspection is not null)
            {
                var reference = await MeasureRecipePositionAsync(SelectedPcb, new() { X = current.X, Y = current.Y }, operation.Token);
                point.Teach(reference.X, reference.Y, current.Z);
            }
            else
            {
                point.Teach(current.X, current.Y, current.Z);
            }
            OnPropertyChanged(nameof(FiducialRegistration));
            RefreshPointPositions();
            if (point.Storage == TeachingStorage.Machine
                && !await SaveSettingsAsync(operation.Token, point.Setting!))
                return;
            operation.Token.ThrowIfCancellationRequested();
            RefreshManualControls();
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(point.UsesFiducialAlignment ? MachineAlarm.Inspection : MachineAlarm.IoCommunication, exception);
        }
        catch (Exception exception)
        {
            SaveError = UiText.Get(exception);
            _logger.LogError(exception, "Teaching position registration failed.");
        }
    }

    public bool IsTeachCurrentPositionAllowed
    {
        get
        {
            if (SelectedPoint?.Position.Mode == TeachMode.Image)
                return IsRecordImagePositionAllowed;
            return SelectedPoint is { Position.Mode: not TeachMode.Image } point
                && State.SetupEditingEnabled
                && State.ManualMode
                && (!point.UsesFiducialAlignment || IsAddBoltPointAllowed)
                && IsReadTeachingPositionAllowed(point, live: false);
        }
    }

    private bool IsReadTeachingPositionAllowed(TeachingPoint point, bool live)
    {
        MotionAxis[] axes = point.Position.Mode switch
        {
            TeachMode.Full => [MotionAxis.X, MotionAxis.Y, MotionAxis.Z],
            TeachMode.XYOnly or TeachMode.Image => [MotionAxis.X, MotionAxis.Y],
            TeachMode.ZOnly => [MotionAxis.Z],
            _ => [],
        };
        return axes.Length > 0 && axes.All(axis =>
            (live ? Motion.Feedback.GetAxisState(axis) : Motion.Axes[axis].State)
                is { Homed: true, InMotion: false });
    }

    public IAsyncRelayCommand SaveCommand { get; }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            if (!IsSaveAllowed)
                return;
            using var operation = Machine.BeginManualOperation(
                () => !State.AutoMode,
                cancellationToken,
                viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            operation.Token.ThrowIfCancellationRequested();
            RecipeEditor.Error = null;
            if (await SaveSettingsAsync(operation.Token,
                    _settings.PcbSupply, _settings.PcbPlacementHandler, _settings.BoltFastening,
                    _settings.InspectionGantry, _settings.NgCarrierTransfer,
                    _settings.BoltFasteningBackup))
            {
                if (!await RecipeEditor.SaveAsync(cancellationToken: operation.Token))
                    SaveError = UiText.Get("Settings saved; recipe was not saved. ")
                        + (RecipeEditor.Error ?? UiText.Get("Cancelled"));
                else if (IsInspectionSelected)
                {
                    var recipe = Recipes.Current;
                    var inspection = recipe.BoltInspection;
                    _logger.LogInformation(
                        "Recipe {Recipe} saved: maximum shape error (mark 1, mark 2), HeatSink1=({First1}, {Second1}), HeatSink2=({First2}, {Second2}).",
                        recipe.Name, inspection.Fiducials1.First.MaximumShapeError, inspection.Fiducials1.Second.MaximumShapeError,
                        inspection.Fiducials2.First.MaximumShapeError, inspection.Fiducials2.Second.MaximumShapeError);
                    if (IsFiducialSelected)
                        FiducialMessage = UiText.Get("Recipe saved");
                }
            }
            RefreshManualControls();
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(MachineAlarm.IoCommunication, exception);
        }
    }

    public bool IsSaveAllowed => State.SetupEditingEnabled && RecipeEditor.IsSaveAllowed && !RecipeEditor.LoadCommand.IsRunning;

    private async Task<bool> SaveSettingsAsync(
        CancellationToken cancellationToken,
        params Setting[] settings)
    {
        SaveError = null;
        try
        {
            await _store.SaveSettingsAsync(settings, cancellationToken);
            _logger.LogInformation(
                "Teaching settings saved: {Group}.",
                ActiveMotionGroup);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SaveError = UiText.Get("Save cancelled; teaching not saved.");
            return false;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception,
                "Teaching settings save failed: {Group}.", ActiveMotionGroup);
            SaveError = UiText.Format($"Teaching values were not saved: {exception.GetBaseException().Message}");
            return false;
        }
    }

    [ObservableProperty]
    public partial double JogSpeed { get; set; } = 10.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStepXMinusAllowed), nameof(IsStepXPlusAllowed), nameof(IsStepYMinusAllowed), nameof(IsStepYPlusAllowed), nameof(IsStepZMinusAllowed), nameof(IsStepZPlusAllowed))]
    public partial double StepDistance { get; set; } = 0.1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ManualSpeedLabel))]
    public partial TeachingMoveMode MoveMode { get; set; }

    public TeachingMoveMode[] MoveModes { get; }

    public string ManualSpeedLabel => MoveMode == TeachingMoveMode.Step ? UiText.Get("Step speed") : UiText.Get("Jog speed");

    public MotionStatus Motion => State.GetMotionStatus(ActiveMotionGroup);

    public string MoveToHorizontalZLabel
    {
        get
        {
            switch (ActiveMotionGroup)
            {
                case MotionGroup.PcbSupply:
                    return UiText.Get("Z → PCB Travel Height");
                case MotionGroup.PcbPlacementHandler:
                    return UiText.Get("Z → PCB Handoff Height");
                default:
                    return UiText.Get("Z → Common Safe Z");
            }
        }
    }

    public TeachingMotionHint MotionHint
    {
        get
        {
            if (!State.Available)
                return TeachingMotionHint.MotionUnavailable;
            if (HomeBlock == HomeBlockReason.UnitDisabled)
                return TeachingMotionHint.UnitDisabled;
            if (!Motion.IsFeedbackAvailable)
                return TeachingMotionHint.MotionUnavailable;
            if (Motion.Axes.Values.Any(axis => axis.State is { Alarm: true } or { Emergency: true }))
                return TeachingMotionHint.AxisFault;
            if (Motion.Axes.Values.Any(axis => axis.State is { ServoOn: false }))
                return TeachingMotionHint.ServoOff;
            if (Motion.Axes.Values.Any(axis => axis.State is { Homed: false }))
                return TeachingMotionHint.HomeRequired;
            if (SelectedPoint?.Position.Target == TeachingTarget.NgCarrierPickup
                && _settings.NgCarrierTransfer.CarrierPickupPosition is null)
                return TeachingMotionHint.NgPickupPositionRequired;
            switch (ActiveMotionGroup)
            {
                case MotionGroup.PcbPlacementHandler when _pcbPlacement.Lift != StationCylinderState.Up:
                    return TeachingMotionHint.RaisePlacementCylinders;
                case MotionGroup.BoltFastening when !_fasteningStation.IsHorizontalMoveAllowed:
                    return TeachingMotionHint.RaiseFasteningHeads;
                case MotionGroup.BoltFasteningBackup when !IsBackupMoveAllowed:
                    return TeachingMotionHint.RaiseFasteningTooling;
                case MotionGroup.InspectionGantry when !Inspection.IsRaised:
                    return TeachingMotionHint.RaiseNgPickup;
                case MotionGroup.InspectionGantry when !Inspection.IsHorizontalMoveAllowed:
                    return TeachingMotionHint.InspectionXyBlocked;
                case MotionGroup.InspectionGantry when (IsFiducialSelected || SelectedPoint?.UsesFiducialAlignment == true)
                    && _settings.InspectionGantry.CameraResolution is null:
                    return TeachingMotionHint.SetCameraResolution;
                case MotionGroup.InspectionGantry when SelectedPoint is { UsesFiducialAlignment: true } && !AreTeachingMarksRegistered:
                    return TeachingMotionHint.RegisterFiducials;
                case MotionGroup.InspectionGantry when IsHeightTestSelected && Inspection.Station.BackupPlate != StationCylinderState.Down:
                    return TeachingMotionHint.LowerInspectionBackup;
                default:
                    return TeachingMotionHint.None;
            }
        }
    }

    public HomeBlockReason HomeBlock => Machine.GetHomeBlock(ActiveMotionGroup);

    public MotionGroup ActiveMotionGroup
    {
        get
        {
            switch (SelectedTeachingUnit)
            {
                case HardwareArea.PcbSupply:
                    return MotionGroup.PcbSupply;
                case HardwareArea.PcbPlacementHandler:
                    return MotionGroup.PcbPlacementHandler;
                case HardwareArea.BoltFastening:
                    return SelectedPoint?.Position.MotionGroup == MotionGroup.BoltFasteningBackup
                        ? MotionGroup.BoltFasteningBackup : MotionGroup.BoltFastening;
                case HardwareArea.InspectionGantry:
                    return MotionGroup.InspectionGantry;
                default:
                    throw new ArgumentOutOfRangeException(nameof(SelectedTeachingUnit));
            }
        }
    }

    public IAsyncRelayCommand HomeCommand { get; }

    private async Task HomeAsync(CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _viewCancellation.Token);
        await Machine.HomeAsync(ActiveMotionGroup, cancellation.Token);
    }

    private bool IsJogAllowed(MotionAxis axis)
    {
        return !State.IsRunning
            && Machine.IsManualMotionReady(ActiveMotionGroup, live: false)
            && Motion.Feedback.Axes.Contains(axis)
            && ActiveMotionGroup switch
            {
                MotionGroup.PcbSupply or MotionGroup.BoltFastening => true,
                MotionGroup.BoltFasteningBackup => IsBackupMoveAllowed,
                MotionGroup.PcbPlacementHandler => axis == MotionAxis.Z
                    || _pcbPlacement.Lift == StationCylinderState.Up,
                MotionGroup.InspectionGantry => Inspection.IsHorizontalMoveAllowed,
                _ => false,
            };
    }

    public bool IsHomeAllowed => Machine.IsManualHomeAllowed(ActiveMotionGroup);

    private bool IsBackupMoveAllowed
    {
        get
        {
            return _fasteningStation.PickupHeadPosition == StationCylinderState.Up
                && _fasteningStation.ShootingHeadPosition == StationCylinderState.Up
                && _fasteningStation.PickupTablePosition == StationCylinderState.Up;
        }
    }

    public bool IsJogXAllowed => IsJogAllowed(MotionAxis.X);
    public bool IsJogYAllowed => IsJogAllowed(MotionAxis.Y);
    public bool IsJogZAllowed => IsJogAllowed(MotionAxis.Z);

    public bool IsStepXMinusAllowed => IsStepAllowed(TeachingDirection.XMinus);
    public bool IsStepXPlusAllowed => IsStepAllowed(TeachingDirection.XPlus);
    public bool IsStepYMinusAllowed => IsStepAllowed(TeachingDirection.YMinus);
    public bool IsStepYPlusAllowed => IsStepAllowed(TeachingDirection.YPlus);
    public bool IsStepZMinusAllowed => IsStepAllowed(TeachingDirection.ZMinus);
    public bool IsStepZPlusAllowed => IsStepAllowed(TeachingDirection.ZPlus);

    public IAsyncRelayCommand<TeachingDirection> JogCommand { get; }

    private async Task JogAsync(TeachingDirection direction, CancellationToken cancellationToken)
    {
        var group = ActiveMotionGroup;
        var (axis, sign) = Resolve(direction);
        var velocity = sign * JogSpeed;
        var viewCancellation = _viewCancellation.Token;
        var activeCancellation = cancellationToken;
        try
        {
            SaveError = null;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(group)
                    && (group != MotionGroup.BoltFasteningBackup || IsBackupMoveAllowed),
                cancellationToken,
                viewCancellation);
            if (operation is null)
                return;
            activeCancellation = operation.Token;
            if (State.IsRunningFor(includeOperations: false))
                return;
            operation.Token.ThrowIfCancellationRequested();
            switch (group)
            {
                case MotionGroup.PcbSupply:
                    await _pcbSupply.JogAsync(axis, velocity, operation.Token);
                    break;
                case MotionGroup.PcbPlacementHandler:
                    await _pcbPlacement.JogAsync(axis, velocity, operation.Token);
                    break;
                case MotionGroup.BoltFastening:
                    await _fasteningStation.JogAsync(axis, velocity, operation.Token);
                    break;
                case MotionGroup.BoltFasteningBackup:
                    await _backupMotion.JogAsync(axis, velocity, operation.Token);
                    break;
                case MotionGroup.InspectionGantry:
                    await Inspection.JogAsync(axis, velocity, operation.Token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(group));
            }
        }
        catch (OperationCanceledException) when (activeCancellation.IsCancellationRequested
            || viewCancellation.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
        }
        catch (ArgumentException exception)
        {
            SaveError = UiText.Format($"Motion settings or target are invalid: {UiText.Get(exception)}");
            _logger.LogWarning(exception, "Teaching motion rejected invalid settings or target.");
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(Machine.GetMotionAlarm(group), exception);
        }
    }

    public IRelayCommand JogStopCommand { get; }

    private void JogStop()
    {
        CancelTeaching();
    }

    public bool IsMoveToHorizontalZAllowed
    {
        get
        {
            return IsJogAllowed(MotionAxis.Z)
                && ActiveMotionGroup != MotionGroup.BoltFasteningBackup
                && (ActiveMotionGroup != MotionGroup.PcbPlacementHandler
                    || _pcbPlacement.Lift == StationCylinderState.Up);
        }
    }

    public IAsyncRelayCommand MoveToHorizontalZCommand { get; }

    private async Task MoveToHorizontalZAsync(CancellationToken cancellationToken)
    {
        var commandGroup = ActiveMotionGroup;
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            SaveError = null;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(commandGroup),
                cancellationToken,
                viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            if (State.IsRunningFor(includeOperations: false))
                return;
            operation.Token.ThrowIfCancellationRequested();
            switch (commandGroup)
            {
                case MotionGroup.PcbSupply:
                    await _pcbSupply.MoveAxisAsync(
                        MotionAxis.Z, _settings.PcbSupply.TravelZ, operation.Token);
                    break;
                case MotionGroup.PcbPlacementHandler:
                    await _pcbPlacement.MoveAxisAsync(
                        MotionAxis.Z, _settings.PcbPlacementHandler.HandoffPosition.Z, operation.Token);
                    break;
                case MotionGroup.BoltFastening:
                    await _fasteningStation.MoveZAsync(_settings.BoltFastening.SafeZ, operation.Token);
                    break;
                case MotionGroup.InspectionGantry:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(ActiveMotionGroup));
            }
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
        }
        catch (ArgumentException exception)
        {
            SaveError = UiText.Format($"Motion settings or target are invalid: {UiText.Get(exception)}");
            _logger.LogWarning(exception, "Teaching motion rejected invalid settings or target.");
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(Machine.GetMotionAlarm(commandGroup), exception);
        }
    }

    public bool IsStepAllowed(TeachingDirection direction)
    {
        var (axis, sign) = Resolve(direction);
        if (!IsJogAllowed(axis))
            return false;
        var position = Motion.Position;
        var current = axis switch
        {
            MotionAxis.X => position.X,
            MotionAxis.Y => position.Y,
            MotionAxis.Z => position.Z,
            _ => null,
        };
        if (current is null)
            return false;
        return double.IsFinite(current.Value + sign * StepDistance);
    }

    private static (MotionAxis Axis, int Sign) Resolve(TeachingDirection direction)
    {
        switch (direction)
        {
            case TeachingDirection.XMinus:
                return (MotionAxis.X, -1);
            case TeachingDirection.XPlus:
                return (MotionAxis.X, 1);
            case TeachingDirection.YMinus:
                return (MotionAxis.Y, -1);
            case TeachingDirection.YPlus:
                return (MotionAxis.Y, 1);
            case TeachingDirection.ZMinus:
                return (MotionAxis.Z, -1);
            case TeachingDirection.ZPlus:
                return (MotionAxis.Z, 1);
            default:
                throw new ArgumentOutOfRangeException(nameof(direction));
        }
    }

    public IAsyncRelayCommand<TeachingDirection> StepCommand { get; }

    private async Task StepAsync(TeachingDirection direction, CancellationToken cancellationToken)
    {
        var commandGroup = ActiveMotionGroup;
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            SaveError = null;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(commandGroup)
                    && (commandGroup != MotionGroup.BoltFasteningBackup || IsBackupMoveAllowed),
                cancellationToken,
                viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            if (State.IsRunningFor(includeOperations: false))
                return;
            operation.Token.ThrowIfCancellationRequested();
            var current = Motion.Feedback.Position;
            var (axis, sign) = Resolve(direction);
            var position = axis switch
            {
                MotionAxis.X => current.X,
                MotionAxis.Y => current.Y,
                MotionAxis.Z => current.Z,
                _ => throw new ArgumentOutOfRangeException(nameof(direction)),
            };
            var target = position + sign * StepDistance;
            switch (commandGroup)
            {
                case MotionGroup.PcbSupply:
                    await _pcbSupply.AdjustAxisAsync(axis, target, JogSpeed, operation.Token);
                    break;
                case MotionGroup.PcbPlacementHandler:
                    await _pcbPlacement.AdjustAxisAsync(axis, target, JogSpeed, operation.Token);
                    break;
                case MotionGroup.BoltFastening:
                    await _fasteningStation.AdjustAxisAsync(axis, target, JogSpeed, operation.Token);
                    break;
                case MotionGroup.BoltFasteningBackup:
                    await _backupMotion.MoveAxisAsync(axis, target, JogSpeed, operation.Token);
                    break;
                case MotionGroup.InspectionGantry:
                    await Inspection.MoveAxisAsync(axis, target, JogSpeed, operation.Token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(ActiveMotionGroup));
            }
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
        }
        catch (ArgumentException exception)
        {
            SaveError = UiText.Format($"Motion settings or target are invalid: {UiText.Get(exception)}");
            _logger.LogWarning(exception, "Teaching motion rejected invalid settings or target.");
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(Machine.GetMotionAlarm(commandGroup), exception);
        }
    }

    public IAsyncRelayCommand ReturnFromPickupCommand { get; }

    private async Task ReturnFromPickupAsync(CancellationToken cancellationToken)
    {
        var commandGroup = ActiveMotionGroup;
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            SaveError = null;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(commandGroup),
                cancellationToken,
                viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            if (State.IsRunningFor(includeOperations: false))
                return;
            operation.Token.ThrowIfCancellationRequested();
            await _fasteningStation.ReturnFromPickupAsync(operation.Token);
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
        }
        catch (ArgumentException exception)
        {
            SaveError = UiText.Format($"Motion settings or target are invalid: {UiText.Get(exception)}");
            _logger.LogWarning(exception, "Teaching motion rejected invalid settings or target.");
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(Machine.GetMotionAlarm(commandGroup), exception);
        }
    }

    public bool IsReturnFromPickupAllowed
    {
        get
        {
            return ActiveMotionGroup == MotionGroup.BoltFastening
                && !State.IsRunning
                && Machine.IsManualMotionReady(ActiveMotionGroup, live: false);
        }
    }

    public IAsyncRelayCommand MoveToPointCommand { get; }

    internal string? MoveTargetLabel
    {
        get
        {
            if (SelectedPoint is { UsesFiducialAlignment: true, Coordinates: { } position })
                return UiText.Format($"Fiducials 1 → 2 → corrected XY (taught X {position.X:F3}  Y {position.Y:F3})");
            return SelectedPoint?.PositionLabel;
        }
    }

    private async Task MoveToPointAsync(CancellationToken cancellationToken)
    {
        var point = SelectedPoint!;
        var commandGroup = ActiveMotionGroup;
        var work = InspectionWork;
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            SaveError = null;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(commandGroup)
                    && (!point.UsesFiducialAlignment || work == InspectionWork)
                    && (commandGroup != MotionGroup.BoltFasteningBackup || IsBackupMoveAllowed),
                cancellationToken,
                viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            if (State.IsRunningFor(includeOperations: false))
                return;
            operation.Token.ThrowIfCancellationRequested();
            var position = point.Position;
            switch (position.MotionGroup)
            {
                case MotionGroup.PcbSupply:
                    await _pcbSupply.MoveToTeachingPositionAsync(position, point.MovePosition, operation.Token);
                    break;
                case MotionGroup.PcbPlacementHandler:
                    await _pcbPlacement.MoveToTeachingPositionAsync(position, point.MovePosition, operation.Token);
                    break;
                case MotionGroup.BoltFastening:
                    await _fasteningStation.MoveToTeachingPositionAsync(position, point.MovePosition, operation.Token);
                    break;
                case MotionGroup.BoltFasteningBackup:
                    await _backupMotion.MoveAxisAsync(
                        MotionAxis.Z, point.MovePosition.Z, _settings.BoltFasteningBackup.Motion.ZSpeed, operation.Token);
                    break;
                case MotionGroup.InspectionGantry when position.Target == TeachingTarget.NgCarrierPickup:
                    await Inspection.MoveToCarrierAsync(NgTransferDestination.Station, operation.Token);
                    break;
                case MotionGroup.InspectionGantry when point.UsesFiducialAlignment:
                    var taught = point.MovePosition;
                    var resumeLive = Inspection.IsLiveView;
                    var pcb = SelectedPcb;
                    try
                    {
                        var alignment = await MeasureTeachingAlignmentAsync(pcb, operation.Token);
                        var target = alignment.Transform(taught);
                        await Inspection.MoveToAsync(target, cancellationToken: operation.Token);
                        var actual = Inspection.Motion.Feedback.Position;
                        _logger.LogInformation(
                            "Teaching corrected move {Pcb}/{Point}: taught=({TaughtX:F3}, {TaughtY:F3}), target=({TargetX:F3}, {TargetY:F3}), "
                                + "actual=({ActualX:F3}, {ActualY:F3}) mm, angle={Angle:F4} deg, first={First}, second={Second}.",
                            pcb, point.Name, taught.X, taught.Y, target.X, target.Y, actual.X, actual.Y,
                            alignment.AngleDegrees, alignment.First, alignment.Second);
                    }
                    catch (FiducialDetectionException exception)
                    {
                        SaveError = $"{InspectionTestMessage}: {UiText.Get(exception)}";
                        InspectionTestMessage = null;
                        _logger.LogWarning("Teaching corrected move {Pcb}/{Point} stopped: {Reason}.", pcb, point.Name, SaveError);
                    }
                    if (resumeLive)
                        await Inspection.StartLiveViewAsync(operation.Token, LiveLightLevel);
                    break;
                case MotionGroup.InspectionGantry:
                    await Inspection.MoveToAsync(point.MovePosition, cancellationToken: operation.Token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(point));
            }
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
            if (point.UsesFiducialAlignment && !viewToken.IsCancellationRequested && work != InspectionWork)
            {
                AlignmentTestResult = null;
                InspectionTestMessage = UiText.Get("Inspection target changed");
            }
        }
        catch (ArgumentException exception)
        {
            SaveError = UiText.Format($"Motion settings or target are invalid: {UiText.Get(exception)}");
            _logger.LogWarning(exception, "Teaching motion rejected invalid settings or target.");
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            Machine.ReportManualFailure(Machine.GetMotionAlarm(commandGroup), exception);
        }
        catch (Exception exception) when (point.UsesFiducialAlignment)
        {
            InspectionTestMessage = null;
            SaveError = UiText.Get(exception);
            _logger.LogError(exception, "Teaching move failed for {Point}.", point.Name);
        }
    }

    public bool IsMoveToPointAllowed
    {
        get
        {
            if (SelectedPoint is not { } point || State.IsRunning)
                return false;
            var group = ActiveMotionGroup;
            if (!Machine.IsManualMotionReady(group, live: false))
                return false;
            switch (group)
            {
                case MotionGroup.PcbPlacementHandler when _pcbPlacement.Lift != StationCylinderState.Up:
                case MotionGroup.BoltFasteningBackup when !IsBackupMoveAllowed:
                    return false;
                case MotionGroup.PcbSupply:
                    return _pcbSupply.IsMoveToTeachingPositionAllowed(point.Position);
            }
            var position = point.Position;
            if (point.UsesFiducialAlignment && !IsTeachingAlignmentReady)
                return false;
            return (position.Mode == TeachMode.ZOnly || IsHorizontalMoveAllowed) && position.HasPosition;
        }
    }

    private bool IsHorizontalMoveAllowed
    {
        get
        {
            switch (ActiveMotionGroup)
            {
                case MotionGroup.PcbPlacementHandler:
                    return _pcbPlacement.Lift == StationCylinderState.Up;
                case MotionGroup.BoltFastening:
                    return _fasteningStation.IsHorizontalMoveAllowed;
                case MotionGroup.InspectionGantry:
                    return Inspection.IsHorizontalMoveAllowed;
                default:
                    return false;
            }
        }
    }

    [ObservableProperty]
    public partial int LiveLightLevel { get; set; }

    partial void OnLiveLightLevelChanging(int value)
    {
        if (value is < 0 or > 255)
            throw new ArgumentOutOfRangeException(nameof(value), UiText.Get("Use 0 to 255."));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraImage))]
    public partial BitmapSource? LiveImage { get; set; }

    partial void OnLiveImageChanged(BitmapSource? oldValue, BitmapSource? newValue)
    {
        if (newValue is null)
        {
            InspectDataMatrixCommand.Cancel();
            DataMatrixTestResult = null;
        }
        if (oldValue?.PixelWidth != newValue?.PixelWidth || oldValue?.PixelHeight != newValue?.PixelHeight)
        {
            OnPropertyChanged(nameof(LiveDataMatrixRegion));
            RefreshCameraCommands();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraImage))]
    [NotifyPropertyChangedFor(nameof(CameraError))]
    [NotifyPropertyChangedFor(nameof(LiveDataMatrixRegion))]
    public partial IReadOnlyList<RecipeImageItem> CarrierImages { get; set; }

    private RecipeImageItem? SelectedReferenceImage => SelectedPoint?.ReferencePhotoTarget is { } target
        ? CarrierImages.FirstOrDefault(item => item.Metadata.HeatSink == SelectedPcb && item.Metadata.ReferencePoint == target)
        : SelectedPoint?.Inspection?.FindImage(CarrierImages);

    public string? CameraError
    {
        get => field ?? SelectedReferenceImage?.Error ?? (Inspection.LiveViewError is { } liveError ? UiText.Get(liveError) : null);
        private set => SetProperty(ref field, value);
    }

    public BitmapSource? CameraImage
    {
        get
        {
            if (Inspection.IsLiveView)
                return LiveImage;
            return FiducialImage ?? SelectedReferenceImage?.Image;
        }
    }

    public IAsyncRelayCommand InspectDataMatrixCommand { get; }
    public bool IsDataMatrixInspectionAllowed => IsDataMatrixSelected && Inspection.IsLiveView && LiveImage is not null;

    [ObservableProperty]
    public partial string? DataMatrixTestResult { get; private set; }

    public Rect? LiveDataMatrixRegion
    {
        get
        {
            if (SelectedPoint?.Inspection is not { IsDataMatrix: true } point || LiveImage is not { } image)
                return null;
            var region = point.GetDataMatrixRegion(image);
            return new Rect(region.X, region.Y, region.Width, region.Height);
        }
    }

    private async Task InspectDataMatrixAsync(CancellationToken cancellationToken)
    {
        if (!Inspection.IsLiveView || LiveImage is not { } image || SelectedPoint?.Inspection is not { IsDataMatrix: true } point)
            return;
        DataMatrixTestResult = null;
        InspectionTestError = null;
        try
        {
            var region = point.GetDataMatrixRegion(image);
            var settings = Recipes.Current.BoltInspection.GetDataMatrix(point.HeatSink);
            var result = await Task.Run(() => DataMatrixReader.Read(
                InspectionPreviewViewModel.CreateFrame(image), region, settings, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            DataMatrixTestResult = result.Text ?? string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            InspectionTestError = UiText.Get(exception);
            _logger.LogError(exception, "Live Data Matrix inspection failed for {Pcb}.", point.HeatSink);
        }
    }

    public IAsyncRelayCommand RegisterFiducialCommand { get; }
    public IAsyncRelayCommand FindFiducialCommand { get; }
    public IAsyncRelayCommand CheckAlignmentCommand { get; }
    public IAsyncRelayCommand MeasureHeightCommand { get; }
    public IRelayCommand StopInspectionTestCommand { get; }

    public bool IsInspectionTestRunning => CheckAlignmentCommand.IsRunning || MeasureHeightCommand.IsRunning;

    private void StopInspectionTest()
    {
        CheckAlignmentCommand.Cancel();
        MeasureHeightCommand.Cancel();
    }

    public bool IsHeightTestSelected => IsInspectionSelected && SelectedPoint?.Position.Target
        is TeachingTarget.BoltReference or TeachingTarget.HeightReference1
            or TeachingTarget.HeightReference2 or TeachingTarget.HeightReference3;

    public bool IsAlignmentTestAllowed => IsInspectionSelected && IsTeachingAlignmentReady && !State.IsRunning
        && Machine.IsManualMotionReady(MotionGroup.InspectionGantry, live: false)
        && Inspection.IsHorizontalMoveAllowed;

    public bool IsHeightTestAllowed => IsHeightTestSelected && IsTeachingAlignmentReady && !State.IsRunning
        && Machine.IsManualMotionReady(MotionGroup.InspectionGantry, live: false)
        && SelectedPoint?.Coordinates is not null && Inspection.Station.BackupPlate == StationCylinderState.Down;

    [ObservableProperty]
    public partial string? HeightTestResult { get; private set; }

    [ObservableProperty]
    public partial bool? HeightTestSuccess { get; private set; }

    [ObservableProperty]
    public partial HeightSample? HeightTestSample { get; private set; }

    [ObservableProperty]
    public partial double? HeightTestReference { get; private set; }

    [ObservableProperty]
    public partial string? AlignmentTestResult { get; private set; }

    [ObservableProperty]
    public partial string? InspectionTestMessage { get; private set; }

    [ObservableProperty]
    public partial string? InspectionTestError { get; private set; }

    private async Task CheckAlignmentAsync(CancellationToken cancellationToken)
    {
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        FiducialImage = null;
        DetectedFiducial = null;
        FiducialMessage = null;
        try
        {
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(MotionGroup.InspectionGantry), cancellationToken, viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            await MeasureTeachingAlignmentAsync(SelectedPcb, operation.Token);
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested || viewToken.IsCancellationRequested)
        {
            if (!viewToken.IsCancellationRequested)
                InspectionTestMessage = UiText.Get("Cancelled");
        }
        catch (Exception exception)
        {
            if (!viewToken.IsCancellationRequested)
                InspectionTestError = UiText.Get(exception);
            _logger.LogError(exception, "Teaching alignment check failed.");
            if (MachineController.IsDeviceFailure(exception))
                Machine.ReportManualFailure(MachineAlarm.Inspection, exception);
        }
    }

    private async Task<PcbAlignment> MeasureTeachingAlignmentAsync(HeatSinkSlot pcb, CancellationToken cancellationToken)
    {
        var work = InspectionWork;
        SaveError = null;
        CameraError = null;
        InspectionTestError = null;
        InspectionTestMessage = null;
        AlignmentTestResult = null;
        await _cameraStop;
        cancellationToken.ThrowIfCancellationRequested();
        var fiducials = Recipes.Current.BoltInspection.GetFiducials(pcb);
        if (_settings.InspectionGantry.CameraResolution is null)
            throw new InvalidOperationException(UiText.Get("Set camera resolution"));
        if (!fiducials.First.IsRegistered || !fiducials.Second.IsRegistered)
            throw new InvalidOperationException(UiText.Get("Register both fiducials"));
        var alignment = await Inspection.MeasureAlignmentAsync(pcb, cancellationToken, name => InspectionTestMessage = name);
        cancellationToken.ThrowIfCancellationRequested();
        if (work != InspectionWork)
            throw new InvalidOperationException(UiText.Get("Inspection target changed"));
        InspectionTestMessage = null;
        var (first, second) = (alignment.First, alignment.Second);
        var offset = alignment.MidpointOffsetMm;
        AlignmentTestResult = UiText.Format($"Mark midpoint: X {offset.X:+0.###;-0.###;0} mm / Y {offset.Y:+0.###;-0.###;0} mm / Rotation {alignment.AngleDegrees:+0.###;-0.###;0}°")
            + "   " + UiText.Format($"Mark 1 score {first.MatchScore:0.##} · Mark 2 score {second.MatchScore:0.##}");
        return alignment;
    }

    private async Task MeasureHeightAsync(CancellationToken cancellationToken)
    {
        if (!IsHeightTestSelected || SelectedPoint?.Coordinates is not { } position)
            return;
        var point = SelectedPoint;
        var pcb = SelectedPcb;
        var bolt = point.Position.Bolt;
        var reference = Recipes.Current.BoltInspection.GetHeightReference(pcb);
        var work = InspectionWork;
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        HeightTestResult = null;
        HeightTestSuccess = null;
        HeightTestSample = null;
        HeightTestReference = null;
        AlignmentTestResult = null;
        InspectionTestMessage = null;
        InspectionTestError = null;
        try
        {
            var limits = bolt?.GetHeightLimits(Recipes.Current.Pcb.GetBoltOrdinal(bolt.Id));
            if (limits.HasValue)
                reference.Validate();
            if (Inspection.Station.BackupPlate != StationCylinderState.Down)
                throw new InvalidOperationException(UiText.Get("Lower the inspection backup before measuring"));
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(MotionGroup.InspectionGantry)
                    && Inspection.Station.BackupPlate == StationCylinderState.Down
                    && work == InspectionWork,
                cancellationToken, viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            await _cameraStop;
            await Inspection.PrepareMeasurementAsync(operation.Token);
            var alignment = await MeasureTeachingAlignmentAsync(pcb, operation.Token);
            var plane = limits is null ? null : await Inspection.MeasureReferencePlaneAsync(pcb, alignment, operation.Token,
                name => InspectionTestMessage = name);
            InspectionTestMessage = point.Name;
            var sample = await Inspection.MeasureHeightAtAsync(alignment.Transform(position), operation.Token, reading =>
            {
                if (operation.Token.IsCancellationRequested || SelectedPoint != point)
                    return;
                HeightTestReference = plane?.HeightAt(reading.X, reading.Y);
                HeightTestSample = reading;
            });
            operation.Token.ThrowIfCancellationRequested();
            HeightTestResult = UiText.Format($"Measured: {sample.Value:0.###} mm");
            if (limits is { } range && plane is not null)
            {
                var result = new BoltHeightResult(DateTimeOffset.Now, sample, plane.HeightAt(sample.X, sample.Y),
                    range.Minimum, range.Maximum);
                HeightTestSuccess = result.Success;
                HeightTestResult += "\n" + UiText.Format($"Reference: {result.ReferenceHeight:0.###} mm / Height: {result.Height:0.###} mm")
                    + "\n" + UiText.Format($"Limits: {result.Minimum:0.###}–{result.Maximum:0.###} mm / {(result.Success ? "OK" : "NG")}");
            }
            InspectionTestMessage = null;
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested || viewToken.IsCancellationRequested)
        {
            if (!viewToken.IsCancellationRequested)
            {
                if (work != InspectionWork)
                {
                    AlignmentTestResult = null;
                    HeightTestSample = null;
                    HeightTestReference = null;
                    InspectionTestMessage = UiText.Get("Inspection target changed");
                }
                else
                    InspectionTestMessage = UiText.Get("Cancelled");
            }
        }
        catch (Exception exception)
        {
            if (!viewToken.IsCancellationRequested)
                InspectionTestError = UiText.Get(exception);
            _logger.LogError(exception, "Teaching height measurement failed.");
            if (MachineController.IsDeviceFailure(exception))
                Machine.ReportManualFailure(MachineAlarm.Inspection, exception);
        }
    }

    public bool IsFiducialSelected => SelectedPoint?.Fiducial is not null;
    public double? FiducialReferenceDiameterMm
    {
        get => SelectedPoint?.Fiducial is { } mark
            ? FiducialDetector.GetReferenceDiameterMm(mark, _settings.InspectionGantry.CameraResolution) : null;
        set
        {
            if (SelectedPoint?.Fiducial is not { } mark)
                return;
            mark.ReferenceDiameterMm = value ?? throw new ArgumentException(UiText.Get("Enter a positive fiducial diameter"));
            OnPropertyChanged();
            OnPropertyChanged(nameof(FiducialReferenceRadiusPixels));
        }
    }

    public double? FiducialReferenceRadiusPixels => FiducialReferenceDiameterMm / (2 * _settings.InspectionGantry.CameraResolution);

    public string FiducialRegistration
    {
        get
        {
            string Status(FiducialMark mark)
            {
                return UiText.Get(mark.IsRegistered ? "Registered" : "Not registered");
            }
            var marks = Recipes.Current.BoltInspection.GetFiducials(SelectedPcb);
            return UiText.Format($"Fiducial 1: {Status(marks.First)} / Fiducial 2: {Status(marks.Second)}");
        }
    }
    public bool IsFiducialCaptureAllowed => IsFiducialSelected && _settings.InspectionGantry.CameraResolution.HasValue
        && IsInspectionCaptureAllowed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CameraImage))]
    public partial BitmapSource? FiducialImage { get; private set; }

    [ObservableProperty]
    public partial FiducialDetection? DetectedFiducial { get; private set; }

    [ObservableProperty]
    public partial string? FiducialMessage { get; private set; }

    private Task RegisterFiducialAsync(CancellationToken cancellationToken)
    {
        return CaptureFiducialAsync(registering: true, cancellationToken);
    }

    private Task FindFiducialAsync(CancellationToken cancellationToken)
    {
        return CaptureFiducialAsync(registering: false, cancellationToken);
    }

    private async Task CaptureFiducialAsync(bool registering, CancellationToken cancellationToken)
    {
        if (!IsFiducialCaptureAllowed || SelectedPoint is not { Fiducial: { } mark } point)
            return;
        if (registering && !RecipeEditor.IsSaveAllowed)
        {
            FiducialMessage = null;
            SaveError = UiText.Get("Enter a recipe name before saving.");
            return;
        }
        var pcb = SelectedPcb;
        var context = $"teaching {(registering ? "register" : "find")}/{Recipes.Current.Name}/{pcb}/{point.ReferencePhotoTarget}";
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        try
        {
            CameraError = null;
            FiducialMessage = null;
            DetectedFiducial = null;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(MotionGroup.InspectionGantry), cancellationToken, viewToken);
            if (operation is null)
                return;
            activeToken = operation.Token;
            await _cameraStop;
            operation.Token.ThrowIfCancellationRequested();
            var lightLevel = LiveLightLevel;
            _logger.LogInformation("Fiducial teaching capture requested {Context}: light={Light}.", context, lightLevel);
            var captured = await Inspection.CaptureCarrierImageAsync(operation.Token, lightLevel);
            FiducialImage = InspectionPreviewViewModel.CreateBitmap(captured.Frame);
            var learnContour = registering || mark.Contour.Length < 5;
            var resolution = _settings.InspectionGantry.CameraResolution
                ?? throw new InvalidOperationException(UiText.Get("Set camera resolution"));
            var (found, offset) = await Task.Run(() => Inspection.DetectFiducial(captured, mark, resolution, context, learnContour), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            DetectedFiducial = found;
            if (registering)
            {
                var center = _settings.InspectionGantry.ToMachinePosition(captured.Center, found.Center, captured.Frame.Width, captured.Frame.Height);
                var images = await WithReferencePhotoAsync(pcb, point.ReferencePhotoTarget!.Value, FiducialImage, operation.Token);
                // Keep the original size reference when re-registering a legacy recipe.
                mark.ReferenceDiameterMm ??= FiducialDetector.GetReferenceDiameterMm(mark, resolution);
                mark.MarkPosition = new() { X = center.X, Y = center.Y };
                mark.Contour = found.Contour;
                mark.ImageWidth = captured.Frame.Width;
                mark.ImageHeight = captured.Frame.Height;
                mark.LightLevel = LiveLightLevel;
                RefreshPointPositions();
                OnPropertyChanged(nameof(FiducialRegistration));
                if (await RecipeEditor.SaveAsync(images, operation.Token))
                {
                    CarrierImages = images;
                    SaveError = null;
                    FiducialMessage = UiText.Get("Contour registered and saved");
                    _logger.LogInformation("Fiducial saved {Context}: taught XY=({X:F3}, {Y:F3}) mm.", context, center.X, center.Y);
                }
                else
                {
                    SaveError = RecipeEditor.Error ?? UiText.Get("Cancelled");
                    _logger.LogWarning("Fiducial save failed {Context}: {Reason}.", context, SaveError);
                    return;
                }
            }
            else
            {
                FiducialMessage = $"ΔX {offset.X:0.###}  ΔY {offset.Y:0.###} mm";
                if (found.MatchScore is { } score)
                    FiducialMessage += $"   {UiText.Get("Match score")} {score:0.##}   {UiText.Get("Shape error")} {found.ShapeError:F5}";
            }
            FiducialMessage += "   " + UiText.Format($"Measured diameter: {found.RadiusPixels * 2 * resolution:0.###} mm");
            FiducialMessage += "   " + UiText.Format($"Circularity {found.Circularity:0.###}");
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested || viewToken.IsCancellationRequested)
        {
            _logger.LogInformation("Fiducial cancelled {Context}.", context);
        }
        catch (FiducialDetectionException exception)
        {
            CameraError = UiText.Get(exception);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Fiducial teaching failed {Context}.", context);
            CameraError = UiText.Get(exception);
        }
    }

    public IAsyncRelayCommand ApplyLightCommand { get; }

    private async Task ApplyLightAsync(CancellationToken cancellationToken)
    {
        if (!IsApplyLightAllowed)
            return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _viewCancellation.Token);
        try
        {
            CameraError = null;
            await Inspection.ApplyLiveLightAsync(LiveLightLevel, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Teaching light adjustment failed.");
            CameraError = UiText.Get(exception);
        }
    }

    public bool IsApplyLightAllowed => IsInspectionSelected && State.SetupEditingEnabled && Inspection.IsLiveView;

    public IAsyncRelayCommand ToggleLiveViewCommand { get; }

    private async Task ToggleLiveViewAsync(CancellationToken cancellationToken)
    {
        if (!IsToggleLiveViewAllowed)
            return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _viewCancellation.Token);
        try
        {
            if (Inspection.IsLiveView)
            {
                await StopCameraLiveAsync();
                return;
            }

            CameraError = null;
            await _cameraStop;
            cancellation.Token.ThrowIfCancellationRequested();
            FiducialImage = null;
            DetectedFiducial = null;
            await Inspection.StartLiveViewAsync(cancellation.Token, LiveLightLevel);
            if (!State.ManualMode || !IsInspectionSelected)
                await StopCameraLiveAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Camera live view operation failed.");
            CameraError = UiText.Get(exception);
        }
    }

    public bool IsToggleLiveViewAllowed
    {
        get
        {
            return !IsInspectionTestRunning && (Inspection.IsLiveView
                || IsInspectionSelected && State.ManualMode
                    && !TeachCurrentPositionCommand.IsRunning && !AddBoltPointCommand.IsRunning);
        }
    }

    private async Task<List<RecipeImageItem>> WithReferencePhotoAsync(HeatSinkSlot pcb, InspectionReferencePoint target,
        BitmapSource image, CancellationToken cancellationToken)
    {
        await _recipeImageUpdate;
        cancellationToken.ThrowIfCancellationRequested();
        if (CarrierImages.Count != Recipes.Current.CarrierImages.Count)
            throw new InvalidOperationException(UiText.Get("Wait for the saved teaching images to load before capturing."));
        var images = CarrierImages.ToList();
        var index = images.FindIndex(item => item.Metadata.HeatSink == pcb && item.Metadata.ReferencePoint == target);
        if (index >= 0)
            images[index] = new(images[index].Metadata, image);
        else
            images.Add(new(new CarrierImageTile
            {
                HeatSink = pcb, ReferencePoint = target, Number = images.Count == 0 ? 1 : images.Max(item => item.Metadata.Number) + 1,
            }, image));
        return images;
    }

    private async Task<bool> CaptureTeachingImageAsync(bool recordPosition, CancellationToken cancellationToken)
    {
        var point = SelectedPoint;
        var bolt = point?.Position.Bolt;
        var barcode = SelectedBarcode is not null;
        if (bolt is null && !barcode)
            return false;
        var pcb = SelectedPcb;
        var lightLevel = LiveLightLevel;
        var commandGroup = ActiveMotionGroup;
        var viewToken = _viewCancellation.Token;
        var activeToken = cancellationToken;
        var saved = false;
        _logger.LogInformation(
            "Teaching capture requested: recipe={Recipe}, PCB={Pcb}, point={Point}, recordPosition={RecordPosition}, live={Live}.",
            RecipeEditor.Name, pcb, point!.Name, recordPosition, Inspection.IsLiveView);
        try
        {
            CameraError = null;
            var work = InspectionWork;
            using var operation = Machine.BeginManualOperation(
                () => Machine.IsManualMotionReady(commandGroup) && (!recordPosition || work == InspectionWork),
                cancellationToken,
                viewToken);
            if (operation is null)
            {
                CameraError = UiText.Get("Recording was not started because another operation is active. Try again after it finishes.");
                return false;
            }
            activeToken = operation.Token;
            if (State.IsRunningFor(includeOperations: false))
            {
                CameraError = UiText.Get("Recording was not started because the machine is busy. Wait for motion to stop, then record again.");
                return false;
            }
            operation.Token.ThrowIfCancellationRequested();
            await _recipeImageUpdate;
            operation.Token.ThrowIfCancellationRequested();
            if (CarrierImages.Count != Recipes.Current.CarrierImages.Count)
            {
                CameraError = UiText.Get("Wait for the saved teaching images to load before capturing.");
                return false;
            }
            if (point.Inspection!.ImageCount > 1)
            {
                CameraError = UiText.Get("Multiple reference images are linked to this point. Resolve the duplicate before capturing.");
                return false;
            }
            await _cameraStop;
            operation.Token.ThrowIfCancellationRequested();
            var captured = await Inspection.CaptureCarrierImageAsync(operation.Token, lightLevel);
            var reference = recordPosition
                ? await MeasureRecipePositionAsync(pcb, captured.Center, operation.Token) : captured.Center;
            _logger.LogInformation("Teaching image captured: PCB={Pcb}, point={Point}, X={X}, Y={Y}.",
                pcb, point.Name, captured.Center.X, captured.Center.Y);
            var image = await Task.Run(() => InspectionPreviewViewModel.CreateBitmap(captured.Frame), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            var images = CarrierImages.ToList();
            var index = images.FindIndex(tile =>
                tile.Metadata.IsForTarget(point.Inspection.HeatSink, point.Inspection.Bolt?.Id));
            var previous = index >= 0 ? images[index].Metadata : null;
            if (barcode && !recordPosition && previous?.Center is null)
            {
                CameraError = UiText.Get("No reference image");
                return false;
            }
            var metadata = new CarrierImageTile
            {
                Number = previous?.Number ?? (images.Count == 0 ? 1 : images.Max(tile => tile.Metadata.Number) + 1),
                Center = barcode ? (recordPosition ? reference : previous?.Center) : null,
                HeatSink = pcb,
                BoltId = bolt?.Id,
                IsBarcode = barcode,
                Region = barcode ? point.Inspection.GetDataMatrixRegion(image) : null,
            };
            var replacement = new RecipeImageItem(metadata, image);
            if (index >= 0)
                images[index] = replacement;
            else
                images.Add(replacement);

            var dataMatrix = barcode ? Recipes.Current.BoltInspection.GetDataMatrix(pcb) : null;
            var previousLight = dataMatrix is not null ? dataMatrix.LightLevel : bolt!.LightLevel;
            if (dataMatrix is not null)
                dataMatrix.LightLevel = lightLevel;
            else
                bolt!.LightLevel = lightLevel;
            if (recordPosition && bolt is not null)
            {
                bolt.X = reference.X;
                bolt.Y = reference.Y;
            }
            if (await RecipeEditor.SaveAsync(images, operation.Token))
            {
                saved = true;
                CarrierImages = images;
                RefreshPointPositions();
                var position = Recipes.Current.GetInspectionPosition(metadata);
                _logger.LogInformation(
                    "Teaching image saved: recipe={Recipe}, PCB={Pcb}, point={Point}, X={X}, Y={Y}, image={Image}, database={Database}.",
                    RecipeEditor.ActiveName, pcb, point.Name, position.X, position.Y,
                    metadata.Number, _store.DatabaseFile);
            }
            else
            {
                if (dataMatrix is not null)
                    dataMatrix.LightLevel = previousLight;
                else
                    bolt!.LightLevel = previousLight;
                CameraError = RecipeEditor.Error ?? UiText.Get("Cancelled");
                _logger.LogInformation("Teaching image was not saved: PCB={Pcb}, point={Point}, reason={Reason}.",
                    pcb, point.Name, CameraError);
            }
        }
        catch (OperationCanceledException) when (activeToken.IsCancellationRequested
            || viewToken.IsCancellationRequested
            || Operations.IsShuttingDown)
        {
            _logger.LogInformation("Teaching capture cancelled before saving: PCB={Pcb}, point={Point}.", pcb, point.Name);
        }
        catch (Exception exception) when (MachineController.IsDeviceFailure(exception))
        {
            CameraError = exception.GetBaseException().Message;
            _logger.LogError(exception, "Teaching capture failed: PCB={Pcb}, point={Point}.", pcb, point.Name);
            Machine.ReportManualFailure(Machine.GetMotionAlarm(commandGroup), exception);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Teaching capture failed: PCB={Pcb}, point={Point}.", pcb, point.Name);
            if (!activeToken.IsCancellationRequested)
                CameraError = UiText.Get(exception);
        }
        return saved;
    }

    private bool IsRecordImagePositionAllowed
    {
        get
        {
            if (SelectedPoint?.Inspection is not { } point || point.ImageCount > 1)
                return false;
            if (point.IsDataMatrix && point.Position is null)
                return IsAddBoltPointAllowed;
            return point.Position is not null && IsInspectionCaptureAllowed && RecipeEditor.IsSaveAllowed;
        }
    }

    private void ShowRecipeImages()
    {
        _recipeImageCancellation.Cancel();
        _recipeImageCancellation.Dispose();
        _recipeImageCancellation = new();
        CarrierImages = [];
        _recipeImageUpdate = LoadRecipeImagesAsync(_recipeImageUpdate, _recipeImageCancellation.Token);
    }

    private async Task LoadRecipeImagesAsync(Task previous, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            await previous;
            _logger.LogInformation("Teaching images: previous load drained, elapsed={ElapsedMs:F1} ms.",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (cancellationToken.IsCancellationRequested || !PositionUpdatesActive || !IsInspectionSelected)
                return;
            var loadStarted = Stopwatch.GetTimestamp();
            var images = await _images.LoadRecipeAsync(Recipes.Current, cancellationToken);
            _logger.LogInformation("Teaching images: read/decode finished, count={Count}, elapsed={ElapsedMs:F1} ms.",
                images.Length, Stopwatch.GetElapsedTime(loadStarted).TotalMilliseconds);
            if (cancellationToken.IsCancellationRequested)
                return;
            // Point edits may finish while image decoding or its UI continuation is pending.
            var publishStarted = Stopwatch.GetTimestamp();
            CarrierImages = images.Where(image => Recipes.Current.CarrierImages.Contains(image.Metadata)).ToArray();
            _logger.LogInformation("Teaching images: UI collection updated, elapsed={ElapsedMs:F1} ms, total={TotalMs:F1} ms.",
                Stopwatch.GetElapsedTime(publishStarted).TotalMilliseconds, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Teaching images: cancelled, elapsed={ElapsedMs:F1} ms.",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Teaching recipe image load failed.");
            if (!cancellationToken.IsCancellationRequested)
                CameraError ??= UiText.Get(exception);
        }
    }

    private Task StopCameraLiveAsync()
    {
        ToggleLiveViewCommand.Cancel();
        lock (_liveImageGate)
        {
            if (!_cameraStop.IsCompleted)
                return _cameraStop;
            LiveImage = null;
            _pendingLiveFrame = null;
            _cameraStop = Inspection.StopLiveViewAsync();
            return _cameraStop;
        }
    }

    private async Task RequestCameraStopAsync()
    {
        try
        {
            await StopCameraLiveAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Camera live view stop failed.");
        }
    }

    private void OnLiveViewChanged()
    {
        if (!PositionUpdatesActive)
            return;
        OnPropertyChanged(nameof(Inspection));
        OnPropertyChanged(nameof(CameraError));
        if (!Inspection.IsLiveView)
        {
            lock (_liveImageGate)
            {
                LiveImage = null;
                _pendingLiveFrame = null;
            }
        }

        RefreshCameraCommands();
        OnPropertyChanged(nameof(CameraImage));
    }

    private void RefreshCameraCommands()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(RefreshCameraCommands);
            return;
        }
        ToggleLiveViewCommand.NotifyCanExecuteChanged();
        InspectDataMatrixCommand.NotifyCanExecuteChanged();
        ApplyLightCommand.NotifyCanExecuteChanged();
    }

    private void UpdateLiveImage(ImageFrame frame)
    {
        if (!Inspection.IsLiveView)
        {
            return;
        }

        lock (_liveImageGate)
        {
            _pendingLiveFrame = frame;
            if (_liveImageUpdateQueued)
            {
                return;
            }

            _liveImageUpdateQueued = true;
            _liveImageUpdate = Task.Run(UpdateLiveImagesAsync);
        }
    }

    private async Task UpdateLiveImagesAsync()
    {
        try
        {
            while (true)
            {
                ImageFrame frame;
                lock (_liveImageGate)
                {
                    if (_pendingLiveFrame is null)
                    {
                        _liveImageUpdateQueued = false;
                        return;
                    }

                    frame = _pendingLiveFrame;
                    _pendingLiveFrame = null;
                }

                var image = InspectionPreviewViewModel.CreateBitmap(frame);
                // Frozen frames can cross threads; WPF marshals the scalar binding.
                lock (_liveImageGate)
                {
                    if (Inspection.IsLiveView && IsInspectionSelected)
                        LiveImage = image;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Camera preview conversion failed.");
            await RequestCameraStopAsync();
            CameraError = UiText.Get(exception);
            lock (_liveImageGate)
            {
                _pendingLiveFrame = null;
                _liveImageUpdateQueued = false;
            }
        }
    }
}
