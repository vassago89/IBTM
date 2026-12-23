using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IBTM.BackupPlate;
using IBTM.BoltFastening;
using IBTM.Conveyor;
using IBTM.Core;
using IBTM.Device;
using IBTM.Inspection;
using IBTM.NgConveyor;
using IBTM.PcbPlacement;
using IBTM.PcbSupply;
using IBTM.Storage;
using Microsoft.Extensions.Logging;

namespace IBTM.UI;

public sealed record DoorSensorDisplay(string Name, IoInputStatus Input);

public sealed record StartBlockNotice(string Text, StartArea? Area = null, Guid? BoltId = null);

public sealed record InspectionBoltRow(
    string Name, TorqueDisplay Torque, string? FasteningVerdict, double Height, string HeightVerdict);

public sealed partial class InspectionPcbPanel : ObservableObject
{
    public InspectionPcbPanel(HeatSinkSlot heatSink)
    {
        HeatSink = heatSink;
        Status = UiText.Get("Waiting for inspection");
        Bolts = [];
    }

    public HeatSinkSlot HeatSink { get; }

    [ObservableProperty]
    public partial string Status { get; set; }

    [ObservableProperty]
    public partial string? Barcode { get; set; }

    [ObservableProperty]
    public partial AssemblyResult BarcodeResult { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<InspectionBoltRow> Bolts { get; set; }

    public void Clear(bool present)
    {
        Bolts = [];
        Barcode = null;
        BarcodeResult = AssemblyResult.Pending;
        Status = UiText.Get(present ? "Waiting for inspection" : "No PCB");
    }
}

public sealed record PlacementResumeRow(
    HeatSinkSlot HeatSink, bool IsCompleted, IAsyncRelayCommand<PlacementResumeRow> CompleteCommand);

public sealed record FasteningResumeRow(
    Guid BoltId, string Label, HeatSinkSlot HeatSink, FasteningHead Head, BoltResult? Result)
{
    public int Order { get; init; }
    public Point? MarkerPosition { get; init; }
    public IoInputStatus? HeatSinkPresence { get; init; }

    public string Status => Result is null ? "Not recorded"
        : Result.Source == BoltResultSource.Interrupted ? "Fastening interrupted"
        : !Result.IsComplete ? "Final tightening pending"
        : Result.Source == BoltResultSource.DryRun ? "Dry run · NG"
        : Result.Stage == BoltFasteningStage.Preliminary ? "Pre-tightening NG"
        : Result.IsNg ? "NG" : "OK";
}

public partial class OperationViewModel : ObservableObject
{
    private readonly MachineOptions _options;
    private readonly BoltFasteningSettings _fasteningSettings;
    private readonly MachineDiagramMapper _map;
    private (Matrix? Pickup, Matrix? Shooting, Matrix? Camera, Matrix? Gripper) _toolMaps;
    private volatile bool _active;
    private readonly MachineStore _store;
    private readonly DiagnosticWindowManager _windows;
    private readonly PcbHistorySettings _historySettings;
    private readonly ILogger<OperationViewModel> _log;
    private string _pcbHistoryDirectory;
    private int _pcbHistoryLimit;
    private bool _pcbHistoryLoaded;
    private BackupPlateStation.Job? _reviewedFasteningJob;
    private BackupPlateStation.Job? _reviewedPlacementJob;

    public OperationViewModel(
        MachineState state,
        IoSignals signals,
        MachineController machine,
        UnitSettings units,
        MachineOptions options,
        BoltFasteningSettings fasteningSettings,
        RecipeManager recipes,
        MachineDiagramMapper map,
        MainConveyor conveyor,
        NgCarrierConveyor ngConveyor,
        PcbSupplier supply,
        PcbPlacer placement,
        BoltFasteningStation fastening,
        InspectionStation inspectionStation,
        MachineStore store,
        PcbHistorySettings historySettings,
        PcbResultsViewModel pcbDetails,
        DiagnosticWindowManager windows,
        ILogger<OperationViewModel> log)
    {
        ClearCountsCommand = new AsyncRelayCommand(ClearCountsAsync);
        StartCommand = new AsyncRelayCommand(StartAsync);
        ConfirmStartCommand = new AsyncRelayCommand(ConfirmStartAsync);
        CheckStartCommand = new AsyncRelayCommand(CheckStartAsync);
        SelectStartAreaCommand = new RelayCommand<StartArea>(SelectStartArea);
        ChangeCarrierWorkCommand = new AsyncRelayCommand<CarrierWorkAction>(ChangeCarrierWorkAsync);
        CompletePlacementCommand = new AsyncRelayCommand<PlacementResumeRow>(CompletePlacementAsync);
        ChangeBoltWorkCommand = new AsyncRelayCommand<BoltWorkAction>(ChangeBoltWorkAsync, IsBoltWorkChangeAllowed);
        PrepareStartAreaCommand = new AsyncRelayCommand<StartPreparationAction>(PrepareStartAreaAsync);
        MoveAllToStandbyCommand = new AsyncRelayCommand(MoveAllToStandbyAsync);
        StopCommand = new AsyncRelayCommand(StopAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        ResetCommand = new AsyncRelayCommand(ResetAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        HomeCommand = new AsyncRelayCommand(machine.HomeAsync);
        LoadOlderPcbsCommand = new AsyncRelayCommand(LoadOlderPcbsAsync);
        PcbRecords = new();
        FasteningResumeBolts = [];
        PlacementResumeTargets = [];
        _pcbHistoryLimit = MachineStore.PcbHistoryPageSize;
        _store = store;
        _windows = windows;
        _historySettings = historySettings;
        _pcbHistoryDirectory = historySettings.Directory;
        _log = log;
        IsResetAllowed = true;
        PcbDetails = pcbDetails;
        HasOlderPcbs = true;

        State = state;
        Signals = signals;
        TeachingOutputRow[] placementOutputs = [
            new(signals.Outputs[OutputIo.PcbPlacementHandlerDown], machine),
            new(signals.Outputs[OutputIo.PcbPlacementIpmDown], machine),
            new(signals.Outputs[OutputIo.PcbPlacementIpmSupport], machine),
            new(signals.Outputs[OutputIo.PcbPlacementVacuumEjector], machine),
        ];
        TeachingOutputRow[] pickupOutputs = [
            new(signals.Outputs[OutputIo.PickupHeadDown], machine),
            new(signals.Outputs[OutputIo.PickupTableDown], machine),
            new(signals.Outputs[OutputIo.PickupHeadVacuumPump], machine),
        ];
        TeachingOutputRow[] shootingOutputs = [
            new(signals.Outputs[OutputIo.ShootingHeadDown], machine),
            new(signals.Outputs[OutputIo.ShootingHeadVacuumPump], machine),
            new(signals.Outputs[OutputIo.ShootBolt], machine),
        ];
        StartOutputGroups = new Dictionary<StartArea, TeachingOutputRow[]>
        {
            [StartArea.Supply] = [
                new(signals.Outputs[OutputIo.PcbSupplyGripperClosed], machine),
                new(signals.Outputs[OutputIo.PcbSupplyIpmFixerForward], machine),
                new(signals.Outputs[OutputIo.PcbSupplyRotate], machine),
            ],
            [StartArea.Placement] = placementOutputs,
            [StartArea.PickupHead] = pickupOutputs,
            [StartArea.ShootingHead] = shootingOutputs,
            [StartArea.Station1] = [
                new(signals.Outputs[OutputIo.PcbPlacementBackupPlateUp], machine),
                new(signals.Outputs[OutputIo.PcbPlacementStopperUp], machine),
                .. placementOutputs,
            ],
            [StartArea.Station2] = [
                new(signals.Outputs[OutputIo.BoltFasteningStopperUp], machine),
                .. pickupOutputs, .. shootingOutputs,
            ],
            [StartArea.Station3] = [
                new(signals.Outputs[OutputIo.InspectionBackupPlateUp], machine),
                new(signals.Outputs[OutputIo.InspectionStopperUp], machine),
                new(signals.Outputs[OutputIo.InspectionProbeDown], machine),
                new(signals.Outputs[OutputIo.NgCarrierPickupDown], machine),
                new(signals.Outputs[OutputIo.NgCarrierGripperClose], machine),
                new(signals.Outputs[OutputIo.NgShuttleDown], machine),
            ],
        };
        DoorSensors = [
            new(UiText.Get("DOOR 1"), signals.Inputs[InputIo.Door1Open]),
            new(UiText.Get("DOOR 2"), signals.Inputs[InputIo.Door2Open]),
            new(UiText.Get("DOOR 3"), signals.Inputs[InputIo.Door3Open]),
            new(UiText.Get("DOOR 4"), signals.Inputs[InputIo.Door4Open]),
            new(UiText.Get("DOOR 5"), signals.Inputs[InputIo.Door5Open]),
            new(UiText.Get("DOOR 6"), signals.Inputs[InputIo.Door6Open]),
        ];
        Machine = machine;
        Inspection = inspectionStation;
        Units = units;
        _options = options;
        _fasteningSettings = fasteningSettings;
        Recipes = recipes;
        _map = map;
        NgConveyor = ngConveyor;
        Conveyor = conveyor;
        Supply = supply;
        Placement = placement;
        Fastening = fastening;
        InspectionPanels = [new(HeatSinkSlot.HeatSink1), new(HeatSinkSlot.HeatSink2)];
        placement.Station.AssemblyCreated += OnAssemblyCreated;
        fastening.Station.AssemblyCreated += OnAssemblyCreated;
        inspectionStation.Station.AssemblyCreated += OnAssemblyCreated;
        foreach (var assembly in placement.Station.Assemblies.Concat(fastening.Station.Assemblies)
            .Concat(inspectionStation.Station.Assemblies))
            OnAssemblyCreated(assembly);
        machine.PcbHistory.Saved += OnPcbSaved;
        machine.PcbHistory.ImageSaved += OnPcbImageSaved;

        supply.Motion.PropertyChanged += OnPcbSupplyMotionChanged;
        foreach (var axis in supply.Motion.Axes.Values)
            axis.PropertyChanged += OnPcbSupplyMotionChanged;
        // Supply/Placement also publish their handoff phase changes through Changed.
        supply.Changed += OnPcbSupplyChanged;
        placement.Motion.PropertyChanged += OnPcbPlacementMotionChanged;
        foreach (var axis in placement.Motion.Axes.Values)
            axis.PropertyChanged += OnPcbPlacementMotionChanged;
        placement.Changed += OnPcbPlacementChanged;
        fastening.Motion.PropertyChanged += OnBoltFasteningMotionChanged;
        foreach (var axis in fastening.Motion.Axes.Values)
            axis.PropertyChanged += OnBoltFasteningMotionChanged;
        fastening.Changed += OnBoltFasteningChanged;
        fastening.StepChanged += OnBoltFasteningChanged;
        inspectionStation.Motion.PropertyChanged += OnInspectionGantryMotionChanged;
        signals.Inputs[InputIo.NgCarrierDetected].PropertyChanged += OnInspectionGantryMotionChanged;
        foreach (var axis in inspectionStation.Motion.Axes.Values)
            axis.PropertyChanged += OnInspectionGantryMotionChanged;
        conveyor.Changed += OnMainConveyorChanged;
        conveyor.StepChanged += OnMainConveyorChanged;
        inspectionStation.StepChanged += OnInspectionStepChanged;
        ngConveyor.Changed += OnNgConveyorChanged;
        ngConveyor.StepChanged += OnNgConveyorChanged;
        inspectionStation.Changed += OnInspectionChanged;
        state.PropertyChanged += OnMachineStateChanged;
        machine.PropertyChanged += OnMachinePropertyChanged;
        recipes.Changed += OnRecipeChanged;
        signals.Outputs[OutputIo.MainConveyorRun].PropertyChanged += OnConveyorOutputChanged;
        signals.Outputs[OutputIo.NgConveyorRun].PropertyChanged += OnConveyorOutputChanged;
        signals.Outputs[OutputIo.PcbPlacementIpmDown].PropertyChanged += OnPlacementStartOutputChanged;
        signals.Outputs[OutputIo.PcbPlacementVacuumEjector].PropertyChanged += OnPlacementStartOutputChanged;
        signals.Outputs[OutputIo.PcbSupplyIpmFixerForward].PropertyChanged += OnPlacementStartOutputChanged;
        SelectedStartArea = StartArea.Station1;
    }

    public MachineController Machine { get; }

    public RecipeManager Recipes { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartStation), nameof(StartMotion), nameof(StartMaterialState), nameof(StartOutputs))]
    public partial StartArea SelectedStartArea { get; private set; }

