using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.Core;
using IBTM.Device;
using IBTM.Mlcp;
using IBTM.NgConveyor;
using IBTM.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IBTM.Inspection;

public sealed record CarrierImage(AxisPosition Center, ImageFrame Frame);

public sealed class InspectionStation : AutoUnit, INgCarrierTransferFeedback
{
    private const double RestartPositionTolerance = 0.05;
    private readonly ILogger<InspectionStation>? _log;
    private readonly IXyMotion _motion;
    private readonly InspectionGantrySettings _gantrySettings;
    private readonly NgCarrierTransferSettings _settings;
    private readonly NgCarrierConveyor _ngConveyor;
    private readonly UnitSettings _units;
    // An unfinished shuttle handoff must still wait for clearance after STOP.
    private bool _waitingForShuttleDown;
    // Selected work belongs only to this run; STOP starts again at the first point.
    private (HeatSinkSlot Pcb, BoltPoint? Bolt, InspectionPointKind Kind)[]? _runPoints;
    private int _pointIndex;
    private long _cycleStartedAt;
    private BackupPlateStation.Job? _runJob;
    private CancellationTokenSource? _inspectionOperation;
    // Scheduling ownership for this job only; never a physical position or restart checkpoint.
    private volatile BackupPlateStation.Job? _inspectionRequestedJob;
    private volatile BackupPlateStation.Job? _carrierSeatingRequestedJob;
    private volatile BackupPlateStation.Job? _ngPickupJob;
    private readonly ICamera _camera;
    private readonly ILightController _light;
    private readonly LightingSettings _lightingSettings;
    private readonly RecipeManager _recipes;
    private readonly SemaphoreSlim _visionGate;
    private int? _lightChannel;
    private readonly MlcpController _measurement;
    private readonly MlcpSettings _measurementSettings;

    public InspectionStation(
        [FromKeyedServices(MotionGroup.InspectionGantry)] BackupPlateStation station,
        [FromKeyedServices(MotionGroup.InspectionGantry)] IXyMotion motion,
        [FromKeyedServices(MotionGroup.InspectionGantry)] MotionStatus motionStatus,
        NgCarrierConveyor ngConveyor,
        InspectionGantrySettings motionSettings,
        NgCarrierTransferSettings settings,
        IIoService io,
        UnitSettings units,
        ICamera camera,
        ILightController light,
        LightingSettings lightingSettings,
        RecipeManager recipes,
        MlcpController measurement,
        MlcpSettings measurementSettings,
        ILogger<InspectionStation>? log = null)
        : base(io, [
            InputIo.NgCarrierPickupUp,
            InputIo.NgCarrierPickupDown,
            InputIo.NgCarrierGripperOpen,
            InputIo.NgCarrierGripperClosed,
            InputIo.InspectionProbeUp,
            InputIo.InspectionProbeDown,
        ], [OutputIo.MainConveyorRun, OutputIo.NgCarrierPickupDown, OutputIo.InspectionProbeDown, OutputIo.InspectionBackupPlateUp])
    {
        _log = log;
        Station = station;
        Motion = motionStatus;
        _motion = motion;
        _gantrySettings = motionSettings;
        _settings = settings;
        _ngConveyor = ngConveyor;
        _units = units;
        _camera = camera;
        _light = light;
        _lightingSettings = lightingSettings;
        _recipes = recipes;
        _measurement = measurement;
        _measurementSettings = measurementSettings;
        _visionGate = new(1, 1);
        camera.LiveViewFailed += OnCameraLiveViewFailed;
        station.Changed += NotifyChanged;
        motion.MovingChanged += OnGantryMovingChanged;
        motion.StateChanged += NotifyChanged;
        ngConveyor.AttachTransfer(this);
        ngConveyor.Changed += NotifyChanged;
        recipes.Changed += NotifyChanged;
        recipes.InspectionSettingsChanged += NotifyChanged;
        StepChanged += NotifyChanged;
    }

    public BoltPoint? ActiveBolt => InspectionTarget.Bolt;

    public HeatSinkSlot? ActivePcb => InspectionTarget.Pcb;

    private (HeatSinkSlot? Pcb, BoltPoint? Bolt, InspectionPointKind Kind) InspectionTarget
    {
        get
        {
            var index = _pointIndex;
            return _runPoints is { } points && index < points.Length ? points[index] : (null, null, InspectionPointKind.Photo);
        }
    }

    public BackupPlateStation Station { get; }

    public StationCylinderState Lift
    {
        get
        {
            switch ((Io.GetInput(InputIo.NgCarrierPickupUp), Io.GetInput(InputIo.NgCarrierPickupDown)))
            {
                case (true, false):
                    return StationCylinderState.Up;
                case (false, true):
                    return StationCylinderState.Down;
                default:
                    return StationCylinderState.Between;
            }
        }
    }

    public NgTransferGripperState Gripper
    {
        get
        {
            switch ((
                Io.GetInput(InputIo.NgCarrierGripperOpen),
                Io.GetInput(InputIo.NgCarrierGripperClosed)))
            {
                case (true, false):
                    return NgTransferGripperState.Open;
                case (false, true):
                    return NgTransferGripperState.Closed;
                default:
                    return NgTransferGripperState.Between;
            }
        }
    }

    public MotionStatus Motion { get; }

    // Unfinished pickup/release ownership, not proof that material is present.
    public bool IsTransferPending
    {
        get;
        private set
        {
            if (field == value)
                return;
            field = value;
            NotifyChanged();
        }
    }

    public bool IsRaised => Lift == StationCylinderState.Up && !Io.GetOutput(OutputIo.NgCarrierPickupDown);

    public bool IsClear => IsRaised && !IsTransferPending;

    public bool IsProbeRetracted => Io.GetInput(InputIo.InspectionProbeUp)
        && !Io.GetInput(InputIo.InspectionProbeDown) && !Io.GetOutput(OutputIo.InspectionProbeDown);

    public bool IsBackupLowered => Station.BackupPlate == StationCylinderState.Down
        && !Io.GetOutput(OutputIo.InspectionBackupPlateUp);

    public bool IsHorizontalMoveAllowed => IsRaised && IsProbeRetracted && IsBackupLowered
        && (!_waitingForShuttleDown || _ngConveyor.ShuttleLift == StationCylinderState.Down);

    public bool IsAtCarrierPickup
    {
        get
        {
            if (_settings.CarrierPickupPosition is not { } target || !MotionServiceBase.IsReadyAndStopped(_motion))
                return false;
            var actual = _motion.Position;
            return Math.Abs(actual.X - target.X) <= RestartPositionTolerance
                && Math.Abs(actual.Y - target.Y) <= RestartPositionTolerance;
        }
    }

    // Only a carrier already seated outside this pickup sequence needs a restart position check.
    public bool IsPickupPositioningRequired => !ReferenceEquals(_ngPickupJob, Station.CurrentJob) && !IsAtCarrierPickup;