    internal IReadOnlyDictionary<StartArea, TeachingOutputRow[]> StartOutputGroups { get; }

    public IReadOnlyList<TeachingOutputRow> StartOutputs => StartOutputGroups[SelectedStartArea];

    [ObservableProperty]
    public partial string? StartActionMessage { get; private set; }

    public BackupPlateStation? StartStation => SelectedStartArea switch
    {
        StartArea.Station1 => Placement.Station,
        StartArea.Station2 => Fastening.Station,
        StartArea.Station3 => Inspection.Station,
        _ => null,
    };

    public MotionStatus StartMotion => SelectedStartArea switch
    {
        StartArea.Supply => Supply.Motion,
        StartArea.Placement or StartArea.Station1 => Placement.Motion,
        StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2 => Fastening.Motion,
        _ => Inspection.Motion,
    };

    public StartCheckState StartMaterialState => Machine.GetStartCheck(SelectedStartArea);

    public IReadOnlyList<InspectionPcbPanel> InspectionPanels { get; }

    public MachineState State { get; }

    public IoSignals Signals { get; }

    public IReadOnlyList<DoorSensorDisplay> DoorSensors { get; }

    public UnitSettings Units { get; }

    private MainConveyor Conveyor { get; }

    public NgCarrierConveyor NgConveyor { get; }

    public InspectionStation Inspection { get; }

    public PcbSupplier Supply { get; }

    public PcbPlacer Placement { get; }

    public BoltFasteningStation Fastening { get; }

    [ObservableProperty]
    public partial BoltFasteningStage? LastPickupStage { get; private set; }

    [ObservableProperty]
    public partial AssemblyResult? LastPickupResult { get; private set; }

    [ObservableProperty]
    public partial AssemblyResult? LastShootingResult { get; private set; }

    public Point? PcbSupplyMapPosition => _map.GetSupplyPosition(Supply.Motion.Position);

    public Point? PcbPlacementMapPosition => _map.GetPlacementPosition(Placement.Motion.Position);

    public Point? PickupHeadMapPosition => ToolPosition(Fastening.Motion, _toolMaps.Pickup);
    public Point? ShootingHeadMapPosition => ToolPosition(Fastening.Motion, _toolMaps.Shooting);

    public InspectionToolPositions InspectionTools
    {
        get
        {
            if (!Inspection.Motion.XyHomed)
                return default;
            return _map.GetInspectionPositions(Inspection.Motion.Position, _toolMaps.Camera, _toolMaps.Gripper,
                Signals.Inputs[InputIo.NgCarrierDetected].IsOn);
        }
    }

    private static Point? ToolPosition(MotionStatus motion, Matrix? map)
    {
        if (map is null || !motion.XyHomed || motion.Position is not { X: { } x, Y: { } y })
            return null;
        var point = map.Value.Transform(new Point(x, y));
        return double.IsFinite(point.X) && double.IsFinite(point.Y) ? point : null;
    }

    public bool PcbPlacementHeatSink1Completed
    {
        get
        {
            return Units.PcbPlacement
                && Placement.Station.CarrierPresent
                && Placement.Station.IsHeatSinkPresent(HeatSinkSlot.HeatSink1)
                && Placement.Station.Assemblies.Any(assembly => assembly.HeatSink == HeatSinkSlot.HeatSink1
                    && assembly.IsPlacementCompleted);
        }
    }

    public bool PcbPlacementHeatSink2Completed
    {
        get
        {
            return Units.PcbPlacement
                && Placement.Station.CarrierPresent
                && Placement.Station.IsHeatSinkPresent(HeatSinkSlot.HeatSink2)
                && Placement.Station.Assemblies.Any(assembly => assembly.HeatSink == HeatSinkSlot.HeatSink2
                    && assembly.IsPlacementCompleted);
        }
    }

    public BoltPoint? BoltFasteningActiveBolt
    {
        get
        {
            return Fastening.IsRunning && FasteningState is not null
                ? Fastening.ActiveBolt : null;
        }
    }

    public BoltPoint? InspectionActiveBolt => InspectionStateVisible ? Inspection.ActiveBolt : null;

    public HeatSinkSlot? InspectionActivePcb => InspectionStateVisible ? Inspection.ActivePcb : null;

    public string? InspectionActiveBarcode => InspectionActivePcb is { } pcb ? InspectionBarcode(pcb) : null;

    public string? InspectionPcb1Barcode => InspectionBarcode(HeatSinkSlot.HeatSink1);

    public string? InspectionPcb2Barcode => InspectionBarcode(HeatSinkSlot.HeatSink2);

    public int? BoltFasteningActiveOrdinal
    {
        get
        {
            return BoltFasteningActiveBolt is { } bolt
                ? Recipes.Current.Pcb.GetBoltOrdinal(bolt.Id) : null;
        }
    }

    public int? InspectionActiveOrdinal
    {
        get
        {
            return InspectionActiveBolt is { } bolt
                ? Recipes.Current.Pcb.GetBoltOrdinal(bolt.Id) : null;
        }
    }

    public AssemblyResult BoltFasteningHeatSink1Result => GetAssemblyResult(Fastening.Station, HeatSinkSlot.HeatSink1, inspection: false);

    public AssemblyResult BoltFasteningHeatSink2Result => GetAssemblyResult(Fastening.Station, HeatSinkSlot.HeatSink2, inspection: false);

    public AssemblyResult InspectionHeatSink1Result => GetAssemblyResult(Inspection.Station, HeatSinkSlot.HeatSink1, inspection: true);

    public AssemblyResult InspectionHeatSink2Result => GetAssemblyResult(Inspection.Station, HeatSinkSlot.HeatSink2, inspection: true);

    public string ModeText => State.Available ? (State.AutoMode ? UiText.Get("AUTO") : UiText.Get("MANUAL")) : UiText.Get("UNKNOWN");

    public bool HasAlarm => Alarm is not MachineAlarm.None;

    public Enum Alarm
    {
        get
        {
            if (State.Alarm != MachineAlarm.None)
                return State.Alarm;
            if (State.ReadError is not null)
                return MachineDisplayState.Unavailable;
            if (State.PendingStop is { } pending)
                return pending.Alarm;
            return State.Available && State.FeedbackReadiness.Faulted
                ? MachineAlarm.MotionUnavailable
                : MachineAlarm.None;
        }
    }

    public string? AlarmDetail => State.AlarmDetail ?? State.ReadError?.ToString() ?? State.PendingStop?.Error.ToString();

    public string? AlarmMessage => State.AlarmMessage
        ?? (State.ReadError is { } readError ? UiText.Get(readError) : null)
        ?? (State.PendingStop is { } pendingStop ? UiText.Get(pendingStop.Error) : null);

    public string? AlarmAction
    {
        get
        {
            if (State.Alarm == MachineAlarm.None && State.PendingStop is not null && State.ReadError is null)
                return UiText.Get("Finishing current work. Wait for the machine to stop.");
            switch (Alarm)
            {
                case MachineAlarm.EmergencyStop:
                    return UiText.Get("When safe, release the emergency stop and press RESET.");
                case MachineAlarm.DoorOpen:
                    return UiText.Get("Close doors, then press RESET");
                case MachineAlarm.AirPressureLow:
                    return UiText.Get("Restore air pressure, then press RESET");
                case MachineAlarm.IoCommunication:
                case MachineDisplayState.Unavailable:
                    return UiText.Get("Restore I/O communication, then press RESET.");
                case MachineAlarm.MotionUnavailable:
                    return UiText.Get("Check axis alarms in MOTION, then press RESET.");
                case MachineAlarm.HomeFailed:
                    return UiText.Get("Correct the fault, then retry homing.");
                case MachineAlarm.PickupBoltFeeder:
                case MachineAlarm.ShootingBoltFeeder:
                    return UiText.Get("Stop motion before servicing the feeder, then press RESET.");
                case MachineAlarm.PcbSupply:
                case MachineAlarm.PcbPlacement:
                case MachineAlarm.BoltFastening:
                case MachineAlarm.Inspection:
                case MachineAlarm.NgCarrierTransfer:
                case MachineAlarm.NgShuttle:
                case MachineAlarm.MainConveyor:
                case MachineAlarm.NgConveyor:
                    return UiText.Get("Correct the fault, then press RESET.");
                case MachineAlarm.StopFailed:
                    return UiText.Get("Press the emergency stop and confirm all motion has stopped.");
                default:
                    return null;
            }
        }
    }

    public bool SafetyBypass
    {
        get
        {
            return !_options.UseEmergencyStop
                || !_options.UseDoorInterlock
                || !_options.UseAirPressureInterlock;
        }
    }

    private string? InspectionBarcode(HeatSinkSlot pcb)
    {
        if (!Inspection.Station.CarrierPresent || !Inspection.Station.IsHeatSinkPresent(pcb))
            return null;
        var assembly = Inspection.Station.Assemblies.FirstOrDefault(assembly => assembly.HeatSink == pcb);
        return assembly is null ? null : BarcodeText(assembly);
    }

    private static string? BarcodeText(HeatSinkAssembly assembly)
    {
        return assembly.PcbBarcodeResult == AssemblyResult.Ng
            ? UiText.Get(assembly.IsDataMatrixNgExcluded ? "Not read" : "NG · Not Read") : assembly.PcbBarcode;
    }

    public void Activate()
    {
        _active = true;
        var directoryChanged = _pcbHistoryDirectory != _historySettings.Directory;
        if (directoryChanged)
        {
            _pcbHistoryDirectory = _historySettings.Directory;
            PcbRecords.Clear();
            PcbDetails.Record = null;
            PcbHistoryError = null;
            HasOlderPcbs = true;
            _pcbHistoryLimit = MachineStore.PcbHistoryPageSize;
            _pcbHistoryLoaded = false;
        }
        if (!_pcbHistoryLoaded && (directoryChanged || LoadOlderPcbsCommand.CanExecute(null)))
            LoadOlderPcbsCommand.Execute(null);
        OnMachineStateChanged(this, new(null));
        RefreshMapPositions();
        OnPropertyChanged(nameof(Units));
        OnPropertyChanged(nameof(SafetyBypass));
    }

    public void Deactivate()
    {
        _active = false;
    }