    private void OnGantryMovingChanged(bool moving)
    {
        if (moving)
            _ngPickupJob = null;
    }

    public bool IsAtInspectionPosition
    {
        get
        {
            var stopper = Station.Stopper;
            return Station.CarrierPresent
                && IsBackupLowered
                && (stopper == StationCylinderState.Up || _units.Inspection && stopper == StationCylinderState.Down)
                && !Io.GetOutput(OutputIo.MainConveyorRun);
        }
    }

    public bool InspectionRequested => ReferenceEquals(_inspectionRequestedJob, Station.CurrentJob);

    public bool CarrierSeatingRequested => ReferenceEquals(_carrierSeatingRequestedJob, Station.CurrentJob);

    public bool IsTransferAllowed
    {
        get
        {
            if (!Station.Completed)
                return false;
            // Both supports can be down during inspection and after a rear release.
            return Station.CarrierSeated
                || IsAtInspectionPosition && (InspectionRequested || Station.Stopper == StationCylinderState.Up);
        }
    }

    public bool IsReceiveAllowed => !Station.CarrierPresent && !IsTransferPending;

    public bool RouteToNg => !_units.Inspection || HasNg;

    public bool HasNg
    {
        get
        {
            if (!Station.CarrierPresent)
                return false;
            if (Station.Assemblies.Any(assembly => assembly.Result == AssemblyResult.Ng))
                return true;
            if (!Station.Completed)
                return false;
            return _units.Inspection
                && !Station.Assemblies.Any(assembly => assembly.InspectionResult != AssemblyResult.Pending);
        }
    }

    internal bool IsWaitingForConveyor
    {
        get
        {
            return Station.CarrierPresent && !Station.Completed
                && _units.MainConveyor && !InspectionRequested;
        }
    }

    private bool IsReadyToInspect
    {
        get
        {
            return Station.CarrierPresent && !Station.Completed
                && (!_units.MainConveyor || InspectionRequested)
                && IsAtInspectionPosition && IsClear;
        }
    }

    public bool IsRearDischargeReady
    {
        get
        {
            if (!IsClear)
                return false;
            if (!_units.Inspection)
                return true;
            return Station.Completed && Step is InspectionStationState.Waiting
                && IsBackupLowered && IsProbeRetracted && MotionServiceBase.IsReadyAndStopped(_motion);
        }
    }

    public void RequestInspection(BackupPlateStation.Job job)
    {
        Station.RequireCurrentJob(job);
        if (!IsAtInspectionPosition || !IsClear)
            throw new InvalidOperationException(UiText.Get("Inspection requires a present carrier, plate DOWN, confirmed stopper position, stopped belt and clear pickup."));
        _inspectionRequestedJob = job;
        NotifyChanged();
    }

    public void ClearInspectionRequest()
    {
        _inspectionRequestedJob = null;
        _carrierSeatingRequestedJob = null;
        NotifyChanged();
    }

    public void RequestCarrierSeating(BackupPlateStation.Job job)
    {
        Station.RequireCurrentJob(job);
        if (CarrierSeatingRequested)
            return;
        _carrierSeatingRequestedJob = job;
        NotifyChanged();
    }

    public void ClearCarrierSeatingRequest()
    {
        _carrierSeatingRequestedJob = null;
        NotifyChanged();
    }

    public async Task RunAsync(
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return;
        try
        {
            _ngPickupJob = null;
            BeginRun();
            while (!cancellationToken.IsCancellationRequested)
            {
                var step = !_units.Inspection && !CarrierSeatingRequested
                    ? InspectionStationState.Disabled : NextStep;
                if (!await ExecuteStepAsync(step, cancellationToken))
                    await WaitForChangeAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _ngPickupJob = null;
            ClearInspectionOperation();
            ClearCarrierSeatingRequest();
            EndRun(cancellationToken);
        }
    }

    internal InspectionStationState NextStep
    {
        get
        {
            if (_waitingForShuttleDown && IsClear && Gripper == NgTransferGripperState.Open)
            {
                if (!IsBackupLowered)
                    return InspectionStationState.WaitingForBackupDown;
                return _ngConveyor.ShuttleLift == StationCylinderState.Down
                    ? InspectionStationState.ReturningToWaitingPosition
                    : InspectionStationState.WaitingForShuttleDown;
            }
            if (CarrierSeatingRequested)
                return InspectionStationState.SeatingCarrier;
            if (!_units.Inspection)
                return InspectionStationState.Disabled;
            if (IsTransferPending)
            {
                return !IsRaised || Gripper != NgTransferGripperState.Closed || _ngConveyor.IsReceiveAllowed
                    ? InspectionStationState.PlacingCarrier : InspectionStationState.WaitingForDestination;
            }
            if (!IsRaised || Gripper != NgTransferGripperState.Open)
                return InspectionStationState.PreparingTransfer;
            if (Station.CarrierSeated && Station.Completed && RouteToNg)
            {
                if (IsPickupPositioningRequired)
                    return _units.MainConveyor
                        ? InspectionStationState.WaitingForDestination : InspectionStationState.SeatingCarrier;
                return IsSupportReady(NgTransferDestination.Station) && _ngConveyor.IsReceiveAllowed
                    ? InspectionStationState.PickingCarrier : InspectionStationState.WaitingForDestination;
            }

            if (!IsBackupLowered)
                return InspectionStationState.WaitingForBackupDown;
            if (!IsReadyToInspect)
                return IsWaitingForConveyor
                    ? InspectionStationState.WaitingForConveyor : InspectionStationState.Waiting;
            if (_runJob is null)
                return InspectionStationState.PreparingInspection;
            var target = InspectionTarget;
            if (target.Pcb is null)
                return InspectionStationState.CompletingInspection;
            if (target.Kind == InspectionPointKind.Fiducials)
                return InspectionStationState.FindingFiducials;
            if (target.Bolt is { InspectionPosition: null })
                return InspectionStationState.TeachingRequired;
            if (target.Kind is InspectionPointKind.ReferencePlane or InspectionPointKind.Height)
                return InspectionStationState.MeasuringHeight;
            return target.Bolt is null && !HasBarcodeRegion(target.Pcb.Value)
                ? InspectionStationState.TeachingRequired : InspectionStationState.InspectingPoint;
        }
    }

    private async Task<bool> ExecuteStepAsync(
        InspectionStationState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = _inspectionOperation;
        try
        {
            CheckInspectionPosition();
            operation?.Token.ThrowIfCancellationRequested();
            switch (state)
            {
                case InspectionStationState.PreparingTransfer
                    or InspectionStationState.PickingCarrier
                    or InspectionStationState.PlacingCarrier
                    or InspectionStationState.WaitingForDestination:
                    return await ExecuteTransferAsync(state, cancellationToken);
                case InspectionStationState.PreparingInspection:
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    ClearInspectionOperation();
                    _cycleStartedAt = Stopwatch.GetTimestamp();
                    var points = new List<(HeatSinkSlot Pcb, BoltPoint? Bolt, InspectionPointKind Kind)>();
                    foreach (var pcb in Enum.GetValues<HeatSinkSlot>().Where(Station.IsHeatSinkPresent))
                    {
                        var pcbBolts = _recipes.Current.Pcb.BoltPoints.Where(bolt => bolt.HeatSink == pcb).ToArray();
                        if (pcbBolts.Length == 0)
                            throw new InvalidOperationException(
                                UiText.Format($"{UiText.Get(pcb)} has no taught bolts. Complete bolt teaching before inspection."));
                        _recipes.Current.BoltInspection.GetHeightReference(pcb).Validate();
                        foreach (var bolt in pcbBolts)
                            bolt.GetHeightLimits(_recipes.Current.Pcb.GetBoltOrdinal(bolt.Id));
                        var fiducials = _recipes.Current.BoltInspection.GetFiducials(pcb);
                        if (_gantrySettings.CameraResolution is null)
                            throw new InvalidOperationException(UiText.Get("Set camera resolution"));
                        if (!fiducials.First.IsRegistered || !fiducials.Second.IsRegistered)
                            throw new InvalidOperationException(UiText.Get("Register both fiducials"));
                        points.Add((pcb, null, InspectionPointKind.Fiducials));
                        points.Add((pcb, null, InspectionPointKind.Photo));
                        if (!_gantrySettings.SkipBoltPhotos)
                        {
                            foreach (var bolt in pcbBolts)
                                points.Add((pcb, bolt, InspectionPointKind.Photo));
                        }
                        points.Add((pcb, null, InspectionPointKind.ReferencePlane));
                        foreach (var bolt in pcbBolts)
                            points.Add((pcb, bolt, InspectionPointKind.Height));
                    }
                    await PrepareMeasurementAsync(cancellationToken);
                    _runJob = Station.CurrentJob;
                    _runPoints = points.ToArray();
                    _inspectionOperation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Changed += CheckInspectionPosition;
                    CheckInspectionPosition();
                    NotifyChanged();
                    return true;
                case InspectionStationState.SeatingCarrier:
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    await SeatStationAsync(cancellationToken);
                    ClearCarrierSeatingRequest();
                    return true;
                case InspectionStationState.ReturningToWaitingPosition:
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    await MoveToWaitingPositionAsync(cancellationToken);
                    return true;
                case InspectionStationState.Disabled:
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    if (Station.CarrierSeated || IsAtInspectionPosition)
                        Station.Complete();
                    return false;
                case InspectionStationState.WaitingForConveyor:
                case InspectionStationState.Waiting when !Station.Completed:
                    // The incoming carrier must stop before seating or inspection can command XY.
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    return false;
                case InspectionStationState.Waiting:
                case InspectionStationState.TeachingRequired:
                    if (IsClear && !(_units.MainConveyor && Station.Completed && RouteToNg)
                            && Step is not InspectionStationState.Waiting
                            and not InspectionStationState.TeachingRequired
                            and not InspectionStationState.ReturningToWaitingPosition
                            and not InspectionStationState.CompletingInspection)
                    {
                        EnterStep(InspectionStationState.ReturningToWaitingPosition, workId: Station.CurrentJob.Id);
                        await MoveToWaitingPositionAsync(cancellationToken);
                    }
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    return false;
                case InspectionStationState.WaitingForShuttleDown:
                    EnterStep(state, workId: Station.CurrentJob.Id, waitingFor: $"shuttle Down; current={_ngConveyor.ShuttleLift}");
                    return false;
                case InspectionStationState.WaitingForBackupDown:
                    EnterStep(state, workId: Station.CurrentJob.Id, waitingFor: $"S3 backup Down; current={Station.BackupPlate}");
                    return false;
                case InspectionStationState.CompletingInspection:
                {
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    var token = operation?.Token ?? throw new InvalidOperationException(UiText.Get("No inspection work is selected."));
                    var job = _runJob!;
                    token.ThrowIfCancellationRequested();
                    Station.RequireCurrentJob(job);
                    if (!_units.MainConveyor || !HasNg)
                        await MoveToWaitingPositionAsync(token);
                    token.ThrowIfCancellationRequested();
                    var okCount = 0;
                    var ngCount = 0;
                    foreach (var point in _runPoints!)
                    {
                        if (point.Bolt is not null || point.Kind != InspectionPointKind.Photo)
                            continue;
                        var assembly = Station.GetAssembly(job, point.Pcb);
                        if (assembly.HeightReference is null || _runPoints.Any(target =>
                            target.Pcb == point.Pcb && target.Kind == InspectionPointKind.Height && target.Bolt is { } bolt
                            && !assembly.HeightResults.ContainsKey(bolt.Id)))
                            throw new InvalidOperationException(UiText.Get("Height measurement is incomplete"));
                        assembly.CompleteInspection();
                        switch (assembly.Result)
                        {
                            case AssemblyResult.Ok:
                                okCount++;
                                break;
                            case AssemblyResult.Ng:
                                ngCount++;
                                break;
                        }
                    }
                    var cycleTime = Stopwatch.GetElapsedTime(_cycleStartedAt);
                    await _recipes.RecordProductionAsync(okCount, ngCount);
                    Station.Complete(job, cycleTime);
                    ClearInspectionOperation();
                    return true;
                }
                case InspectionStationState.FindingFiducials:
                {
                    var job = _runJob ?? throw new InvalidOperationException(UiText.Get("Inspection has no active carrier job."));
                    var pcb = InspectionTarget.Pcb!.Value;
                    var token = _inspectionOperation!.Token;
                    Station.GetAssembly(job, pcb).ClearInspectionResults();
                    string? markName = null;
                    try
                    {
                        var alignment = await MeasureAlignmentAsync(pcb, token, name =>
                        {
                            markName = name;
                            EnterStep(state, $"{pcb.GetDescription()} / {name}", job.Id);
                        }, job.Id);
                        token.ThrowIfCancellationRequested();
                        Station.GetAssembly(job, pcb).RecordAlignment(alignment);
                    }
                    catch (FiducialDetectionException exception)
                    {
                        token.ThrowIfCancellationRequested();
                        var error = $"{markName}: {UiText.Get(exception)}";
                        Station.GetAssembly(job, pcb).RecordFiducialFailure(error, _gantrySettings.ExcludeFiducialFromNg);
                        _log?.LogWarning("Fiducial alignment failed for job {Job}/{Pcb}: {Error}. Continuing at taught coordinates; excluded from NG={Excluded}.",
                            job.Id, pcb, error, _gantrySettings.ExcludeFiducialFromNg);
                    }
                    _pointIndex++;
                    NotifyChanged();
                    return true;
                }
                case InspectionStationState.MeasuringHeight:
                {
                    var target = InspectionTarget;
                    var pcb = target.Pcb ?? throw new InvalidOperationException(UiText.Get("No inspection target is selected."));
                    var token = operation?.Token ?? throw new InvalidOperationException(UiText.Get("No inspection work is selected."));
                    var job = _runJob!;
                    var assembly = Station.GetAssembly(job, pcb);
                    if (target.Bolt is { } bolt)
                    {
                        var ordinal = _recipes.Current.Pcb.GetBoltOrdinal(bolt.Id);
                        EnterStep(state, $"{pcb.GetDescription()} / Bolt {ordinal}", job.Id);
                        var (minimum, maximum) = bolt.GetHeightLimits(ordinal);
                        var plane = assembly.HeightReference ?? throw new InvalidOperationException(UiText.Get("Height reference is missing"));
                        var position = assembly.Alignment?.Transform(bolt.InspectionPosition!) ?? bolt.InspectionPosition!;
                        var sample = await MeasureHeightAtAsync(position, token);
                        token.ThrowIfCancellationRequested();
                        Station.RequireCurrentJob(job);
                        var result = new BoltHeightResult(DateTimeOffset.Now, sample,
                            plane.HeightAt(sample.X, sample.Y), minimum, maximum);
                        assembly.RecordHeight(bolt.Id, result);
                        _log?.LogInformation("Height {Pcb}/{Bolt}: raw={Raw}, reference={Reference}, height={Height}, limits={Minimum}..{Maximum}, OK={Success}.",
                            pcb, bolt.Id, sample.Value, result.ReferenceHeight, result.Height, result.Minimum, result.Maximum, result.Success);
                    }
                    else
                    {
                        var plane = await MeasureReferencePlaneAsync(pcb, assembly.Alignment, token,
                            name => EnterStep(state, $"{pcb.GetDescription()} / {name}", job.Id));
                        token.ThrowIfCancellationRequested();
                        Station.RequireCurrentJob(job);
                        assembly.RecordHeightReference(plane);
                    }
                    _pointIndex++;
                    NotifyChanged();
                    return true;
                }
                case InspectionStationState.InspectingPoint:
                {
                    var target = InspectionTarget;
                    var pcb = target.Pcb ?? throw new InvalidOperationException(UiText.Get("No inspection target is selected."));
                    var bolt = target.Bolt;
                    var pointName = bolt is null ? "Data Matrix" : $"Bolt {_recipes.Current.Pcb.GetBoltOrdinal(bolt.Id)}";
                    EnterStep(state, $"{pcb.GetDescription()} / {pointName}", Station.CurrentJob.Id);
                    var token = operation?.Token ?? throw new InvalidOperationException(UiText.Get("No inspection work is selected."));
                    var job = _runJob!;
                    token.ThrowIfCancellationRequested();
                    var assembly = Station.GetAssembly(job, pcb);
                    var capture = bolt is null
                        ? await ReadBarcodeAsync(pcb, token, assembly.Alignment)
                        : await CaptureBoltAsync(bolt, token, assembly.Alignment);
                    token.ThrowIfCancellationRequested();
                    Station.RequireCurrentJob(job);
                    if (bolt is null)
                    {
                        assembly.IsDataMatrixNgExcluded = _gantrySettings.ExcludeDataMatrixFromNg;
                        assembly.PcbBarcode = capture.Barcode;
                    }
                    assembly.RecordInspectionCapture(capture);
                    _pointIndex++;
                    NotifyChanged();
                    return true;
                }
                default:
                    EnterStep(state, workId: Station.CurrentJob.Id);
                    throw new ArgumentOutOfRangeException(nameof(state));
            }
        }
        catch (OperationCanceledException) when (operation?.IsCancellationRequested == true
            && !cancellationToken.IsCancellationRequested)
        {
            throw new MotionInterlockException(
                UiText.Get("Inspection carrier feedback changed during inspection. Check the PCB presence and supports before restarting."));
        }
    }

    private void CheckInspectionPosition()
    {
        if (_inspectionOperation is not { } operation)
            return;
        lock (operation)
        {
            if (ReferenceEquals(operation, _inspectionOperation)
                && (!IsReadyToInspect || !ReferenceEquals(_runJob, Station.CurrentJob)
                    || _runPoints is { } points && Enum.GetValues<HeatSinkSlot>().Any(pcb =>
                        Station.IsHeatSinkPresent(pcb) != points.Any(point => point.Pcb == pcb))))
                operation.Cancel();
        }
    }

    private void ClearInspectionOperation()
    {
        Changed -= CheckInspectionPosition;
        if (_inspectionOperation is { } operation)
        {
            lock (operation)
            {
                _inspectionOperation = null;
                operation.Dispose();
            }
        }
        _runJob = null;
        _runPoints = null;
        _pointIndex = 0;
        NotifyChanged();
    }

    public async Task MoveToWaitingPositionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var position = _settings.WaitingPosition
            ?? throw new InvalidOperationException(UiText.Get("Record Inspection Waiting X/Y before moving to the inspection waiting position."));
        await MoveToAsync(position, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_waitingForShuttleDown)
        {
            _waitingForShuttleDown = false;
            NotifyChanged();
        }
    }