    public Task ShutdownAsync()
    {
        IsResetAllowed = false;
        Deactivate();
        Machine.PcbHistory.Saved -= OnPcbSaved;
        Machine.PcbHistory.ImageSaved -= OnPcbImageSaved;
        Placement.Station.AssemblyCreated -= OnAssemblyCreated;
        Fastening.Station.AssemblyCreated -= OnAssemblyCreated;
        Inspection.Station.AssemblyCreated -= OnAssemblyCreated;
        Inspection.StepChanged -= OnInspectionStepChanged;
        foreach (var assembly in Placement.Station.Assemblies.Concat(Fastening.Station.Assemblies)
            .Concat(Inspection.Station.Assemblies))
            assembly.ResultsChanged -= OnAssemblyResultsChanged;
        return CommandShutdown.WaitAsync(
            CommandShutdown.CancelAndWaitAsync(
                [StopCommand, ResetCommand, StartCommand, ConfirmStartCommand, CheckStartCommand,
                    ChangeCarrierWorkCommand, CompletePlacementCommand, ChangeBoltWorkCommand,
                    PrepareStartAreaCommand, MoveAllToStandbyCommand,
                    HomeCommand, LoadOlderPcbsCommand, ClearCountsCommand,
                    .. StartOutputGroups.Values.SelectMany(rows => rows).Distinct().Select(row => row.ToggleOutputCommand)]),
            PcbDetails.ShutdownAsync());
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemainingFasteningCount))]
    public partial IReadOnlyList<FasteningResumeRow> FasteningResumeBolts { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangeBoltWorkCommand))]
    public partial FasteningResumeRow? SelectedFasteningResumeBolt { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<PlacementResumeRow> PlacementResumeTargets { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStartReviewAllowed), nameof(StartBlockMessages))]
    public partial bool IsPlacementResumeConfirmed { get; set; }

    public bool IsPlacementResumeAvailable => State.Available
        && _reviewedPlacementJob is { } job && Machine.IsPlacementResumeAllowed(job)
        && Enum.GetValues<HeatSinkSlot>().All(target => Placement.Station.IsHeatSinkPresent(target)
            == PlacementResumeTargets.Any(row => row.HeatSink == target))
        && PlacementResumeTargets.All(row => row.IsCompleted
            == Placement.Station.Assemblies.Any(assembly => assembly.HeatSink == row.HeatSink
                && assembly.IsPlacementCompleted));

    private void RefreshPlacementResume()
    {
        IsPlacementResumeConfirmed = false;
        var job = Placement.Station.CurrentJob;
        var targets = Enum.GetValues<HeatSinkSlot>()
            .Where(target => State.Available && Placement.Station.IsHeatSinkPresent(target))
            .Select(target => new PlacementResumeRow(target,
                Placement.Station.Assemblies.Any(assembly => assembly.HeatSink == target && assembly.IsPlacementCompleted),
                CompletePlacementCommand)).ToArray();
        if (job != _reviewedPlacementJob || !PlacementResumeTargets.SequenceEqual(targets))
        {
            _reviewedPlacementJob = job;
            PlacementResumeTargets = targets;
        }
        OnPropertyChanged(nameof(IsPlacementResumeAvailable));
        NotifyStartReviewChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStartReviewAllowed), nameof(StartBlockMessages))]
    public partial bool IsFasteningResumeConfirmed { get; set; }

    public int RemainingFasteningCount => FasteningResumeBolts.Count(row => row.Result is not { IsComplete: true });

    public bool IsFasteningResumeAvailable => State.Available
        && _reviewedFasteningJob is { } job && Machine.IsFasteningResumeAllowed(job)
        && Enum.GetValues<HeatSinkSlot>().All(pcb => Fastening.Station.IsHeatSinkPresent(pcb)
            == FasteningResumeBolts.Any(row => row.HeatSink == pcb));

    private void RefreshFasteningResume(Guid? advanceAfterBoltId = null)
    {
        // Every explicit check requires a new operator confirmation; sensor edges cannot grant it.
        IsFasteningResumeConfirmed = false;
        var job = Fastening.Station.CurrentJob;
        var selectedId = advanceAfterBoltId ?? SelectedFasteningResumeBolt?.BoltId;
        var bolts = Recipes.Current.Pcb.GetFasteningPoints(_fasteningSettings.FirstFasteningHead)
            .Where(bolt => State.Available && Fastening.Station.IsHeatSinkPresent(bolt.HeatSink)).ToArray();
        var markerPositions = new Dictionary<Guid, Point>();
        foreach (var pocket in bolts.GroupBy(bolt => bolt.HeatSink))
        {
            // Use one head's XY for the whole pocket so its offsets cancel.
            var pickup = new Dictionary<Guid, Point>();
            var shooting = new Dictionary<Guid, Point>();
            var inspection = new Dictionary<Guid, Point>();
            foreach (var bolt in pocket)
            {
                if (bolt.Head == FasteningHead.Pickup && bolt.IsFasteningPositionDefined)
                    pickup[bolt.Id] = new(bolt.FasteningX!.Value, bolt.FasteningY!.Value);
                else if (bolt.Head == FasteningHead.Shooting && bolt.IsFasteningPositionDefined)
                    shooting[bolt.Id] = new(bolt.FasteningX!.Value, bolt.FasteningY!.Value);
                if (bolt.InspectionPosition is { } camera)
                    inspection[bolt.Id] = new(camera.X, camera.Y);
            }
            var points = new[] { inspection, pickup, shooting }.MaxBy(group => group.Count)!;
            if (points.Count == 0)
                continue;
            var bounds = Rect.Empty;
            foreach (var point in points.Values)
                bounds.Union(point);
            const double inset = MachineDiagramLayout.CarrierContentInset;
            const double pocketWidth = (MachineDiagramLayout.CarrierWidth - 2 * inset - MachineDiagramLayout.HeatSinkGap) / 2;
            const double plotWidth = pocketWidth - MachineDiagramLayout.BoltMarkerSize;
            const double plotHeight = MachineDiagramLayout.CarrierHeight - 2 * inset - MachineDiagramLayout.BoltMarkerSize;
            var mmPerUnit = Math.Max(bounds.Width / plotWidth, bounds.Height / plotHeight);
            var scale = mmPerUnit > 0 ? 1 / mmPerUnit : 0;
            var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var left = inset + (pocket.Key == HeatSinkSlot.HeatSink2 ? pocketWidth + MachineDiagramLayout.HeatSinkGap : 0);
            foreach (var (id, point) in points)
                markerPositions[id] = new(
                    left + plotWidth / 2 + (point.X - center.X) * scale,
                    inset + plotHeight / 2 + (center.Y - point.Y) * scale);
        }
        var rows = new List<FasteningResumeRow>(bolts.Length);
        foreach (var bolt in bolts)
        {
            var assembly = Fastening.Station.Assemblies.FirstOrDefault(item => item.HeatSink == bolt.HeatSink);
            var result = assembly?.ShootingBoltResults.GetValueOrDefault(bolt.Id)
                ?? assembly?.PickupBoltResults.GetValueOrDefault(bolt.Id);
            rows.Add(new(bolt.Id, Recipes.Current.Pcb.GetBoltName(bolt.Id), bolt.HeatSink, bolt.Head, result)
            {
                Order = rows.Count + 1,
                MarkerPosition = markerPositions.TryGetValue(bolt.Id, out var position) ? position : null,
                HeatSinkPresence = Signals.Inputs.GetValueOrDefault(bolt.HeatSink == HeatSinkSlot.HeatSink1
                    ? InputIo.BoltFasteningHeatSink1Present : InputIo.BoltFasteningHeatSink2Present),
            });
        }
        if (job != _reviewedFasteningJob || !FasteningResumeBolts.SequenceEqual(rows))
        {
            SelectedFasteningResumeBolt = null;
            _reviewedFasteningJob = job;
            FasteningResumeBolts = rows;
        }
        var selected = FasteningResumeBolts.FirstOrDefault(row => row.BoltId == selectedId);
        if (advanceAfterBoltId.HasValue && selected is not null)
        {
            var heatSink = selected.HeatSink;
            var following = FasteningResumeBolts.Skip(selected.Order).Concat(FasteningResumeBolts.Take(selected.Order - 1));
            selected = following.FirstOrDefault(row => row.HeatSink == heatSink && row.Result is not { IsComplete: true })
                ?? FasteningResumeBolts.FirstOrDefault(row => row.HeatSink != heatSink && row.Result is not { IsComplete: true })
                ?? selected;
        }
        SelectedFasteningResumeBolt = selected
            ?? FasteningResumeBolts.FirstOrDefault(row => row.Result?.Source == BoltResultSource.Interrupted)
            ?? FasteningResumeBolts.FirstOrDefault(row => row.Result is not { IsComplete: true })
            ?? FasteningResumeBolts.FirstOrDefault();
        OnPropertyChanged(nameof(IsFasteningResumeAvailable));
        NotifyStartReviewChanged();
    }

    public IAsyncRelayCommand ClearCountsCommand { get; }

    [ObservableProperty]
    public partial string? CountResetError { get; private set; }

    private async Task ClearCountsAsync()
    {
        try
        {
            await Recipes.ClearProductionCountsAsync();
            CountResetError = null;
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "Production count reset failed.");
            CountResetError = UiText.Format($"Count reset failed: {UiText.Get(exception)}");
        }
    }

    public IAsyncRelayCommand StartCommand { get; }
    public IAsyncRelayCommand ConfirmStartCommand { get; }

    public IAsyncRelayCommand CheckStartCommand { get; }

    public IRelayCommand<StartArea> SelectStartAreaCommand { get; }
    public IAsyncRelayCommand<CarrierWorkAction> ChangeCarrierWorkCommand { get; }
    public IAsyncRelayCommand<PlacementResumeRow> CompletePlacementCommand { get; }
    public IAsyncRelayCommand<BoltWorkAction> ChangeBoltWorkCommand { get; }
    public IAsyncRelayCommand<StartPreparationAction> PrepareStartAreaCommand { get; }
    public IAsyncRelayCommand MoveAllToStandbyCommand { get; }

    private async Task MoveAllToStandbyAsync(CancellationToken cancellationToken)
    {
        StartActionMessage = null;
        try
        {
            var completed = await Machine.MoveToStandbyAsync(cancellationToken);
            if (!completed)
                StartActionMessage = UiText.Get("Preparation stopped. Check machine status.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StartActionMessage = UiText.Get("Preparation stopped. Check machine status.");
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "START standby failed.");
            StartActionMessage = UiText.Get(exception);
        }
        finally
        {
            RefreshUnconfirmedWork();
        }
    }

    private async Task PrepareStartAreaAsync(StartPreparationAction action, CancellationToken cancellationToken)
    {
        var area = SelectedStartArea;
        StartActionMessage = null;
        try
        {
            var completed = await Machine.PrepareStartAreaAsync(area, action, cancellationToken);
            if (!completed)
                StartActionMessage = UiText.Get("Preparation stopped. Check machine status.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StartActionMessage = UiText.Get("Preparation stopped. Check machine status.");
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "START preparation failed: {Area}, {Action}.", area, action);
            StartActionMessage = UiText.Get(exception);
        }
        finally
        {
            RefreshUnconfirmedWork(area);
            OnPropertyChanged(nameof(StartStation));
        }
    }

    private void RefreshUnconfirmedWork(StartArea? area = null)
    {
        if (!IsPlacementResumeConfirmed && area is null or StartArea.Placement or StartArea.Station1)
            RefreshPlacementResume();
        if (!IsFasteningResumeConfirmed && area is null or StartArea.PickupHead or StartArea.ShootingHead or StartArea.Station2)
            RefreshFasteningResume();
    }

    private void SelectStartArea(StartArea area)
    {
        SelectedStartArea = area;
        StartActionMessage = null;
        if (area == StartArea.Station1 && !IsPlacementResumeAvailable)
            RefreshPlacementResume();
        else if (area == StartArea.Station2 && !IsFasteningResumeAvailable)
            RefreshFasteningResume();
    }

    private async Task ChangeCarrierWorkAsync(CarrierWorkAction action, CancellationToken cancellationToken)
    {
        var area = SelectedStartArea;
        var job = StartStation?.CurrentJob;
        if (job is null)
            return;
        StartActionMessage = null;
        try
        {
            await Task.Run(() => Machine.ChangeCarrierWork(area, job, action, cancellationToken), cancellationToken);
            if (area == StartArea.Station1)
                RefreshPlacementResume();
            else if (area == StartArea.Station2)
                RefreshFasteningResume();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _log.LogError(exception, "Carrier work change failed: {Area}, {Action}.", area, action);
            StartActionMessage = UiText.Get(exception);
        }
        finally
        {
            OnPropertyChanged(nameof(StartStation));
        }
    }

    private async Task CompletePlacementAsync(PlacementResumeRow? row, CancellationToken cancellationToken)
    {
        if (row is null || !PlacementResumeTargets.Any(target => ReferenceEquals(target, row))
            || _reviewedPlacementJob is not { } job)
            return;
        StartActionMessage = null;
        try
        {
            await Task.Run(() => Machine.CompletePlacement(job, row.HeatSink, cancellationToken), cancellationToken);
            RefreshPlacementResume();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _log.LogError(exception, "Manual PCB placement completion failed: {HeatSink}.", row.HeatSink);
            StartActionMessage = UiText.Get(exception);
        }
    }

    private bool IsBoltWorkChangeAllowed(BoltWorkAction action)
    {
        if (SelectedFasteningResumeBolt is not { } row)
            return false;
        return action switch
        {
            BoltWorkAction.CompletePreliminary => MachineController.IsPreliminaryCompletionAllowed(row.Head, row.Result),
            BoltWorkAction.Complete => row.Result is not { Source: BoltResultSource.Manual, IsComplete: true },
            BoltWorkAction.Rework => row.Result is not null,
            _ => false,
        };
    }

    private async Task ChangeBoltWorkAsync(BoltWorkAction action, CancellationToken cancellationToken)
    {
        if (SelectedFasteningResumeBolt is not { } row || !FasteningResumeBolts.Any(bolt => ReferenceEquals(bolt, row))
            || _reviewedFasteningJob is not { } job)
            return;
        StartActionMessage = null;
        try
        {
            await Task.Run(() => Machine.ChangeBoltWork(job, row.BoltId, action, cancellationToken), cancellationToken);
            RefreshFasteningResume(action is BoltWorkAction.Complete or BoltWorkAction.CompletePreliminary ? row.BoltId : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _log.LogError(exception, "Manual bolt work change failed: {Bolt}, action={Action}.", row.BoltId, action);
            StartActionMessage = UiText.Get(exception);
        }
    }

    private BackupPlateStation.Job? ConfirmedPlacementJob =>
        IsPlacementResumeConfirmed && IsPlacementResumeAvailable ? _reviewedPlacementJob : null;

    private BackupPlateStation.Job? ConfirmedFasteningJob =>
        IsFasteningResumeConfirmed && IsFasteningResumeAvailable ? _reviewedFasteningJob : null;

    public bool IsStartReviewAllowed => Machine.IsStartAllowed
        && Machine.GetStartMaterialBlock(ConfirmedFasteningJob, ConfirmedPlacementJob) == StartBlockReason.None;

    public IReadOnlyList<StartBlockNotice> StartBlockMessages
    {
        get
        {
            var messages = new List<StartBlockNotice>();
            var reasons = Machine.GetStartBlocks(State.FeedbackReadiness).OrderBy(reason => reason switch
            {
                StartBlockReason.IoUnavailable => 0,
                StartBlockReason.EmergencyStop when !State.EmergencyStopReleased => 0,
                StartBlockReason.DoorOpen when !State.DoorClosed => 0,
                StartBlockReason.AirPressure when !State.AirPressureOk => 0,
                StartBlockReason.ServoOff when !State.ServoMainContactorOn => 1,
                _ => 2,
            });
            foreach (var reason in reasons)
            {
                if (reason == StartBlockReason.HomeRequired && Machine.HomeBlock == HomeBlockReason.PlacementHoldingPcb)
                {
                    messages.Add(new(UiText.Get("Placement: remove the PCB before homing"), StartArea.Placement));
                    continue;
                }
                var action = reason switch
                {
                    StartBlockReason.Alarm => AlarmAction ?? UiText.Get(reason),
                    StartBlockReason.IoUnavailable when State.Alarm == MachineAlarm.IoCommunication
                        => UiText.Get("Restore I/O communication, then press RESET."),
                    StartBlockReason.IoUnavailable => UiText.Get("Check I/O communication"),
                    StartBlockReason.EmergencyStop when State.Available && State.EmergencyStopReleased => UiText.Get("E-stop released. Press RESET."),
                    StartBlockReason.EmergencyStop when State.Alarm != MachineAlarm.EmergencyStop => UiText.Get("Release the emergency stop when safe"),
                    StartBlockReason.DoorOpen when State.Available && State.DoorClosed => UiText.Get("Doors closed. Press RESET."),
                    StartBlockReason.DoorOpen when State.Alarm != MachineAlarm.DoorOpen => UiText.Get("Close doors"),
                    StartBlockReason.AirPressure when State.Available && State.AirPressureOk => UiText.Get("Air pressure restored. Press RESET."),
                    StartBlockReason.AirPressure when State.Alarm != MachineAlarm.AirPressureLow => UiText.Get("Restore air pressure"),
                    StartBlockReason.ServoOff when !State.ServoMainContactorOn => UiText.Get("Servo main power is off. Press RESET on the machine panel."),
                    _ => UiText.Get(reason),
                };
                var devices = reason switch
                {
                    StartBlockReason.DoorOpen when State.Available => string.Join(", ",
                        DoorSensors.Where(door => door.Input.IsOn == false).Select(door => door.Name)),
                    StartBlockReason.EmergencyStop when State.Available => string.Join(", ",
                        new[] { InputIo.EmergencyStop1Pressed, InputIo.EmergencyStop2Pressed }
                            .Where(input => Signals.Inputs[input].IsOn == true).Select(input => UiText.Get(input))),
                    _ => "",
                };
                var notice = new StartBlockNotice(devices.Length == 0 ? action : $"{devices} · {action}");
                if (!messages.Contains(notice))
                    messages.Add(notice);
            }
            if (State.IsRunning)
                messages.Add(new(UiText.Get(State.PendingStop is not null
                    ? "Finishing current work. Wait for the machine to stop." : "Wait for the current operation to finish.")));
            if (!State.Available || State.AutomaticRunning)
                return messages;
            foreach (var (area, check) in Machine.StartChecks)
            {
                switch (check)
                {
                    case StartCheckState.MaterialRemaining when area == StartArea.Supply:
                        if (Supply.Gripper == PcbSupplyCylinderState.Between)
                            messages.Add(new(UiText.Get("Supply: check the gripper open and closed sensors. Exactly one must be ON."), area));
                        if (Supply.Rotation == PcbSupplyRotationState.Between)
                            messages.Add(new(UiText.Get("Supply: check the rotated and unrotated sensors. Exactly one must be ON."), area));
                        foreach (var (axis, status) in Supply.Motion.Axes)
                        {
                            if (!MotionServiceBase.IsReadyAndStopped(status.State))
                                messages.Add(new(UiText.Format($"Supply: {axis} axis · {UiText.Get(status.Condition)}"), area));
                        }
                        if (!messages.Any(message => message.Area == area))
                            messages.Add(new(UiText.Get("Check the Supply gripper, rotation and stopped axes before resuming PCB handoff."), area));
                        break;
                    case StartCheckState.MaterialRemaining when area == StartArea.Placement:
                        if (Machine.PlacementStartBlock is { } placementBlock)
                            messages.Add(new(placementBlock, area));
                        break;
                    case StartCheckState.MaterialRemaining when area == StartArea.PickupHead:
                        messages.Add(new(UiText.Get("S2: hold the bolt and switch off the pickup head vacuum pump"), area));
                        break;
                    case StartCheckState.NgGripperCheckRequired:
                        messages.Add(new(UiText.Get("S3: support the carrier and open the gripper"), area));
                        break;
                    case StartCheckState.UnfinishedCarrier when area == StartArea.Station1:
                        if (ConfirmedPlacementJob is not null)
                            break;
                        var placement = Placement.Station;
                        var placementAction = placement.BackupPlate switch
                        {
                            _ when !placement.Assemblies.Any(assembly => assembly.IsPlacementCompleted)
                                => "S1: record placed PCBs or rework all if none are placed",
                            StationCylinderState.Down => "S1: raise the backup to resume placement",
                            StationCylinderState.Between => "S1: check the backup position before resuming",
                            _ when !IsPlacementResumeAvailable => "S1: check detected heat sinks against the placement record",
                            _ => "S1: check placed PCBs and select Resume placement",
                        };
                        messages.Add(new(UiText.Get(placementAction), area));
                        break;
                    case StartCheckState.UnfinishedCarrier when area == StartArea.Station2:
                        var interrupted = Fastening.Station.Assemblies.SelectMany(assembly =>
                            assembly.InterruptedBoltIds.Select(id => (assembly.HeatSink, Id: id))).ToArray();
                        if (interrupted.Length > 0)
                        {
                            var layout = Recipes.Current.Pcb;
                            foreach (var (slot, id) in interrupted)
                            {
                                var heatSink = UiText.Get(slot);
                                if (!Fastening.Station.IsHeatSinkPresent(slot))
                                    messages.Add(new(UiText.Format($"S2 · {heatSink}: interrupted fastening. Check heat sink detection."), area));
                                else if (layout.BoltPoints.Any(bolt => bolt.Id == id && bolt.HeatSink == slot))
                                    messages.Add(new(UiText.Format(
                                        $"S2 · {heatSink} · {layout.GetBoltName(id)} interrupted. Remove the bolt, then select Rework after removal."), area, id));
                                else
                                    messages.Add(new(UiText.Format(
                                        $"S2 · {heatSink}: interrupted bolt missing from this recipe. Check the recipe used for fastening."), area));
                            }
                        }
                        else if (ConfirmedFasteningJob is null)
                        {
                            var missingBolts = string.Join(", ", Enum.GetValues<HeatSinkSlot>()
                                .Where(slot => Fastening.Station.IsHeatSinkPresent(slot)
                                    && !Recipes.Current.Pcb.BoltPoints.Any(bolt => bolt.HeatSink == slot))
                                .Select(slot => UiText.Get(slot)));
                            if (missingBolts.Length > 0)
                            {
                                messages.Add(new(UiText.Format($"S2: no bolts registered for {missingBolts}. Check the selected recipe."), area));
                                break;
                            }
                            var fasteningAction = Fastening.Station.BackupPlate switch
                            {
                                StationCylinderState.Down => "S2: move the backup to fastening height to resume",
                                StationCylinderState.Between => "S2: check the backup position before resuming",
                                _ when !IsFasteningResumeAvailable => "S2: check detected heat sinks and recipe bolts",
                                _ => "S2: check the bolt records and select Resume fastening",
                            };
                            messages.Add(new(UiText.Get(fasteningAction), area));
                        }
                        break;
                }
            }
            return messages;
        }
    }

    private async Task ConfirmStartAsync(CancellationToken cancellationToken)
    {
        if (!IsStartReviewAllowed)
            return;
        try
        {
            await Machine.StartAsync(cancellationToken, ConfirmedFasteningJob, ConfirmedPlacementJob);
        }
        finally
        {
            IsFasteningResumeConfirmed = false;
            IsPlacementResumeConfirmed = false;
        }
    }

    private Task CheckStartAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;

        try
        {
            Machine.NotifyStartChecksChanged();
            RefreshFasteningResume();
            RefreshPlacementResume();
        }
        catch (Exception exception)
        {
            _log.LogError(exception, "START material check failed.");
            State.SetError(MachineAlarm.IoCommunication, exception);
        }

        OnPropertyChanged(nameof(StartStation));
        return Task.CompletedTask;
    }

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        if (State.IsRunning || cancellationToken.IsCancellationRequested)
            return;
        IsFasteningResumeConfirmed = false;
        IsPlacementResumeConfirmed = false;
        // Register the async command's cancellation before entering the modal message loop.
        await Task.Yield();
        if (cancellationToken.IsCancellationRequested)
            return;
        using var registration = cancellationToken.Register(ConfirmStartCommand.Cancel);
        var wasActive = _active;
        _active = true;
        try
        {
            OnMachineStateChanged(this, new(null));
            RefreshMapPositions();
            // A ready machine still requires the operator to confirm this START.
            _windows.ShowStartConfirmation(this, cancellationToken);
        }
        finally
        {
            _active = wasActive;
            IsFasteningResumeConfirmed = false;
            IsPlacementResumeConfirmed = false;
        }
        // The window starts production; this command owns its lifetime after the window closes.
        if (ConfirmStartCommand.ExecutionTask is { } starting)
            await starting;
    }

    public IAsyncRelayCommand StopCommand { get; }

    private async Task StopAsync()
    {
        var previous = StopCommand.ExecutionTask;
        try
        {
            IAsyncRelayCommand[] commands = [StartCommand, ConfirmStartCommand, CheckStartCommand,
                ChangeCarrierWorkCommand, CompletePlacementCommand, ChangeBoltWorkCommand,
                PrepareStartAreaCommand, MoveAllToStandbyCommand,
                HomeCommand,
                .. StartOutputGroups.Values.SelectMany(rows => rows).Distinct().Select(row => row.ToggleOutputCommand)];
            var pending = CommandShutdown.Capture(commands);
            await CommandShutdown.CancelAndWaitAsync(
                commands,
                Machine.StopAsync(),
                pending);
        }
        catch (Exception exception)
        {
            if (!State.IsError)
                State.SetError(MachineAlarm.StopFailed, exception);
            else
                _log.LogError(exception, "Machine STOP also failed.");
        }
        finally
        {
            if (previous is { IsCompleted: false })
                await previous;
        }
    }

    public IAsyncRelayCommand HomeCommand { get; }

    public IAsyncRelayCommand ResetCommand { get; }

    [ObservableProperty]
    public partial bool IsResetAllowed { get; private set; }

    [ObservableProperty]
    public partial string? ResetError { get; private set; }

    private async Task ResetAsync()
    {
        if (!IsResetAllowed)
            return;
        // Acknowledge even when hardware recovery is blocked; the controller owns admission.
        ResetError = null;
        IsPlacementResumeConfirmed = false;
        IsFasteningResumeConfirmed = false;
        _log.LogInformation("On-screen RESET requested.");
        try
        {
            await Machine.ResetAsync();
            if (!Machine.IsResetting && !State.IsRunning)
            {
                StartActionMessage = null;
                await CheckStartCommand.ExecuteAsync(null);
            }
        }
        catch (Exception exception)
        {
            ResetError = UiText.Format($"RESET failed: {UiText.Get(exception)}");
            _log.LogError(exception, "On-screen RESET failed.");
        }
    }

    private static AssemblyResult GetAssemblyResult(BackupPlateStation station, HeatSinkSlot heatSink, bool inspection)
    {
        var assembly = station.Assemblies.FirstOrDefault(item => item.HeatSink == heatSink);
        if (assembly is null)
            return AssemblyResult.Pending;
        if (inspection)
            return assembly.InspectionResult;
        return assembly.FasteningResult;
    }

    private void OnPcbSupplyMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MotionStatus.IsMoving) or nameof(AxisStatus.State))
            OnPcbSupplyChanged();
        else if (sender is MotionStatus && SelectedStartArea == StartArea.Supply)
            foreach (var row in StartOutputs)
                row.Refresh();
        if (!_active)
            return;

        if (e.PropertyName == nameof(MotionStatus.Position))
        {
            if (State.Available && !State.IsRunning && Placement.PcbSecured)
                OnPcbPlacementChanged();
            OnPropertyChanged(nameof(Supply));
            OnPropertyChanged(nameof(SupplyPositionKnown));
            OnPropertyChanged(nameof(PcbSupplyMapPosition));
        }
    }

    private void OnPcbPlacementMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_active)
            return;

        if (e.PropertyName is nameof(MotionStatus.IsMoving) or nameof(AxisStatus.State))
            OnPcbPlacementChanged();

        if (e.PropertyName == nameof(MotionStatus.Position))
        {
            if (State.Available && !State.IsRunning && Placement.PcbSecured)
                OnPcbPlacementChanged();
            OnPropertyChanged(nameof(PlacementPositionKnown));
            OnPropertyChanged(nameof(PcbPlacementMapPosition));
        }
    }

    private void OnBoltFasteningMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_active)
            return;

        if (e.PropertyName is nameof(MotionStatus.IsMoving) or nameof(AxisStatus.State))
            OnBoltFasteningChanged();
        if (e.PropertyName is nameof(MotionStatus.Position) or nameof(MotionStatus.XyHomed))
        {
            OnPropertyChanged(nameof(PickupHeadMapPosition));
            OnPropertyChanged(nameof(ShootingHeadMapPosition));
        }
    }

    private void OnInspectionGantryMotionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_active)
            return;

        if (e.PropertyName is nameof(MotionStatus.IsMoving) or nameof(AxisStatus.State))
            OnInspectionChanged();
        if (e.PropertyName is nameof(MotionStatus.Position) or nameof(MotionStatus.XyHomed) or nameof(IoInputStatus.IsOn))
            OnPropertyChanged(nameof(InspectionTools));
    }

    private void OnMachineStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MachineState.EmergencyStopReleased) or nameof(MachineState.DoorClosed)
            or nameof(MachineState.AirPressureOk) or nameof(MachineState.ServoMainContactorOn))
            OnPropertyChanged(nameof(StartBlockMessages));
        if (e.PropertyName is null or nameof(MachineState.SetupEnabled) or nameof(MachineState.FeedbackReadiness))
            foreach (var row in StartOutputs)
                row.Refresh();
        if (e.PropertyName is null or nameof(MachineState.Available) or nameof(MachineState.SafetyReady)
            or nameof(MachineState.Alarm) or nameof(MachineState.FeedbackReadiness) or nameof(MachineState.IsHoming)
            or nameof(MachineState.ServoPowerOn) or nameof(MachineState.IsRunning) or nameof(MachineState.PendingStop))
            OnPropertyChanged(nameof(MachineDisplayState));
        if (e.PropertyName is null or nameof(MachineState.AutoMode) or nameof(MachineState.Available))
            OnPropertyChanged(nameof(ModeText));
        if (e.PropertyName is null or nameof(MachineState.Alarm) or nameof(MachineState.ReadError)
            or nameof(MachineState.PendingStop) or nameof(MachineState.FeedbackReadiness) or nameof(MachineState.Available))
        {
            OnPropertyChanged(nameof(HasAlarm));
            OnPropertyChanged(nameof(Alarm));
            OnPropertyChanged(nameof(AlarmAction));
        }
        if (e.PropertyName is null or nameof(MachineState.AlarmDetail) or nameof(MachineState.ReadError) or nameof(MachineState.PendingStop))
            OnPropertyChanged(nameof(AlarmDetail));
        if (e.PropertyName is null or nameof(MachineState.AlarmMessage) or nameof(MachineState.ReadError) or nameof(MachineState.PendingStop))
            OnPropertyChanged(nameof(AlarmMessage));
        if (e.PropertyName is null or nameof(MachineState.AutomaticRunning)
            or nameof(MachineState.Alarm) or nameof(MachineState.Available)
            or nameof(MachineState.PendingStop))
        {
            OnPcbSupplyChanged();
            OnPcbPlacementChanged();
            OnBoltFasteningChanged();
            OnInspectionChanged();
            OnMainConveyorChanged();
            OnNgConveyorChanged();
        }
        if (e.PropertyName == nameof(MachineState.FeedbackReadiness))
        {
            OnPcbSupplyChanged();
            OnPcbPlacementChanged();
            OnPropertyChanged(nameof(BoltDisplayState));
            OnPropertyChanged(nameof(InspectionDisplayState));
            OnPropertyChanged(nameof(InspectionStatus));
        }
        if (e.PropertyName == nameof(MachineState.BoltTestRunning))
            OnPropertyChanged(nameof(BoltDisplayState));
    }

    private void OnMachinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MachineController.StartChecks)
            or nameof(MachineController.IsStartAllowed))
        {
            OnPropertyChanged(nameof(StartMaterialState));
            NotifyStartReviewChanged();
        }
    }

    private void NotifyStartReviewChanged()
    {
        OnPropertyChanged(nameof(IsStartReviewAllowed));
        OnPropertyChanged(nameof(StartBlockMessages));
    }

    private void OnPlacementStartOutputChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IoOutputStatus.IsOn))
            OnPcbPlacementChanged();
    }

    private void OnConveyorOutputChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IoOutputStatus.IsOn))
            return;
        if (sender == Signals.Outputs[OutputIo.MainConveyorRun])
        {
            OnMainConveyorChanged();
        }
        else
        {
            OnNgConveyorChanged();
        }
        OnInspectionChanged();
    }

    private void OnRecipeChanged()
    {
        RefreshPlacementResume();
        RefreshFasteningResume();
        RefreshMapPositions();
        OnPcbSupplyChanged();
        OnPcbPlacementChanged();
        OnBoltFasteningChanged();
    }

    private void RefreshMapPositions()
    {
        _toolMaps = _map.GetToolMaps();
        OnPropertyChanged(nameof(PcbSupplyMapPosition));
        OnPropertyChanged(nameof(PcbPlacementMapPosition));
        OnPropertyChanged(nameof(PickupHeadMapPosition));
        OnPropertyChanged(nameof(ShootingHeadMapPosition));
        OnPropertyChanged(nameof(InspectionTools));
    }

    // Devices expose Changed events; notifying their property also refreshes nested XAML bindings.
    private void OnPcbSupplyChanged()
    {
        NotifyStartReviewChanged();
        if (SelectedStartArea is StartArea.Placement or StartArea.Station1)
            OnPropertyChanged(nameof(StartMaterialState));
        if (SelectedStartArea == StartArea.Supply)
        {
            OnPropertyChanged(nameof(StartMaterialState));
            foreach (var row in StartOutputs)
                row.Refresh();
        }
        if (!_active)
            return;

        OnPropertyChanged(nameof(SupplyPositionKnown));
        OnPropertyChanged(nameof(Supply));
        OnPropertyChanged(nameof(SupplyDisplayState));
        OnPropertyChanged(nameof(SupplyStatus));
    }

    private void OnPcbPlacementChanged()
    {
        if (SelectedStartArea is StartArea.Placement or StartArea.Station1)
            OnPropertyChanged(nameof(StartMaterialState));
        if (IsPlacementResumeConfirmed && !IsPlacementResumeAvailable)
            IsPlacementResumeConfirmed = false;
        else
            NotifyStartReviewChanged();
        OnPropertyChanged(nameof(IsPlacementResumeAvailable));
        if (!_active)
            return;

        OnPropertyChanged(nameof(PlacementState));
        OnPropertyChanged(nameof(PlacementPositionKnown));
        OnPropertyChanged(nameof(PlacementStatus));
        OnPropertyChanged(nameof(Placement));
        if (SelectedStartArea == StartArea.Station1)
            OnPropertyChanged(nameof(StartStation));
        OnPropertyChanged(nameof(PcbPlacementHeatSink1Completed));
        OnPropertyChanged(nameof(PcbPlacementHeatSink2Completed));
        OnPropertyChanged(nameof(PlacementDisplayState));
    }

    private void OnMainConveyorChanged()
    {
        if (!_active)
            return;

        OnPropertyChanged(nameof(ConveyorState));
        OnPropertyChanged(nameof(ConveyorStatus));
        OnPropertyChanged(nameof(InspectionStatus));
    }

    private void OnAssemblyCreated(HeatSinkAssembly assembly)
    {
        assembly.ResultsChanged += OnAssemblyResultsChanged;
        OnAssemblyResultsChanged(assembly);
    }

    private void OnAssemblyResultsChanged(HeatSinkAssembly assembly)
    {
        if (Fastening.ActiveBolt is { } active && active.HeatSink == assembly.HeatSink
            && Fastening.Station.Assemblies.Contains(assembly))
        {
            var pickup = active.Head == FasteningHead.Pickup;
            var results = pickup ? assembly.PickupBoltResults : assembly.ShootingBoltResults;
            if (results.TryGetValue(active.Id, out var latest) && latest.Stage == Fastening.ActiveStage)
            {
                AssemblyResult? verdict = latest.Source == BoltResultSource.Controller
                    ? latest.Success ? AssemblyResult.Ok : AssemblyResult.Ng
                    : null;
                if (pickup)
                {
                    LastPickupStage = verdict.HasValue ? latest.Stage : null;
                    LastPickupResult = verdict;
                }
                else
                    LastShootingResult = verdict;
            }
        }

        if (!Inspection.Station.Assemblies.Contains(assembly))
            return;

        var panel = InspectionPanels.First(item => item.HeatSink == assembly.HeatSink);
        if (assembly.HeightReference is null || assembly.HeightResults.Count == 0)
        {
            if (panel.Bolts.Count > 0)
                panel.Clear(Inspection.Station.IsHeatSinkPresent(assembly.HeatSink));
            return;
        }

        // CompleteInspection publishes the carrier verdict after both PCBs have been measured.
        if (Inspection.Step is InspectionStationState.CompletingInspection && panel.Bolts.Count > 0)
        {
            panel.Status = UiText.Get(assembly.Result);
            return;
        }

        var layout = Recipes.Current.Pcb;
        if (assembly.HeightResults.Count != layout.BoltPoints.Count(bolt => bolt.HeatSink == assembly.HeatSink))
            return;

        var rows = new List<InspectionBoltRow>();
        foreach (var bolt in layout.GetFasteningPoints(_fasteningSettings.FirstFasteningHead))
        {
            if (bolt.HeatSink != assembly.HeatSink)
                continue;
            if (!assembly.HeightResults.TryGetValue(bolt.Id, out var height))
                return;
            var result = assembly.ShootingBoltResults.GetValueOrDefault(bolt.Id)
                ?? assembly.PickupBoltResults.GetValueOrDefault(bolt.Id);
            if (result?.Stage == BoltFasteningStage.Preliminary)
                result = null;
            var verdict = result switch
            {
                null or { Source: BoltResultSource.Interrupted } => null,
                { Source: BoltResultSource.Manual } => UiText.Get("Manual"),
                { Source: BoltResultSource.DryRun } => "NG",
                _ => result.Success ? "OK" : "NG",
            };
            rows.Add(new(layout.GetBoltName(bolt.Id), new(result, _fasteningSettings, layout, bolt.Id), verdict,
                height.Height, height.Success ? "OK" : "NG"));
        }

        panel.Barcode = BarcodeText(assembly);
        panel.BarcodeResult = assembly.PcbBarcodeResult;
        panel.Status = UiText.Get(assembly.Result);
        panel.Bolts = rows;
    }

    private void OnBoltFasteningChanged()
    {
        if (SelectedStartArea is StartArea.Station2 or StartArea.ShootingHead or StartArea.PickupHead)
            OnPropertyChanged(nameof(StartMaterialState));
        if (IsFasteningResumeConfirmed && !IsFasteningResumeAvailable)
            IsFasteningResumeConfirmed = false;
        else
            NotifyStartReviewChanged();
        OnPropertyChanged(nameof(IsFasteningResumeAvailable));

        if (!_active)
            return;

        OnPropertyChanged(nameof(FasteningState));
        OnPropertyChanged(nameof(Fastening));
        if (SelectedStartArea == StartArea.Station2)
            OnPropertyChanged(nameof(StartStation));
        OnPropertyChanged(nameof(BoltFasteningActiveBolt));
        OnPropertyChanged(nameof(BoltFasteningActiveOrdinal));
        OnPropertyChanged(nameof(FasteningStateVisible));
        OnPropertyChanged(nameof(BoltFasteningHeatSink1Result));
        OnPropertyChanged(nameof(BoltFasteningHeatSink2Result));
        OnPropertyChanged(nameof(BoltDisplayState));
    }

    private void OnInspectionStepChanged()
    {
        foreach (var panel in InspectionPanels)
        {
            if (Inspection.Step is InspectionStationState.PreparingInspection)
                panel.Clear(Inspection.Station.IsHeatSinkPresent(panel.HeatSink));
            else if (Inspection.Step is InspectionStationState.FindingFiducials && panel.HeatSink == Inspection.ActivePcb)
                panel.Status = UiText.Get("Inspecting");
            else if (Inspection.Step is null && panel.Bolts.Count == 0 && Inspection.Station.IsHeatSinkPresent(panel.HeatSink))
                panel.Status = UiText.Get("Waiting for inspection");
        }
    }

    private void OnInspectionChanged()
    {
        NotifyStartReviewChanged();
        if (SelectedStartArea == StartArea.Station3)
            OnPropertyChanged(nameof(StartMaterialState));
        if (!_active)
            return;

        OnPropertyChanged(nameof(Inspection));
        if (SelectedStartArea == StartArea.Station3)
            OnPropertyChanged(nameof(StartStation));

        OnPropertyChanged(nameof(InspectionState));
        OnPropertyChanged(nameof(InspectionActiveBolt));
        OnPropertyChanged(nameof(InspectionActiveOrdinal));
        OnPropertyChanged(nameof(InspectionActivePcb));
        OnPropertyChanged(nameof(InspectionActiveBarcode));
        OnPropertyChanged(nameof(InspectionPcb1Barcode));
        OnPropertyChanged(nameof(InspectionPcb2Barcode));
        OnPropertyChanged(nameof(InspectionHeatSink1Result));
        OnPropertyChanged(nameof(InspectionHeatSink2Result));
        OnPropertyChanged(nameof(InspectionDisplayState));
        OnPropertyChanged(nameof(InspectionStatus));
    }

    private void OnNgConveyorChanged()
    {
        OnPropertyChanged(nameof(MachineDisplayState));
        if (!_active)
            return;

        OnPropertyChanged(nameof(NgConveyorState));
        OnPropertyChanged(nameof(NgConveyor));
    }

    public MainConveyorState? ConveyorState
    {
        get
        {
            if (!State.Available
                || Signals.Outputs[OutputIo.MainConveyorRun].IsOn is null)
                return null;
            return Conveyor.Step as MainConveyorState?;
        }
    }

    public NgConveyorState? NgConveyorState
    {
        get
        {
            if (!State.Available
                || Signals.Outputs[OutputIo.NgConveyorRun].IsOn is null)
                return null;
            return NgConveyor.Step as NgConveyorState?;
        }
    }

    public PcbPlacementState? PlacementState
    {
        get
        {
            if (!State.Available || !Placement.Motion.IsFeedbackAvailable)
                return null;
            return Placement.Step as PcbPlacementState?;
        }
    }

    public BoltFasteningState? FasteningState
    {
        get
        {
            if (!State.Available || !Units.BoltFastening || !Fastening.Motion.IsFeedbackAvailable)
                return null;
            return Fastening.Step as BoltFasteningState?;
        }
    }

    public InspectionStationState? InspectionState
    {
        get
        {
            if (!State.Available || !Units.Inspection || !Inspection.Motion.IsFeedbackAvailable
                || Signals.Outputs[OutputIo.MainConveyorRun].IsOn is null
                || Signals.Outputs[OutputIo.NgConveyorRun].IsOn is null)
                return null;
            return Inspection.Step as InspectionStationState?;
        }
    }

    public bool SupplyPositionKnown
    {
        get
        {
            return Supply.Motion.XyHomed && _map.IsSupplyDefined
                && Supply.Motion.Position is { X: not null, Y: not null, Z: not null };
        }
    }

    public bool PlacementPositionKnown
    {
        get
        {
            return Placement.Motion.XyHomed && _map.IsPlacementDefined
                && Placement.Motion.Position is { X: not null, Y: not null, Z: not null };
        }
    }

    public Enum SupplyStatus
    {
        get
        {
            var display = SupplyDisplayState;
            return display is HandlerDisplayState.Working or HandlerDisplayState.Moving or HandlerDisplayState.Waiting
                ? Supply.Step ?? display
                : display;
        }
    }

    public Enum PlacementStatus
    {
        get
        {
            var display = PlacementDisplayState;
            return display is HandlerDisplayState.Working or HandlerDisplayState.Moving or HandlerDisplayState.Waiting
                ? PlacementState ?? (Enum)MachineDisplayState.Unavailable
                : display;
        }
    }

    public Enum ConveyorStatus
    {
        get
        {
            if (!Units.MainConveyor)
                return HandlerDisplayState.Disabled;
            if (State.Available
                && Signals.Outputs[OutputIo.MainConveyorRun].IsOn is { } running)
                return !State.AutomaticRunning && !running
                    ? HandlerDisplayState.Stopped
                    : ConveyorState ?? (Enum)MachineDisplayState.Unavailable;
            return MachineDisplayState.Unavailable;
        }
    }

    public MachineDisplayState MachineDisplayState
    {
        get
        {
            switch (State)
            {
                case { Available: false }:
                    return MachineDisplayState.Unavailable;
                case { SafetyReady: false }:
                    return MachineDisplayState.SafetyStop;
                case { Alarm: not MachineAlarm.None }:
                    return MachineDisplayState.Alarm;
                case { FeedbackReadiness.Faulted: true }:
                    return MachineDisplayState.MotionFault;
                case { IsHoming: true }:
                    return MachineDisplayState.Homing;
                case { ServoPowerOn: false }:
                    return MachineDisplayState.ServoOff;
                case { FeedbackReadiness.Homed: false }:
                    return MachineDisplayState.HomeRequired;
                case { PendingStop: not null }:
                    return MachineDisplayState.Finishing;
                case { IsRunning: true }:
                    return MachineDisplayState.Running;
                default:
                    return NgConveyor.AlarmRequired || NgConveyor.IsEjectionPending
                        ? MachineDisplayState.NgEjectionRequired : MachineDisplayState.Ready;
            }
        }
    }

    public bool FasteningStateVisible
    {
        get
        {
            return Fastening.IsRunning
                && FasteningState is not null and not BoltFasteningState.Waiting;
        }
    }

    private bool InspectionStateVisible
    {
        get
        {
            return Inspection.IsRunning
                && InspectionState is not null and not InspectionStationState.Waiting;
        }
    }

    public HandlerDisplayState SupplyDisplayState
    {
        get
        {
            if (!Units.PcbSupply)
                return HandlerDisplayState.Disabled;
            if (Alarm is MachineAlarm.PcbSupply
                || Supply.Motion.Axes.Values.Any(axis => axis.State is { Alarm: true } or { Emergency: true }))
                return HandlerDisplayState.IoAlarm;
            if (!State.Available || !Supply.Motion.IsFeedbackAvailable)
                return HandlerDisplayState.PositionUnknown;
            if (Supply.Motion.IsMoving)
                return HandlerDisplayState.Moving;
            if (!State.AutomaticRunning)
                return HandlerDisplayState.Stopped;
            return Supply.Step is PcbSupplyState.WaitingForCarrier
                or PcbSupplyState.WaitingForCarrierExit
                or PcbSupplyState.HandingOff
                or PcbSupplyState.WaitingForPlacementClear
                ? HandlerDisplayState.Waiting
                : HandlerDisplayState.Working;
        }
    }

    public HandlerDisplayState PlacementDisplayState
    {
        get
        {
            if (!Units.PcbPlacement)
                return HandlerDisplayState.Disabled;
            if (Alarm is MachineAlarm.PcbPlacement
                || Placement.Motion.Axes.Values.Any(axis => axis.State is { Alarm: true } or { Emergency: true }))
                return HandlerDisplayState.IoAlarm;
            if (!State.Available || !Placement.Motion.IsFeedbackAvailable)
                return HandlerDisplayState.PositionUnknown;
            if (Placement.Motion.IsMoving)
                return HandlerDisplayState.Moving;
            if (!State.AutomaticRunning)
                return HandlerDisplayState.Stopped;
            return PlacementState is PcbPlacementState.MovingToHandoff
                or PcbPlacementState.WaitingForSupplyRelease
                or PcbPlacementState.PreparingPlacement
                or PcbPlacementState.WaitingForCarrier
                or PcbPlacementState.WaitingForSupplyDeparture
                ? HandlerDisplayState.Waiting
                : HandlerDisplayState.Working;
        }
    }

    public StationDisplayState BoltDisplayState
    {
        get
        {
            if (!Units.BoltFastening)
                return StationDisplayState.Disabled;
            if (Alarm is MachineAlarm.PickupBoltFeeder
                or MachineAlarm.ShootingBoltFeeder
                or MachineAlarm.BoltFastening
                || Fastening.Motion.Axes.Values.Any(axis => axis.State is { Alarm: true } or { Emergency: true }))
                return StationDisplayState.IoAlarm;
            if (!State.Available || !Fastening.Motion.IsFeedbackAvailable)
                return StationDisplayState.PositionUnknown;
            if (Fastening.Motion.IsMoving || State.BoltTestRunning)
                return StationDisplayState.Working;
            if (!State.AutomaticRunning)
                return StationDisplayState.Stopped;
            if (!Fastening.Station.CarrierPresent)
                return StationDisplayState.WaitingForCarrier;
            if (Fastening.Station.Completed)
                return StationDisplayState.WaitingForTransfer;
            return FasteningStateVisible
                ? StationDisplayState.Working
                : StationDisplayState.HeatSinkDetected;
        }
    }

    public Enum InspectionStatus
    {
        get
        {
            var display = InspectionDisplayState;
            switch (display)
            {
                case StationDisplayState.Working when InspectionStateVisible:
                    return InspectionState ?? (Enum)MachineDisplayState.Unavailable;
                case StationDisplayState.WaitingForTransfer when Units.Inspection && Inspection.RouteToNg:
                    return InspectionStationState.WaitingForDestination;
                case StationDisplayState.WaitingForTransfer when Units.MainConveyor
                        && ConveyorState == MainConveyorState.WaitingForRearEquipment:
                    return ConveyorState ?? (Enum)MachineDisplayState.Unavailable;
                default:
                    return display;
            }
        }
    }

    public StationDisplayState InspectionDisplayState
    {
        get
        {
            if (!Units.Inspection)
                return StationDisplayState.Disabled;
            if (Alarm is MachineAlarm.Inspection or MachineAlarm.NgCarrierTransfer
                || Inspection.Motion.Axes.Values.Any(axis => axis.State is { Alarm: true } or { Emergency: true }))
                return StationDisplayState.IoAlarm;
            if (!State.Available || !Inspection.Motion.IsFeedbackAvailable)
                return StationDisplayState.PositionUnknown;
            if (!State.AutomaticRunning && !Inspection.Motion.IsMoving)
                return StationDisplayState.Stopped;
            if (Inspection.Motion.IsMoving
                || Inspection.IsTransferPending
                || InspectionState is InspectionStationState.PreparingTransfer
                    or InspectionStationState.PickingCarrier or InspectionStationState.PlacingCarrier
                    or InspectionStationState.WaitingForShuttleDown)
                return StationDisplayState.Working;
            if (!Inspection.Station.CarrierPresent)
                return StationDisplayState.WaitingForCarrier;
            if (Inspection.Station.Completed)
                return StationDisplayState.WaitingForTransfer;
            return InspectionStateVisible
                ? StationDisplayState.Working
                : StationDisplayState.HeatSinkDetected;
        }
    }

    public ObservableCollection<PcbRecord> PcbRecords { get; }

    public IAsyncRelayCommand LoadOlderPcbsCommand { get; }

    public PcbResultsViewModel PcbDetails { get; }

    private void OnPcbImageSaved(string databaseFile, long number)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnPcbImageSaved(databaseFile, number));
            return;
        }
        if (PcbDetails.Record is { } record && record.Number == number
            && string.Equals(record.DatabaseFile, databaseFile, StringComparison.OrdinalIgnoreCase))
            _ = PcbDetails.LoadImagesCommand.ExecuteAsync(null);
    }

    [ObservableProperty]
    public partial string? PcbHistoryError { get; private set; }

    [ObservableProperty]
    public partial bool HasOlderPcbs { get; private set; }

    private async Task LoadOlderPcbsAsync(CancellationToken cancellationToken)
    {
        PcbHistoryError = null;
        var before = _pcbHistoryLoaded && PcbRecords.Count > 0 ? PcbRecords[^1].Number : (long?)null;
        var directory = _pcbHistoryDirectory;
        try
        {
            var records = await Task.Run(
                () => _store.LoadPcbs(directory, before, MachineStore.PcbHistoryPageSize), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (directory != _pcbHistoryDirectory)
                return;
            _pcbHistoryLimit = Math.Max(MachineStore.PcbHistoryPageSize,
                before.HasValue ? PcbRecords.Count + records.Count : PcbRecords.Count);
            foreach (var record in records)
                UpdatePcbRecord(record);
            HasOlderPcbs = records.Count == MachineStore.PcbHistoryPageSize;
            _pcbHistoryLoaded = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!cancellationToken.IsCancellationRequested && directory == _pcbHistoryDirectory)
                PcbHistoryError = UiText.Get("Cannot load PCB history. Open Logs for details.");
            _log.LogError(exception, "PCB history load failed for {Directory}.", directory);
        }
    }

    private void OnPcbSaved(PcbRecord record)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => OnPcbSaved(record));
            return;
        }
        try
        {
            // Existing carriers keep saving into their original folder after a settings change.
            if (record.DatabaseFile is null
                || !string.Equals(Path.GetDirectoryName(record.DatabaseFile),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(_pcbHistoryDirectory)),
                    StringComparison.OrdinalIgnoreCase))
                return;
            UpdatePcbRecord(record);
        }
        catch (Exception exception)
        {
            PcbHistoryError = UiText.Get("Cannot load PCB history. Open Logs for details.");
            _log.LogError(exception, "PCB {Number} history display update failed.", record.Number);
        }
    }

    private void UpdatePcbRecord(PcbRecord record)
    {
        var index = 0;
        while (index < PcbRecords.Count && PcbRecords[index].Number > record.Number)
            index++;
        var selected = PcbDetails.Record is { } selectedRecord && selectedRecord.Number == record.Number
            && string.Equals(selectedRecord.DatabaseFile, record.DatabaseFile, StringComparison.OrdinalIgnoreCase);
        if (index < PcbRecords.Count && PcbRecords[index].Number == record.Number)
        {
            if (PcbRecords[index].UpdatedAt > record.UpdatedAt)
                return;
            PcbRecords[index] = record;
        }
        else
        {
            PcbRecords.Insert(index, record);
        }
        if (selected)
            PcbDetails.Record = record;
        if (PcbRecords.Count > _pcbHistoryLimit)
        {
            PcbRecords.RemoveAt(PcbRecords.Count - 1);
            HasOlderPcbs = true;
        }
    }
}