    internal async Task<bool> ExecuteTransferAsync(
        InspectionStationState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (state)
        {
            case InspectionStationState.PreparingTransfer:
                EnterStep(state, nameof(NgTransferDestination.Shuttle));
                // A closed gripper without pickup history may still hold a carrier after restart.
                if (!IsTransferPending && Gripper != NgTransferGripperState.Open)
                    throw new InvalidOperationException(UiText.Get("Support the carrier, then open the NG gripper."));
                if (!IsRaised)
                    await SetLiftUpAsync(true, cancellationToken);
                break;
            case InspectionStationState.PickingCarrier:
            {
                EnterStep(state, nameof(NgTransferDestination.Shuttle));
                if (IsTransferPending)
                    throw new InvalidOperationException(UiText.Get("Finish the pending NG transfer before picking another carrier."));
                await SetLiftUpAsync(true, cancellationToken);
                await SetGripperOpenAsync(true, cancellationToken);
                // Seating already positioned XY before raising S3. Never move over the raised plate.
                if (IsPickupPositioningRequired || !IsProbeRetracted || !MotionServiceBase.IsReadyAndStopped(_motion))
                    throw new MotionInterlockException(UiText.Get("Check the S3 pickup position and raise the LVDT."));
                if (!IsSupportReady(NgTransferDestination.Station) || !Station.CarrierPresent)
                    return false;
                await SetLiftUpAsync(false, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                // Descent can outlive the source's support or carrier feedback.
                if (!IsSupportReady(NgTransferDestination.Station) || !Station.CarrierPresent)
                    return false;
                IsTransferPending = true;
                _ngPickupJob = null;
                await SetGripperOpenAsync(false, cancellationToken);
                await SetLiftUpAsync(true, cancellationToken);
                // The raised pickup now supports the carrier; lower S3 before travelling to the shuttle.
                await Station.SetBackupPlateUpAsync(false, cancellationToken);
                break;
            }
            case InspectionStationState.PlacingCarrier:
            {
                EnterStep(state, nameof(NgTransferDestination.Shuttle));
                using var carrying = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                void CheckGrip()
                {
                    if (!IsTransferPending || Gripper != NgTransferGripperState.Closed)
                        OperationCancellation.CancelIfNotDisposed(carrying);
                }
                Changed += CheckGrip;
                try
                {
                    CheckGrip();
                    carrying.Token.ThrowIfCancellationRequested();
                    // A stopped, lowered release is not resumed by guessing its XY location.
                    if (!IsRaised)
                        throw new InvalidOperationException(UiText.Get("Raise the gripped NG carrier before transferring it."));
                    await MoveToAsync(_settings.ShuttlePlacePosition, cancellationToken: carrying.Token);
                    carrying.Token.ThrowIfCancellationRequested();
                    // Keep the closed gripper while waiting for the receiving support.
                    while (!IsSupportReady(NgTransferDestination.Shuttle))
                    {
                        EnterStep(InspectionStationState.WaitingForDestination, nameof(NgTransferDestination.Shuttle));
                        await WaitForChangeAsync(carrying.Token);
                    }
                    EnterStep(state, nameof(NgTransferDestination.Shuttle));
                    await SetLiftUpAsync(false, carrying.Token);
                    carrying.Token.ThrowIfCancellationRequested();
                    if (!IsSupportReady(NgTransferDestination.Shuttle) || Lift != StationCylinderState.Down
                        || !Io.GetInput(InputIo.NgShuttleCarrierDetected))
                        throw new InvalidOperationException(UiText.Get("Confirm the destination supports the pending NG carrier before releasing it."));
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException(UiText.Get("NG transfer lost confirmed grip while carrying or lowering the carrier."));
                }
                finally
                {
                    Changed -= CheckGrip;
                }

                _waitingForShuttleDown = true;
                await SetGripperOpenAsync(true, cancellationToken);
                await Io.WaitForInputAsync(InputIo.NgShuttleCarrierDetected, true, cancellationToken, requireCurrent: true);
                await SetLiftUpAsync(true, cancellationToken);
                break;
            }
            case InspectionStationState.WaitingForDestination:
                EnterStep(state, nameof(NgTransferDestination.Shuttle), waitingFor:
                    $"source support={IsSupportReady(NgTransferDestination.Station)}, "
                        + $"destination support={IsSupportReady(NgTransferDestination.Shuttle)}, destination occupied={Io.GetInput(InputIo.NgShuttleCarrierDetected)}, "
                        + $"shuttle={_ngConveyor.ShuttleLift}, receive={_ngConveyor.IsReceiveAllowed}, "
                        + $"pickup={Lift}, gripper={Gripper}, pending={IsTransferPending}");
                return false;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, UiText.Get("Unsupported inspection transfer step."));
        }
        return true;
    }

    public async Task LowerCarrierOntoBeltAsync(bool raiseStopper, CancellationToken cancellationToken)
    {
        if (Io.GetOutput(OutputIo.MainConveyorRun) || !Station.CarrierPresent || !IsClear)
            throw new MotionInterlockException(UiText.Get("Check the stopped conveyor, S3 carrier and raised pickup."));
        if (raiseStopper)
        {
            await Station.SetStopperUpAsync(true, cancellationToken);
            if (Io.GetOutput(OutputIo.MainConveyorRun) || Station.Stopper != StationCylinderState.Up || !Station.CarrierPresent)
                throw new MotionInterlockException(UiText.Get("Confirm the conveyor is stopped and the S3 stopper is up before lowering the backup."));
        }
        await Station.SetBackupPlateUpAsync(false, cancellationToken);
    }

    public async Task SeatStationAsync(CancellationToken cancellationToken)
    {
        var job = Station.CurrentJob;
        _ngPickupJob = null;
        var forPickup = _units.Inspection && Station.Completed && HasNg;
        var position = forPickup ? _settings.CarrierPickupPosition : _settings.WaitingPosition;
        if (position is null)
            throw new InvalidOperationException(forPickup
                ? UiText.Get("Record Carrier Pickup (S3) X/Y before raising the inspection backup plate.")
                : UiText.Get("Record Inspection Waiting X/Y before moving to the inspection waiting position."));
        void CheckSeatingInterlocks()
        {
            cancellationToken.ThrowIfCancellationRequested();
            Station.RequireCurrentJob(job);
            if (Io.GetOutput(OutputIo.MainConveyorRun) || !Station.CarrierPresent || !IsClear || Gripper != NgTransferGripperState.Open)
                throw new MotionInterlockException(UiText.Get("Check the stopped conveyor, S3 carrier and raised pickup."));
            if (!IsProbeRetracted || !MotionServiceBase.IsReadyAndStopped(_motion))
                throw new MotionInterlockException(UiText.Get("Stop inspection XY and raise the LVDT before lifting the S3 backup."));
        }

        CheckSeatingInterlocks();
        if (!IsBackupLowered)
            await LowerCarrierOntoBeltAsync(raiseStopper: true, cancellationToken);
        await MoveToAsync(position, cancellationToken: cancellationToken);
        CheckSeatingInterlocks();
        await Station.SeatAsync(cancellationToken);
        if (forPickup)
            _ngPickupJob = job;
    }

    private bool IsSupportReady(NgTransferDestination location)
    {
        return location == NgTransferDestination.Station
            ? Station.BackupPlate == StationCylinderState.Up
                && Station.Stopper == StationCylinderState.Down
            : Io.GetInput(InputIo.NgShuttleUp) && !Io.GetInput(InputIo.NgShuttleDown);
    }

    public Task SetLiftUpAsync(bool up, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!up && !MotionServiceBase.IsReadyAndStopped(_motion))
            throw new MotionInterlockException(UiText.Get("Stop inspection XY before operating the NG pickup, LVDT or S3 backup"));
        if (up && IsTransferPending && Gripper != NgTransferGripperState.Closed)
            throw new MotionInterlockException(UiText.Get("Confirm the NG gripper is closed before raising the pending transfer."));
        return Io.SetOutputAndWaitAsync(OutputIo.NgCarrierPickupDown, !up, cancellationToken);
    }

    public async Task SetGripperOpenAsync(bool open, CancellationToken cancellationToken = default)
    {
        await Io.SetOutputAndWaitAsync(OutputIo.NgCarrierGripperClose, !open, cancellationToken);
        if (open && Gripper == NgTransferGripperState.Open)
            IsTransferPending = false;
    }

    public async Task<bool> HomeAxisAsync(MotionAxis axis, CancellationToken cancellationToken = default)
    {
        EnsureCanMove(cancellationToken);
        return await _motion.HomeAsync(axis, _gantrySettings.Motion.Home(axis).SearchSpeed, cancellationToken);
    }

    public async Task<bool> HomeHorizontalAsync(CancellationToken cancellationToken = default)
    {
        EnsureCanMove(cancellationToken);
        return await _motion.HomeHorizontalAsync(_gantrySettings.Motion.HorizontalHome.SearchSpeed, cancellationToken);
    }

    public async Task MoveToCarrierAsync(
        NgTransferDestination source,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var position = (source == NgTransferDestination.Station
            ? _settings.CarrierPickupPosition : _settings.ShuttlePlacePosition)
            ?? throw new InvalidOperationException(UiText.Get("Record Carrier Pickup (S3) X/Y before moving to a carrier."));
        await MoveToAsync(position, cancellationToken: cancellationToken);
    }

    public Task MoveToAsync(
        AxisPosition position,
        double? velocity = null,
        CancellationToken cancellationToken = default)
    {
        EnsureCanMove(cancellationToken);
        if (IsRunning && ActivePcb is null)
            _log?.LogInformation("Inspection XY move: step={Step}, target=({X:F3}, {Y:F3}) mm, S3 carrier={Present}.",
                Step, position.X, position.Y, Station.CarrierPresent);
        return _motion.MoveToXYAsync(
            position.X, position.Y, velocity ?? _gantrySettings.Motion.HorizontalSpeed, cancellationToken);
    }

    public Task MoveAxisAsync(
        MotionAxis axis,
        double position,
        double velocity,
        CancellationToken cancellationToken = default)
    {
        EnsureCanMove(cancellationToken);
        return _motion.MoveAxisAsync(axis, position, velocity, cancellationToken);
    }

    public Task JogAsync(MotionAxis axis, double velocity, CancellationToken cancellationToken = default)
    {
        EnsureCanMove(cancellationToken);
        return _motion.JogAsync(axis, velocity, cancellationToken);
    }

    private void EnsureCanMove(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsProbeRetracted)
            throw new MotionInterlockException(UiText.Get("Raise the inspection probe before XY movement"));
        if (!IsBackupLowered)
            throw new MotionInterlockException(UiText.Get("Lower the S3 backup before XY movement"));
        if (!IsRaised)
            throw new MotionInterlockException(UiText.Get("Raise the NG pickup and turn off its down output before XY movement"));
        if (_waitingForShuttleDown && _ngConveyor.ShuttleLift != StationCylinderState.Down)
        {
            throw new MotionInterlockException(UiText.Get("Wait for the NG shuttle to finish lowering after carrier release before inspection XY movement."));
        }
    }

    public event Action? LiveViewChanged;

    public async Task<PcbAlignment> MeasureAlignmentAsync(HeatSinkSlot pcb, CancellationToken cancellationToken, Action<string> reportPoint,
        long? jobId = null)
    {
        var marks = _recipes.Current.BoltInspection.GetFiducials(pcb);
        var operation = jobId is { } id ? $"job {id}" : "teaching alignment";
        var context = $"{operation}/{_recipes.Current.Name}/{pcb}";
        reportPoint(UiText.Get("Fiducial 1"));
        var first = await FindFiducialAsync(marks.First, cancellationToken, $"{context}/1");
        reportPoint(UiText.Get("Fiducial 2"));
        var second = await FindFiducialAsync(marks.Second, cancellationToken, $"{context}/2");
        var alignment = FiducialDetector.GetAlignment(first, second);
        var offset = alignment.MidpointOffsetMm;
        _log?.LogInformation("Fiducial alignment {Context}: midpoint delta=({Dx:F3}, {Dy:F3}) mm, rotation={Angle:F4} deg.",
            context, offset.X, offset.Y, alignment.AngleDegrees);
        return alignment;
    }

    public async Task<FiducialObservation> FindFiducialAsync(FiducialMark mark, CancellationToken cancellationToken, string context = "inspection")
    {
        var target = _gantrySettings.GetFiducialPosition(mark)
            ?? throw new InvalidOperationException(UiText.Get("Register both fiducials"));
        var lightLevel = mark.LightLevel ?? _recipes.Current.BoltInspection.LightLevel;
        _log?.LogInformation("Fiducial move {Context}: taught XY=({X:F3}, {Y:F3}) mm, light={Light}.", context, target.X, target.Y, lightLevel);
        await MoveToAsync(target, cancellationToken: cancellationToken);
        var captured = await CaptureCarrierImageAsync(cancellationToken, lightLevel, keepLiveView: false);
        var image = captured.Frame;
        var (detection, _) = await Task.Run(() => DetectFiducial(captured, mark, _gantrySettings.CameraResolution, context), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var measured = _gantrySettings.ToMachinePosition(captured.Center, detection.Center, image.Width, image.Height);
        _log?.LogInformation("Fiducial position {Context}: measured XY=({X:F3}, {Y:F3}) mm, delta from taught=({Dx:F3}, {Dy:F3}) mm.",
            context, measured.X, measured.Y, measured.X - target.X, measured.Y - target.Y);
        return new(new(target.X, target.Y), measured, detection.ShapeError, detection.MatchScore);
    }

    public (FiducialDetection Detection, Point2D OffsetMm) DetectFiducial(
        CarrierImage captured, FiducialMark mark, double? resolution, string context, bool learnContour = false)
    {
        var image = captured.Frame;
        _log?.LogInformation("Fiducial capture {Context}: camera XY=({X:F3}, {Y:F3}) mm, frame={Width}x{Height} px, resolution={Resolution} mm/px, "
            + "search={Search} px, threshold={Threshold}, white={White}, learn={Learn}, reference diameter={Diameter} mm, tolerance={Tolerance}%, min score={MinScore}, max shape error={MaxError}.",
            context, captured.Center.X, captured.Center.Y, image.Width, image.Height, resolution,
            mark.SearchSizePixels, mark.Threshold, mark.WhiteMark, learnContour, mark.ReferenceDiameterMm, mark.SizeTolerancePercent,
            mark.MinimumMatchScore, mark.MaximumShapeError);
        FiducialDetection detection;
        try
        {
            detection = FiducialDetector.Detect(image, mark, resolution, learnContour);
        }
        catch (FiducialDetectionException exception)
        {
            _log?.LogWarning("Fiducial rejected {Context}: {Reason}", context, exception.Message);
            throw;
        }
        var offset = _gantrySettings.GetImageCenterOffsetMm(detection.Center, image.Width, image.Height);
        _log?.LogInformation("Fiducial detected {Context}: center=({X:F3}, {Y:F3}) px, image-center delta=({Dx:F3}, {Dy:F3}) mm, "
            + "diameter={Diameter:F3} mm, circularity={Circularity:F3}, score={Score:F2}, shape error={ShapeError:F5}.",
            context, detection.Center.X, detection.Center.Y, offset.X, offset.Y, detection.RadiusPixels * 2 * resolution,
            detection.Circularity, detection.MatchScore, learnContour ? (double?)null : detection.ShapeError);
        return (detection, offset);
    }

    public async Task PrepareMeasurementAsync(CancellationToken cancellationToken)
    {
        // Unassigned I/O must fail before XY movement or a measurement request.
        _ = Io.GetInput(InputIo.InspectionProbeUp);
        _ = Io.GetInput(InputIo.InspectionProbeDown);
        _ = Io.GetOutput(OutputIo.InspectionProbeDown);
        if (!_measurement.IsOpen
            || !string.Equals(_measurement.PortName, _measurementSettings.PortName, StringComparison.OrdinalIgnoreCase)
            || _measurement.BaudRate is { } baud && baud != _measurementSettings.BaudRate)
        {
            await Task.Run(() =>
            {
                _measurement.Close();
                _measurement.Open(_measurementSettings.PortName, _measurementSettings.BaudRate);
            }, cancellationToken);
        }
        _measurement.ResponseTimeout = TimeSpan.FromMilliseconds(_measurementSettings.ResponseTimeoutMilliseconds);
        _measurement.CommandFormat = _measurementSettings.CommandFormat;
        await Io.SetOutputAndWaitAsync(OutputIo.InspectionProbeDown, false, cancellationToken);
    }

    public async Task<HeightReferencePlane> MeasureReferencePlaneAsync(HeatSinkSlot pcb, PcbAlignment? alignment,
        CancellationToken cancellationToken, Action<string> reportPoint)
    {
        var reference = _recipes.Current.BoltInspection.GetHeightReference(pcb);
        Task<HeightSample> MeasurePoint(string name, AxisPosition position)
        {
            reportPoint(UiText.Get(name));
            return MeasureHeightAtAsync(alignment?.Transform(position) ?? position, cancellationToken);
        }
        var first = await MeasurePoint("Height reference 1", reference.Point1!);
        var second = await MeasurePoint("Height reference 2", reference.Point2!);
        var third = await MeasurePoint("Height reference 3", reference.Point3!);
        return new(DateTimeOffset.Now, first, second, third);
    }

    public async Task<HeightSample> MeasureHeightAtAsync(AxisPosition cameraPosition, CancellationToken cancellationToken,
        Action<HeightSample>? readingsReceived = null)
    {
        var position = new AxisPosition
        {
            X = cameraPosition.X + _gantrySettings.ProbeOffsetX,
            Y = cameraPosition.Y + _gantrySettings.ProbeOffsetY,
        };
        var readings = new ProbeReading[_recipes.Current.BoltInspection.HeightMeasurementCount];
        var repeatDelay = _measurementSettings.RepeatDelayMilliseconds;
        await MoveToAsync(position, cancellationToken: cancellationToken);
        decimal total = 0;
        try
        {
            await Io.SetOutputAndWaitAsync(OutputIo.InspectionProbeDown, true, cancellationToken);
            var contact = Stopwatch.GetTimestamp();
            for (var index = 0; index < readings.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (index > 0 && repeatDelay > 0)
                    await Task.Delay(repeatDelay, cancellationToken);
                var result = await _measurement.MeasureAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Measurements.Count != 1)
                    throw new InvalidOperationException(UiText.Get("ML-CP must return one height value"));
                if (!Io.GetInput(InputIo.InspectionProbeDown) || Io.GetInput(InputIo.InspectionProbeUp))
                    throw new MotionInterlockException(UiText.Get("LVDT contact lost during measurement"));
                var value = result.Measurements[0].Value;
                readings[index] = new(Stopwatch.GetElapsedTime(contact).TotalSeconds, (double)value);
                total += value;
                readingsReceived?.Invoke(new(position.X, position.Y, (double)(total / (index + 1))) { Readings = readings[..(index + 1)] });
            }
        }
        finally
        {
            // A cancelled measurement still owns the probe until retraction feedback or the I/O timeout.
            await Io.SetOutputAndWaitAsync(OutputIo.InspectionProbeDown, false, CancellationToken.None);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(position.X, position.Y, (double)(total / readings.Length)) { Readings = readings };
    }

    public event Action<ImageFrame, HeatSinkSlot, Guid?>? InspectionCaptured;

    // Once per completed carrier, counted by individual PCB verdicts.

    public event Action<ImageFrame>? FrameReady
    {
        add => _camera.FrameReady += value;
        remove => _camera.FrameReady -= value;
    }

    public bool IsLiveView => _camera.IsLiveView;

    public Exception? LiveViewError
    {
        get;
        private set
        {
            field = value;
            LiveViewChanged?.Invoke();
        }
    }

    public async Task InitializeVisionAsync(CancellationToken cancellationToken = default)
    {
        await _visionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                // Restore each connection; camera initialization leaves acquisition stopped.
                Exception? failure = null;
                try
                {
                    _camera.Initialize();
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                try
                {
                    _light.Initialize();
                    _light.TurnOffAll();
                    _lightChannel = null;
                }
                catch (Exception exception)
                {
                    failure = failure is null ? exception : new AggregateException(failure, exception);
                }

                LiveViewError = failure;
                if (failure is not null)
                    ExceptionDispatchInfo.Throw(failure);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _visionGate.Release();
        }
    }

    public bool HasBarcodeRegion(HeatSinkSlot pcb)
    {
        var size = _camera.FrameSize;
        return _recipes.Current.FindInspectionImage(pcb, boltId: null) is { Center: not null, Region: { } region }
            && region.IsInside(size.Width, size.Height);
    }

    public CarrierImageTile GetBarcodeFov(HeatSinkSlot pcb)
    {
        var fov = _recipes.Current.CarrierImages.SingleOrDefault(item => item.IsForTarget(pcb, boltId: null));
        if (fov is null)
            throw new InvalidOperationException(UiText.Format($"Record a position for {UiText.Get(pcb)} Data Matrix."));
        return fov;
    }

    public Task MoveToBarcodeAsync(HeatSinkSlot pcb, CancellationToken cancellationToken = default, PcbAlignment? alignment = null)
    {
        var position = _recipes.Current.GetInspectionPosition(GetBarcodeFov(pcb));
        return MoveToAsync(alignment?.Transform(position) ?? position, cancellationToken: cancellationToken);
    }

    public async Task<ImageFrame> CaptureCurrentAsync(
        CancellationToken cancellationToken = default,
        bool keepLiveView = false,
        int? lightLevel = null)
    {
        await _visionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var frame = await CaptureWithLightAsync(lightLevel, cancellationToken, keepLiveView).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return frame;
        }
        finally
        {
            _visionGate.Release();
        }
    }

    internal async Task<InspectionCapture> ReadBarcodeAsync(HeatSinkSlot pcb, CancellationToken cancellationToken, PcbAlignment? alignment = null)
    {
        if (!HasBarcodeRegion(pcb))
            throw new InvalidOperationException(UiText.Format($"Teach a FOV and ROI for {UiText.Get(pcb)} Data Matrix."));
        var fov = GetBarcodeFov(pcb);
        await MoveToBarcodeAsync(pcb, cancellationToken, alignment);
        var image = await CaptureCurrentAsync(cancellationToken,
            lightLevel: _recipes.Current.BoltInspection.GetDataMatrix(pcb).LightLevel
                ?? _recipes.Current.BoltInspection.LightLevel);
        var capturedAt = DateTimeOffset.Now;
        InspectionCaptured?.Invoke(image, pcb, null);
        return await Task.Run(() =>
        {
            var region = fov.Region!;
            var decoder = _recipes.Current.BoltInspection.GetDataMatrix(pcb);
            _log?.LogInformation(
                "Data Matrix inspection: recipe={Recipe}, PCB={Pcb}, thresholds={Minimum}..{Maximum}, step={Step}, dilation radius={Radius}, ROI={Region}.",
                _recipes.Current.Name, pcb, decoder.ThresholdMinimum, decoder.ThresholdMaximum,
                decoder.ThresholdStep, decoder.DilationRadius, region);
            var result = DataMatrixReader.Read(image, region, decoder, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _log?.LogInformation(
                "Data Matrix result: PCB={Pcb}, read={Read}, threshold={Threshold}, dilated={Dilated}.",
                pcb, !string.IsNullOrEmpty(result.Text), result.Threshold, result.Dilated);
            return new InspectionCapture(null, capturedAt, image, region, !string.IsNullOrEmpty(result.Text),
                Barcode: result.Text, Threshold: result.Threshold, Dilated: result.Dilated);
        }, cancellationToken);
    }

    public Task MoveToBoltAsync(BoltPoint point, CancellationToken cancellationToken = default, PcbAlignment? alignment = null)
    {
        var position = point.InspectionPosition ?? throw new InvalidOperationException(
            UiText.Format($"Record an inspection position for {UiText.Get(point.HeatSink)} bolt {point.Id}."));
        return MoveToAsync(alignment?.Transform(position) ?? position, cancellationToken: cancellationToken);
    }

    private async Task<ImageFrame> CaptureWithLightAsync(
        int? lightLevel, CancellationToken cancellationToken, bool keepLiveView = false)
    {
        keepLiveView = keepLiveView && _camera.IsLiveView;
        if (!keepLiveView)
            await Task.Run(StopLiveView, cancellationToken).ConfigureAwait(false);
        var channel = keepLiveView
            ? _lightChannel ?? _lightingSettings.InspectionChannel
            : _lightingSettings.InspectionChannel;
        Exception? failure = null;
        try
        {
            await Task.Run(() => TurnLightOn(channel, lightLevel), cancellationToken).ConfigureAwait(false);
            await Task.Delay(_lightingSettings.StabilizationDelayMilliseconds, cancellationToken).ConfigureAwait(false);
            return await _camera.CaptureAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (!keepLiveView)
                await Task.Run(() => TurnLightOff(channel, failure)).ConfigureAwait(false);
        }
    }

    internal async Task<InspectionCapture> CaptureBoltAsync(BoltPoint point, CancellationToken cancellationToken = default, PcbAlignment? alignment = null)
    {
        await MoveToBoltAsync(point, cancellationToken, alignment).ConfigureAwait(false);
        var image = await CaptureCurrentAsync(cancellationToken,
            lightLevel: point.LightLevel ?? _recipes.Current.BoltInspection.LightLevel).ConfigureAwait(false);
        var capturedAt = DateTimeOffset.Now;
        InspectionCaptured?.Invoke(image, point.HeatSink, point.Id);
        return new(point.Id, capturedAt, image, null, null);
    }

    public async Task<CarrierImage> CaptureCarrierImageAsync(
        CancellationToken cancellationToken = default,
        int? lightLevel = null, bool keepLiveView = true)
    {
        await _visionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var image = await Task.Run(
                async () =>
                {
                    if (_motion.IsMoving
                        || !_motion.GetAxisState(MotionAxis.X).InPosition
                        || !_motion.GetAxisState(MotionAxis.Y).InPosition)
                        throw new InvalidOperationException(UiText.Get("Stop jogging before adding a map image."));

                    var position = _motion.Position;
                    var center = new AxisPosition { X = position.X, Y = position.Y };
                    var frame = await CaptureWithLightAsync(lightLevel, cancellationToken, keepLiveView).ConfigureAwait(false);
                    return new CarrierImage(center, frame);
                },
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return image;
        }
        finally
        {
            _visionGate.Release();
        }
    }

    public async Task StartLiveViewAsync(CancellationToken cancellationToken = default, int? lightLevel = null)
    {
        await _visionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() => StartLiveView(lightLevel, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var cancelled = exception is OperationCanceledException
                && cancellationToken.IsCancellationRequested;
            LiveViewError = cancelled ? null : exception;
            throw;
        }
        finally
        {
            _visionGate.Release();
        }
    }

    private void StartLiveView(int? lightLevel, CancellationToken cancellationToken)
    {
        StopLiveView();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            TurnLightOn(_lightingSettings.InspectionChannel, lightLevel);
            cancellationToken.ThrowIfCancellationRequested();
            _camera.StartLiveView();
            cancellationToken.ThrowIfCancellationRequested();
            if (LiveViewError is { } failure)
                ExceptionDispatchInfo.Throw(failure);
            LiveViewChanged?.Invoke();
        }
        catch (Exception failure)
        {
            try
            {
                StopLiveView();
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(failure, cleanupFailure);
            }
            throw;
        }
    }

    public async Task ApplyLiveLightAsync(int? lightLevel, CancellationToken cancellationToken = default)
    {
        await _visionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLiveView && _lightChannel is { } channel)
                await Task.Run(() => TurnLightOn(channel, lightLevel), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _visionGate.Release();
        }
    }

    public async Task StopLiveViewAsync()
    {
        await _visionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(StopLiveView).ConfigureAwait(false);
        }
        finally
        {
            _visionGate.Release();
        }
    }

    private void StopLiveView()
    {
        Exception? failure = null;
        try
        {
            _camera.StopLiveView();
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        try
        {
            if (_lightChannel is { } channel)
                TurnLightOff(channel, failure);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        LiveViewError = failure;
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private void OnCameraLiveViewFailed(Exception failure)
    {
        // The driver has stopped acquisition. Finish cleanup on the receive thread;
        // the next camera operation joins that thread before touching the light.
        try
        {
            if (_lightChannel is { } channel)
                TurnLightOff(channel, failure);
        }
        catch (Exception cleanupFailure)
        {
            failure = cleanupFailure;
        }
        LiveViewError = failure;
        _log?.LogError(failure, "Inspection live view failed.");
    }

    private void TurnLightOff(int channel, Exception? failure)
    {
        try
        {
            _light.TurnOff(channel);
            _lightChannel = null;
        }
        catch (Exception cleanupFailure) when (failure is not null)
        {
            throw new AggregateException(failure, cleanupFailure);
        }
    }

    private void TurnLightOn(int channel, int? lightLevel)
    {
        _light.Initialize();
        _lightChannel = channel;
        _light.SetLevel(channel, lightLevel ?? _recipes.Current.BoltInspection.LightLevel);
        _light.TurnOn(channel);
    }
}
