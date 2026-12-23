using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using IBTM.BackupPlate;
using IBTM.BoltFeeder;
using IBTM.Core;
using IBTM.Device;
using IBTM.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IBTM.BoltFastening;

public sealed class BoltFasteningStation : AutoUnit
{
    private const ushort TorqueLimitError = 335;
    private readonly BoltFeederUnit _feeder;
    private readonly IXyMotion _motion;
    private readonly BoltFasteningSettings _settings;
    private readonly RecipeManager _recipes;
    private readonly UnitSettings _units;
    private readonly ILogger<BoltFasteningStation>? _log;
    private HeatSinkSlot[]? _runTargets;
    // Selected work belongs only to this run; STOP discards it.
    private (BoltPoint Bolt, BoltFasteningStage Stage)[]? _runBolts;
    private int _boltIndex;
    // Selection history for this carrier run; controller feedback remains in the head.
    private BoltFasteningStage? _presetStage;
    private long _cycleStartedAt;
    private BackupPlateStation.Job? _runJob;
    private CancellationTokenSource? _carrierOperation;
    // A supply operation for the next selected bolt, owned only by the current carrier run.
    private (Guid BoltId, CancellationTokenSource Cancellation, Task Completion)? _shootingFeed;

    public BoltFasteningStation(
        [FromKeyedServices(FasteningHead.Shooting)] IBoltHead shootingHead,
        [FromKeyedServices(FasteningHead.Pickup)] IBoltHead pickupHead,
        IIoService io,
        [FromKeyedServices(MotionGroup.BoltFastening)] IXyMotion motion,
        [FromKeyedServices(MotionGroup.BoltFastening)] MotionStatus motionStatus,
        BoltFasteningSettings settings,
        [FromKeyedServices(MotionGroup.BoltFastening)] BackupPlateStation station,
        RecipeManager recipes,
        UnitSettings units,
        BoltFeederUnit feeder,
        ILogger<BoltFasteningStation>? log = null)
        : base(io, [
            InputIo.PickupHeadVacuumDetected,
            InputIo.ShootingHeadVacuumDetected,
            InputIo.ShootingTubeBoltDetected,
            InputIo.PickupHeadUp,
            InputIo.PickupHeadDown,
            InputIo.ShootingHeadUp,
            InputIo.ShootingHeadDown,
            InputIo.PickupTableUp,
            InputIo.PickupTableDown,
            InputIo.ShootingEscapeForward,
            InputIo.ShootingEscapeBackward,
        ])
    {
        ShootingHead = shootingHead;
        PickupHead = pickupHead;
        _feeder = feeder;
        _motion = motion;
        _settings = settings;
        Station = station;
        _recipes = recipes;
        _units = units;
        _log = log;
        Motion = motionStatus;
        station.Changed += NotifyChanged;
    }

    public IBoltHead ShootingHead { get; }

    public IBoltHead PickupHead { get; }

    public BackupPlateStation Station { get; }

    // Recorded NG/dry-run results count as finished work, not as a passing verdict.
    public bool IsFasteningRecorded
    {
        get
        {
            var targets = Enum.GetValues<HeatSinkSlot>().Where(Station.IsHeatSinkPresent).ToArray();
            if (targets.Length == 0)
                return false;
            foreach (var heatSink in targets)
            {
                var bolts = _recipes.Current.Pcb.BoltPoints.Where(bolt => bolt.HeatSink == heatSink).ToArray();
                var assembly = Station.Assemblies.FirstOrDefault(item => item.HeatSink == heatSink);
                if (bolts.Length == 0 || assembly is null
                    || bolts.Any(bolt => (assembly.ShootingBoltResults.GetValueOrDefault(bolt.Id)
                        ?? assembly.PickupBoltResults.GetValueOrDefault(bolt.Id)) is not { IsComplete: true }))
                    return false;
            }
            return true;
        }
    }

    public MotionStatus Motion { get; }

    public StationCylinderState PickupHeadPosition
    {
        get
        {
            switch ((Io.GetInput(InputIo.PickupHeadUp), Io.GetInput(InputIo.PickupHeadDown)))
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

    public StationCylinderState ShootingHeadPosition
    {
        get
        {
            switch ((Io.GetInput(InputIo.ShootingHeadUp), Io.GetInput(InputIo.ShootingHeadDown)))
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

    public StationCylinderState PickupTablePosition
    {
        get
        {
            switch ((Io.GetInput(InputIo.PickupTableUp), Io.GetInput(InputIo.PickupTableDown)))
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

    private bool IsPickupTravelActive { get; set; }

    public bool IsHorizontalMoveAllowed
    {
        get
        {
            return (PickupHeadPosition, ShootingHeadPosition) switch
            {
                (StationCylinderState.Up, StationCylinderState.Up) => true,
                (StationCylinderState.Down, StationCylinderState.Up) =>
                    IsPickupTravelActive && PickupTablePosition == StationCylinderState.Down,
                _ => false,
            };
        }
    }

    public BoltPoint? ActiveBolt
    {
        get
        {
            var index = _boltIndex;
            return _runBolts is { } bolts && index < bolts.Length ? bolts[index].Bolt : null;
        }
    }

    public BoltFasteningStage? ActiveStage
    {
        get
        {
            var index = _boltIndex;
            return _runBolts is { } bolts && index < bolts.Length ? bolts[index].Stage : null;
        }
    }

    private AxisPosition? StandbyPosition
    {
        get
        {
            if (_settings.FirstFasteningHead == FasteningHead.Pickup)
                return _settings.PickupPosition is { } feeder ? new() { X = feeder.X, Y = feeder.Y, Z = 0 } : null;

            var bolt = _recipes.Current.Pcb.GetFasteningPoints(FasteningHead.Shooting)
                .FirstOrDefault(bolt => bolt.Head == FasteningHead.Shooting);
            if (bolt is not { IsFasteningPositionDefined: true })
                return null;
            return new() { X = bolt.FasteningX!.Value, Y = bolt.FasteningY!.Value, Z = _settings.SafeZ };
        }
    }

    public async Task MoveToStandbyAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var position = StandbyPosition
            ?? throw new InvalidOperationException(UiText.Get(_settings.FirstFasteningHead == FasteningHead.Pickup
                ? "Teach the pickup feeder position before moving." : "Teach the first shooting bolt before moving Fastening to standby."));
        await SetVacuumAsync(FasteningHead.Pickup, false, cancellationToken);
        await RetractForStartupAsync(cancellationToken);
        EnsureCanMoveHorizontal(cancellationToken);
        await _motion.MoveToXYAsync(position.X, position.Y, _settings.Motion.HorizontalSpeed, cancellationToken);
        if (position.Z != 0)
            await MoveZAsync(position.Z, cancellationToken);
    }

    private async Task RetractForStartupAsync(CancellationToken cancellationToken)
    {
        await SetVacuumAsync(FasteningHead.Shooting, false, cancellationToken);
        await Io.WaitForInputAsync(InputIo.ShootingHeadVacuumDetected, false, cancellationToken, requireCurrent: true);
        await RaiseCylindersAsync(cancellationToken);
        await MoveZAsync(0, cancellationToken);
        await Io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
    }

    public async Task RunAsync(
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<Guid>? selectedBolts = null,
        Action<BoltPoint, BoltResult>? resultReceived = null,
        bool continueAfterSelection = false)
    {
        if (cancellationToken.IsCancellationRequested)
            return;
        if (_units.BoltFastening && Station.Assemblies.Any(assembly => assembly.IsFasteningInterrupted))
            throw new InvalidOperationException(UiText.Get("Remove interrupted bolts and confirm rework before starting."));
        var resumeJob = selectedBolts is null ? null : Station.CurrentJob;
        if (selectedBolts is not null)
        {
            var bolts = _recipes.Current.Pcb.BoltPoints.Where(bolt => selectedBolts.Contains(bolt.Id)).ToArray();
            if (!_units.BoltFastening
                || selectedBolts.Count == 0 && (!IsFasteningRecorded || Station.Completed)
                || bolts.Length != selectedBolts.Distinct().Count())
                throw new InvalidOperationException(UiText.Get("Select current recipe bolts to resume fastening."));
            if (!Station.CarrierSeated || bolts.Any(bolt => !Station.IsHeatSinkPresent(bolt.HeatSink)))
                throw new InvalidOperationException(UiText.Get("Seat the carrier and load every selected PCB before resuming fastening."));
            if (bolts.Any(bolt => !bolt.IsFasteningPositionDefined))
                throw new InvalidOperationException(UiText.Get("Teach the fastening position of every selected bolt before resuming fastening."));
        }
        Exception? failure = null;
        try
        {
            BeginRun();
            var torqueCompensations = new Dictionary<(FasteningHead Head, ushort Preset), ushort>();
            if (_units.BoltFastening)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Read once per run. A resumed run refreshes settings; later carriers reuse this snapshot.
                var runBolts = _recipes.Current.Pcb.BoltPoints.Where(bolt =>
                    selectedBolts is null || continueAfterSelection || selectedBolts.Contains(bolt.Id)).ToArray();
                if (_units.ShootingBoltFeeder && runBolts.Any(bolt => bolt.Head == FasteningHead.Shooting))
                    torqueCompensations[(FasteningHead.Shooting, _settings.ShootingPcbPreset)] =
                        await ShootingHead.ReadTorqueCompensationAsync(_settings.ShootingPcbPreset, cancellationToken);
                if (_units.PickupBoltFeeder && runBolts.Any(bolt => bolt.Head == FasteningHead.Pickup))
                {
                    var preliminaryPreset = _settings.PickupPreliminaryPreset;
                    torqueCompensations[(FasteningHead.Pickup, preliminaryPreset)] =
                        await PickupHead.ReadTorqueCompensationAsync(preliminaryPreset, cancellationToken);
                    if (preliminaryPreset != _settings.PickupFinalPreset)
                        torqueCompensations[(FasteningHead.Pickup, _settings.PickupFinalPreset)] =
                            await PickupHead.ReadTorqueCompensationAsync(_settings.PickupFinalPreset, cancellationToken);
                    var repeatPreset = _settings.PickupRetighteningPreset;
                    if (_settings.IpmRetighteningCount > 0 && !torqueCompensations.ContainsKey((FasteningHead.Pickup, repeatPreset)))
                        torqueCompensations[(FasteningHead.Pickup, repeatPreset)] =
                            await PickupHead.ReadTorqueCompensationAsync(repeatPreset, cancellationToken);
                }
                if (_units.ShootingBoltFeeder
                    && (selectedBolts is null || _recipes.Current.Pcb.BoltPoints.Any(
                        bolt => bolt.Head == FasteningHead.Shooting && selectedBolts.Contains(bolt.Id))))
                    Io.SetOutput(OutputIo.ShootingEscapeForward, false);
                if (resumeJob is not null)
                    Station.Restart(resumeJob);
                if (Io.GetInput(InputIo.PickupHeadVacuumDetected))
                {
                    if (!IsPickupBoltReuseAllowed(selectedBolts))
                        throw new MotionInterlockException(UiText.Get("Remove the bolt from the pickup head before starting."));
                    if (_units.PickupBoltFeeder && !Io.GetOutput(OutputIo.PickupHeadVacuumPump))
                        Io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
                    if (StandbyPosition is not null)
                    {
                        EnterStep(BoltFasteningState.MovingToStandby, "Z=0", Station.CurrentJob.Id);
                        await RetractForStartupAsync(cancellationToken);
                    }
                }
                else if (StandbyPosition is { } position)
                {
                    EnterStep(BoltFasteningState.MovingToStandby,
                        $"Startup: Z=0 -> X={position.X}, Y={position.Y} -> Z={position.Z}",
                        Station.CurrentJob.Id);
                    var startupStarted = Stopwatch.GetTimestamp();
                    await MoveToStandbyAsync(cancellationToken);
                    _log?.LogInformation("Bolt timing {Job}: startup standby complete, total={ElapsedMs:F1} ms.",
                        Station.CurrentJob.Id, Stopwatch.GetElapsedTime(startupStarted).TotalMilliseconds);
                }
            }
            while (!cancellationToken.IsCancellationRequested)
            {
                if (resumeJob is not null)
                    Station.RequireCurrentJob(resumeJob);
                var step = NextStep;
                if (!await ExecuteStepAsync(step, cancellationToken, selectedBolts, resultReceived,
                    continueAfterSelection, torqueCompensations))
                    await WaitForChangeAsync(cancellationToken);
                if (resumeJob is not null && step == BoltFasteningState.CompletingCarrier)
                {
                    if (!continueAfterSelection)
                        break;
                    // The confirmation applies to this carrier only. Later carriers use the full recipe.
                    resumeJob = null;
                    selectedBolts = null;
                    resultReceived = null;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (MaintenanceStopException exception)
        {
            failure = exception;
            // Retries returned to Safe Z, or feed preparation joined its motion.
            try
            {
                await RaiseCylindersAsync(cancellationToken);
                await MoveZAsync(_settings.SafeZ, cancellationToken);
            }
            catch (Exception recoveryFailure) when (
                recoveryFailure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failure = new AggregateException(exception, recoveryFailure);
                throw failure;
            }
            throw;
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                await ClearCarrierOperationAsync();
            }
            catch (Exception cleanupFailure)
            {
                if (failure is not null)
                {
                    failure = new AggregateException(failure, cleanupFailure);
                    throw failure;
                }
                failure = cleanupFailure;
                throw;
            }
            finally
            {
                try
                {
                    if (_units.BoltFastening)
                        StopShooting(failure);
                }
                finally
                {
                    EndRun(cancellationToken);
                }
            }
        }
    }

    internal BoltFasteningState NextStep
    {
        get
        {
            if (!_units.BoltFastening)
                return BoltFasteningState.Disabled;
            if (!Station.CarrierPresent || Station.Completed)
                return BoltFasteningState.Waiting;

            if (_runJob is null)
                return Station.CarrierSeated ? BoltFasteningState.PreparingCarrier : BoltFasteningState.Waiting;

            var head = ActiveBolt?.Head;
            switch (head)
            {
                case null:
                    return BoltFasteningState.CompletingCarrier;
                case FasteningHead.Shooting or FasteningHead.Pickup:
                    return BoltFasteningState.Fastening;
                default:
                    throw new ArgumentOutOfRangeException(nameof(BoltPoint.Head), head, UiText.Get("Unsupported fastening head."));
            }
        }
    }

    public bool IsPickupBoltReuseAllowed(IReadOnlyCollection<Guid>? selectedBolts)
    {
        return NextStep == BoltFasteningState.PreparingCarrier
            && GetFasteningSteps(Enum.GetValues<HeatSinkSlot>().Where(Station.IsHeatSinkPresent).ToArray(), selectedBolts)
                .FirstOrDefault().Stage == BoltFasteningStage.Preliminary;
    }

    private IEnumerable<(BoltPoint Bolt, BoltFasteningStage Stage)> GetFasteningSteps(
        HeatSinkSlot[] targets, IReadOnlyCollection<Guid>? selectedBolts)
    {
        var selected = _recipes.Current.Pcb.GetFasteningPoints(_settings.FirstFasteningHead)
            .Where(bolt => targets.Contains(bolt.HeatSink) && (selectedBolts is null || selectedBolts.Contains(bolt.Id)));
        foreach (var group in selected.GroupBy(bolt => bolt.Head))
        {
            if (group.Key == FasteningHead.Shooting)
            {
                foreach (var point in group)
                    yield return (point, BoltFasteningStage.Single);
                continue;
            }
            if (group.Key != FasteningHead.Pickup)
                throw new ArgumentOutOfRangeException(nameof(BoltPoint.Head), group.Key, UiText.Get("Unsupported fastening head."));
            foreach (var point in group)
            {
                if (selectedBolts is not null
                    && Station.Assemblies.FirstOrDefault(assembly => assembly.HeatSink == point.HeatSink)
                        ?.PickupBoltResults.GetValueOrDefault(point.Id) is { Stage: BoltFasteningStage.Preliminary })
                    continue;
                yield return (point, BoltFasteningStage.Preliminary);
            }
            foreach (var point in group.Reverse())
                yield return (point, BoltFasteningStage.Final);
        }
    }

    private async Task<bool> ExecuteStepAsync(
        BoltFasteningState step, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? selectedBolts,
        Action<BoltPoint, BoltResult>? resultReceived, bool continueAfterSelection,
        IReadOnlyDictionary<(FasteningHead Head, ushort Preset), ushort> torqueCompensations)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var selectedBolt = ActiveBolt;
        var target = selectedBolt is null ? null
            : $"{selectedBolt.HeatSink}, bolt {_recipes.Current.Pcb.GetBoltOrdinal(selectedBolt.Id)}, {selectedBolt.Head}";
        EnterStep(step, target, Station.CurrentJob.Id);
        var operation = _carrierOperation;
        var job = _runJob!;
        try
        {
            CheckCarrier();
            operation?.Token.ThrowIfCancellationRequested();
            switch (step)
            {
                case BoltFasteningState.Disabled:
                    if (Station.CarrierSeated)
                        Station.Complete();
                    return false;
                case BoltFasteningState.Waiting:
                    return false;
                case BoltFasteningState.PreparingCarrier:
                    await ClearCarrierOperationAsync();
                    _cycleStartedAt = Stopwatch.GetTimestamp();
                    _runTargets = Enum.GetValues<HeatSinkSlot>().Where(Station.IsHeatSinkPresent).ToArray();
                    foreach (var heatSink in _runTargets)
                    {
                        if (selectedBolts is null && !_recipes.Current.Pcb.BoltPoints.Any(point => point.HeatSink == heatSink))
                            throw new InvalidOperationException(
                                UiText.Format($"{UiText.Get(heatSink)} has no taught bolts. Complete bolt teaching before fastening."));
                    }
                    _runJob = Station.CurrentJob;
                    _runBolts = GetFasteningSteps(_runTargets, selectedBolts).ToArray();
                    _carrierOperation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    Station.Changed += CheckCarrier;
                    CheckCarrier();
                    if (_settings.MonitorTorqueCurves)
                    {
                        if (_units.PickupBoltFeeder && _runBolts.Any(item => item.Bolt.Head == FasteningHead.Pickup)
                            && PickupHead.Monitor is { } pickupMonitor)
                            await pickupMonitor.SetTorqueCurveMonitoringAsync(
                                true, _carrierOperation.Token, _settings.TorqueCurveSampling);
                        if (_units.ShootingBoltFeeder && _runBolts.Any(item => item.Bolt.Head == FasteningHead.Shooting)
                            && ShootingHead.Monitor is { } shootingMonitor)
                            await shootingMonitor.SetTorqueCurveMonitoringAsync(
                                true, _carrierOperation.Token, _settings.TorqueCurveSampling);
                    }
                    NotifyChanged();
                    return true;
                case BoltFasteningState.CompletingCarrier:
                {
                    var token = operation?.Token ?? throw new InvalidOperationException(UiText.Get("No fastening work is selected."));
                    token.ThrowIfCancellationRequested();
                    Station.RequireCurrentJob(job);
                    var completionStarted = Stopwatch.GetTimestamp();
                    await FinishFasteningAsync(FasteningHead.Pickup, token);
                    await FinishFasteningAsync(FasteningHead.Shooting, token);
                    var standby = StandbyPosition;
                    var started = Stopwatch.GetTimestamp();
                    await MoveZAsync(0, token);
                    _log?.LogInformation("Bolt timing {Job}: completion standby Z=0 arrived, elapsed={ElapsedMs:F1} ms.",
                        job.Id, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    if (standby is not null)
                    {
                        EnterStep(BoltFasteningState.MovingToStandby, $"X={standby.X}, Y={standby.Y}, Z=0", job.Id);
                        EnsureCanMoveHorizontal(token);
                        await _motion.MoveToXYAsync(standby.X, standby.Y, _settings.Motion.HorizontalSpeed, token);
                    }
                    token.ThrowIfCancellationRequested();
                    // A partial selection still returns to standby, but cannot release an unfinished carrier.
                    var complete = IsFasteningRecorded;
                    if (!complete && continueAfterSelection)
                        throw new InvalidOperationException(UiText.Get("The resumed carrier still has unrecorded bolts."));
                    if (complete)
                    {
                        foreach (var heatSink in _runTargets!)
                            Station.GetAssembly(job, heatSink).CompleteFastening();
                        token.ThrowIfCancellationRequested();
                        Station.Complete(job, Stopwatch.GetElapsedTime(_cycleStartedAt));
                    }
                    await ClearCarrierOperationAsync();
                    _log?.LogInformation("Bolt timing {Job}: carrier completion complete, total={ElapsedMs:F1} ms.",
                        job.Id, Stopwatch.GetElapsedTime(completionStarted).TotalMilliseconds);
                    return true;
                }

                case BoltFasteningState.Fastening:
                {
                    var token = operation?.Token ?? throw new InvalidOperationException(UiText.Get("No fastening work is selected."));
                    token.ThrowIfCancellationRequested();
                    Station.RequireCurrentJob(job);
                    var bolt = selectedBolt ?? throw new InvalidOperationException(UiText.Get("No bolt is selected."));
                    var stage = _runBolts![_boltIndex].Stage;
                    var isPreliminary = stage == BoltFasteningStage.Preliminary;
                    var isFinal = stage == BoltFasteningStage.Final;
                    var toolHead = bolt.Head;
                    var feedDistance = isPreliminary ? bolt.PreliminaryFeedDistance : bolt.FeedDistance;
                    var feedSeconds = isPreliminary ? bolt.PreliminaryFeedSeconds : bolt.FeedSeconds;
                    var assembly = Station.GetAssembly(job, bolt.HeatSink);
                    BoltResult? preliminary = null;
                    if (isFinal)
                    {
                        preliminary = assembly.PickupBoltResults.GetValueOrDefault(bolt.Id);
                        if (preliminary is not { Stage: BoltFasteningStage.Preliminary })
                            throw new InvalidOperationException(UiText.Get("Final tightening requires the recorded pre-tightening result."));
                        if (preliminary.IsComplete)
                        {
                            _boltIndex++;
                            NotifyChanged();
                            return true;
                        }
                    }
                    var fasteningPosition = _settings.GetBoltPosition(bolt, isPreliminary);
                    var cycleStarted = Stopwatch.GetTimestamp();
                    _log?.LogInformation("Bolt timing {Job}/{Bolt}: begin, PCB={Pcb}, head={Head}, safe Z={SafeZ}.",
                        job.Id, bolt.Id, bolt.HeatSink, toolHead, _settings.SafeZ);
                    var feeding = !isFinal && _units.IsBoltFeederEnabled(bolt.Head);
                    var approachPending = feeding && !(isPreliminary && _settings.PickupPreliminaryStartAfterHeadDown);
                    var lowerHead = !(isPreliminary && _settings.PickupPreliminaryKeepHeadUp);
                    var pickup = toolHead == FasteningHead.Pickup;
                    var head = toolHead == FasteningHead.Pickup ? PickupHead : ShootingHead;
                    var preset = bolt.Head == FasteningHead.Shooting ? _settings.ShootingPcbPreset
                        : isPreliminary ? _settings.PickupPreliminaryPreset : _settings.PickupFinalPreset;
                    if (_presetStage != stage)
                    {
                        var presetStarted = Stopwatch.GetTimestamp();
                        await head.SelectPresetAsync(preset, token);
                        _presetStage = stage;
                        _log?.LogInformation("Bolt timing {Bolt}: preset selection, elapsed={ElapsedMs:F1} ms.",
                            bolt.Id, Stopwatch.GetElapsedTime(presetStarted).TotalMilliseconds);
                        Station.RequireCurrentJob(job);
                    }
                    switch (toolHead)
                    {
                        case FasteningHead.Shooting:
                        {
                            TraceStep(step, target, job.Id, "head/table clearance, shooting feed and point movement");
                            if (_shootingFeed is not null)
                            {
                                // Do not release a supplied bolt by repeating vacuum-OFF clearance.
                                if (!IsHorizontalMoveAllowed || PickupTablePosition != StationCylinderState.Up)
                                    throw new MotionInterlockException(
                                        UiText.Get("Head/table clearance was lost after starting supply for the next shooting bolt."));
                            }
                            else
                            {
                                if (PickupTablePosition != StationCylinderState.Up)
                                    await ClearHeadAsync(FasteningHead.Pickup, token);
                                if (ShootingHeadPosition != StationCylinderState.Up)
                                    await ClearHeadAsync(FasteningHead.Shooting, token);
                            }
                            await RaiseCylindersAsync(token);

                            if (feeding)
                            {
                                var pendingFeed = _shootingFeed;
                                if (pendingFeed is { } pending && pending.BoltId != bolt.Id)
                                    throw new InvalidOperationException(UiText.Get("The shooting supply belongs to a different bolt."));
                                _shootingFeed = null;
                                using var pendingCancellation = pendingFeed?.Cancellation;
                                using var preparation = CancellationTokenSource.CreateLinkedTokenSource(token);
                                var shooting = pendingFeed?.Completion;
                                if (shooting?.IsCompleted == true)
                                    await shooting;
                                // Travel with the head raised while the supplied bolt reaches it.
                                var moving = MoveToXYAsync(fasteningPosition.X, fasteningPosition.Y, preparation.Token);
                                if (moving.IsCompleted && pendingFeed is null)
                                    await moving;
                                shooting ??= ShootBoltAsync(preparation.Token, bolt.Id);
                                var supplyWaitStarted = Stopwatch.GetTimestamp();
                                if (pendingFeed is not null)
                                    _log?.LogInformation("Bolt timing {Bolt}: using shooting supply started during previous retraction.", bolt.Id);
                                var first = await Task.WhenAny(moving, shooting);
                                if (!first.IsCompletedSuccessfully
                                    && first.Exception?.InnerException is not MaintenanceStopException)
                                {
                                    preparation.Cancel();
                                    pendingCancellation?.Cancel();
                                }
                                // Drain both operations, including STOP/air-OFF cleanup on failure.
                                await WaitForBothAsync(moving, shooting);
                                _log?.LogInformation("Bolt timing {Bolt}: movement / shooting supply joined, elapsed={ElapsedMs:F1} ms, supplied during previous retraction={Prefed}.",
                                    bolt.Id, Stopwatch.GetElapsedTime(supplyWaitStarted).TotalMilliseconds, pendingFeed is not null);
                            }
                            else
                                await MoveToXYAsync(fasteningPosition.X, fasteningPosition.Y, token);
                            break;
                        }
                        case FasteningHead.Pickup:
                        {
                            if (!isPreliminary || Io.GetInput(InputIo.PickupHeadVacuumDetected))
                            {
                                if (!isPreliminary)
                                    await SetVacuumAsync(FasteningHead.Pickup, false, token);
                                await MovePickupAsync(fasteningPosition, stage, token);
                                break;
                            }

                            var retryCount = _settings.PickupRetryCount;
                            for (var retry = 0; ; retry++)
                            {
                                token.ThrowIfCancellationRequested();
                                var pickupStarted = Stopwatch.GetTimestamp();
                                if (feeding)
                                    await WaitForBoltSupplyAsync(FasteningHead.Pickup, token);
                                var supplyFinished = Stopwatch.GetTimestamp();
                                var feederPosition = _settings.PickupPosition ?? throw new InvalidOperationException(
                                    UiText.Get("Teach the pickup feeder position before moving."));
                                await MovePickupAsync(feederPosition, boltStage: null, token);
                                token.ThrowIfCancellationRequested();
                                var vacuumStarted = Stopwatch.GetTimestamp();
                                if (feeding)
                                {
                                    if (_feeder.PickupEmptyAlarm is { } supplyAlarm)
                                        throw new MaintenanceStopException(
                                            UiText.Get("Pickup bolt supply stopped. Refill the feeder and RESET before resuming."), supplyAlarm);
                                    Io.SetOutput(OutputIo.PickupHeadVacuumPump, true);
                                    await Task.Delay(_settings.PickupVacuumDelayMilliseconds, token);
                                    if (Io.GetOutput(OutputIo.PickupBoltStart))
                                        throw new MotionInterlockException(UiText.Get("Turn START OFF before loosening."));
                                    Io.SetOutput(OutputIo.PickupBoltDirection, true);
                                    await head.CheckReadyAsync(token);
                                }
                                var liftStarted = Stopwatch.GetTimestamp();
                                var pickedUp = false;
                                try
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (feeding)
                                        Io.SetOutput(OutputIo.PickupBoltStart, true);
                                    await MoveZAsync(_settings.SafeZ, token);
                                    var liftFinished = Stopwatch.GetTimestamp();
                                    _log?.LogInformation(
                                        "Bolt timing {Bolt}: IPM pickup attempt={Attempt}, feeding={Feeding}; "
                                            + "supply wait={SupplyMs:F1} ms; vacuum wait={VacuumMs:F1} ms (configured={ConfiguredMs} ms); "
                                            + "lift/rotation Z={Z} at {Speed} mm/s, elapsed={LiftMs:F1} ms; total={TotalMs:F1} ms.",
                                        bolt.Id, retry + 1, feeding,
                                        Stopwatch.GetElapsedTime(pickupStarted, supplyFinished).TotalMilliseconds,
                                        Stopwatch.GetElapsedTime(vacuumStarted, liftStarted).TotalMilliseconds,
                                        _settings.PickupVacuumDelayMilliseconds, _settings.SafeZ, _settings.Motion.ZSpeed,
                                        Stopwatch.GetElapsedTime(liftStarted, liftFinished).TotalMilliseconds,
                                        Stopwatch.GetElapsedTime(pickupStarted, liftFinished).TotalMilliseconds);
                                    token.ThrowIfCancellationRequested();
                                    pickedUp = !feeding || Io.GetInput(InputIo.PickupHeadVacuumDetected);
                                    if (pickedUp)
                                        await MovePickupAsync(fasteningPosition, stage, token);
                                }
                                finally
                                {
                                    if (feeding)
                                        Io.SetOutput(OutputIo.PickupBoltStart, false);
                                }
                                if (feeding)
                                {
                                    await head.CheckReadyAsync(token, waitForStop: true);
                                    Io.SetOutput(OutputIo.PickupBoltDirection, false);
                                }
                                if (pickedUp)
                                    break;
                                Io.SetOutput(OutputIo.PickupHeadVacuumPump, false);
                                if (retry >= retryCount)
                                    throw new MaintenanceStopException(
                                        UiText.Format($"IPM bolt {bolt.Id}, {bolt.HeatSink}: pickup vacuum not detected after {retry + 1} pickup attempts."));
                            }
                            break;
                        }
                        default:
                            throw new ArgumentOutOfRangeException(nameof(bolt.Head));
                    }
                    if (!isFinal)
                        await PositionCylindersAtXyAsync(tableDown: pickup, pickupHeadDown: false, token);
                    _log?.LogInformation("Bolt timing {Job}/{Bolt}: preparation ready, elapsed={ElapsedMs:F1} ms, feeding={Feeding}.",
                        job.Id, bolt.Id, Stopwatch.GetElapsedTime(cycleStarted).TotalMilliseconds, feeding);
                    TraceStep(step, target, job.Id, "fastening controller result");
                    BoltResult? result = null;
                    AdcTorqueCurve? torqueCurve = null;
                    string? torqueCurveError = null;
                    Exception? fasteningFailure = null;
                    double? feedStartZ = null;
                    var tighteningStarted = false;
                    double? ReadFeedDistance()
                    {
                        if (feedStartZ is { } startZ)
                            return _motion.Position.Z - startZ;
                        return approachPending ? 0 : null;
                    }

                    void TrackStart(OutputIo output, bool on)
                    {
                        if (on && output == (toolHead == FasteningHead.Pickup
                            ? OutputIo.PickupBoltStart : OutputIo.ShootingBoltStart))
                            tighteningStarted = true;
                    }
                    Io.OutputChanged += TrackStart;
                    try
                    {
                        using var curveCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                        Task<AdcTorqueCurve>? receivingCurve = null;
                        using (var fastening = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            string? feedbackError = null;
                            StationCylinderState? expectedHead = isFinal
                                ? StationCylinderState.Down : StationCylinderState.Up;
                            var headDownOutput = pickup ? OutputIo.PickupHeadDown : OutputIo.ShootingHeadDown;
                            var otherHeadDownOutput = pickup ? OutputIo.ShootingHeadDown : OutputIo.PickupHeadDown;
                            void CheckFasteningFeedback()
                            {
                                if (isPreliminary && feeding && !tighteningStarted
                                    && expectedHead == StationCylinderState.Up && !Io.GetInput(InputIo.PickupHeadVacuumDetected))
                                {
                                    feedbackError = UiText.Get("Pickup vacuum lost before IPM pre-tightening.");
                                    OperationCancellation.CancelIfNotDisposed(fastening);
                                }
                                else if (PickupTablePosition != (pickup ? StationCylinderState.Down : StationCylinderState.Up)
                                    || (pickup ? ShootingHeadPosition : PickupHeadPosition) != StationCylinderState.Up
                                    || (expectedHead.HasValue && (pickup ? PickupHeadPosition : ShootingHeadPosition) != expectedHead))
                                    OperationCancellation.CancelIfNotDisposed(fastening);
                            }

                            async Task ApproachBoltAsync(CancellationToken approachToken)
                            {
                                var started = Stopwatch.GetTimestamp();
                                await MoveZAsync(fasteningPosition.Z, approachToken);
                                var headStarted = Stopwatch.GetTimestamp();
                                approachToken.ThrowIfCancellationRequested();
                                if (Io.GetOutput(OutputIo.PickupTableDown) != pickup || Io.GetOutput(otherHeadDownOutput))
                                    throw new MotionInterlockException(UiText.Get("Fastening head or table feedback was lost."));
                                if (lowerHead)
                                {
                                    expectedHead = null; // Neither limit is active during cylinder travel.
                                    await SetHeadDownAsync(toolHead, true, approachToken);
                                    expectedHead = StationCylinderState.Down;
                                    if (!Io.GetOutput(headDownOutput))
                                        throw new MotionInterlockException(UiText.Get("Fastening head or table feedback was lost."));
                                }
                                CheckFasteningFeedback();
                                approachToken.ThrowIfCancellationRequested();
                                feedStartZ = _motion.Position.Z;
                                approachPending = false;
                                _log?.LogInformation("Bolt timing {Bolt}: fastening Z={Z} in {ZMs:F1} ms, {Head} head {Position} confirmed in {HeadMs:F1} ms.",
                                    bolt.Id, fasteningPosition.Z, Stopwatch.GetElapsedTime(started, headStarted).TotalMilliseconds,
                                    toolHead, expectedHead, Stopwatch.GetElapsedTime(headStarted).TotalMilliseconds);
                            }
                            Task FeedZAsync(CancellationToken feedToken)
                            {
                                feedToken.ThrowIfCancellationRequested();
                                var targetZ = feedStartZ!.Value + feedDistance;
                                var accelerationSeconds = _settings.FeedAccelerationSeconds
                                    ?? _settings.Motion.ZAccelerationSeconds ?? _settings.Motion.AccelerationSeconds;
                                var decelerationSeconds = _settings.FeedDecelerationSeconds
                                    ?? _settings.Motion.ZDecelerationSeconds ?? _settings.Motion.DecelerationSeconds;
                                var rampSeconds = accelerationSeconds + decelerationSeconds;
                                // Keep the configured ramp times. Short moves form a triangle below the commanded speed.
                                var velocity = feedSeconds < rampSeconds
                                    ? 2 * feedDistance * rampSeconds / (feedSeconds * feedSeconds)
                                    : feedDistance / (feedSeconds - rampSeconds / 2);
                                _log?.LogInformation(
                                    "Bolt {Bolt}, {Head}: Z feed to {TargetZ} (+{Distance} mm) in {Seconds} s; "
                                        + "speed={Speed} mm/s; acceleration={Acceleration} s; deceleration={Deceleration} s.",
                                    bolt.Id, toolHead, targetZ, feedDistance, feedSeconds, velocity, accelerationSeconds, decelerationSeconds);
                                return _motion.MoveAxisAsync(MotionAxis.Z, targetZ,
                                    velocity, feedToken, accelerationSeconds, decelerationSeconds);
                            }

                            void RecordControllerResult(BoltResult received)
                            {
                                result = received with
                                {
                                    Stage = stage,
                                    IsPreliminaryNgExcluded = isPreliminary && _settings.PickupFinalResultOnly && !approachPending
                                        && (received.IsFasteningTimeout
                                            || received.Controller?.StatusCode == (ushort)AdcEventStatus.FasteningNg),
                                };
                                if (approachPending && !received.IsFasteningTimeout)
                                {
                                    var error = lowerHead
                                        ? UiText.Get("Fastening ended before Z descent and head down completed.")
                                        : UiText.Get("Fastening ended before reaching the start Z position.");
                                    result = result with
                                    {
                                        Success = false,
                                        Error = received.Error is null ? error : $"{error} {received.Error}",
                                    };
                                }
                                result = result with { ZFeedDistance = ReadFeedDistance() };
                            }

                            Changed += CheckFasteningFeedback;
                            try
                            {
                                CheckFasteningFeedback();
                                if (!isFinal && !approachPending)
                                    await ApproachBoltAsync(fastening.Token);
                                var startDelayMilliseconds = bolt.Head == FasteningHead.Shooting
                                    ? _settings.ShootingPcbStartDelayMilliseconds
                                    : isPreliminary ? _settings.PickupPreliminaryStartDelayMilliseconds
                                        : _settings.PickupFinalStartDelayMilliseconds;
                                var dryRunMilliseconds = !_units.IsBoltFeederEnabled(bolt.Head)
                                    ? _settings.DryRunMilliseconds : 0;
                                // IPM finals run in reverse recipe order, so the first IPM on each PCB finishes last.
                                var extraRuns = isFinal && _settings.IpmRetighteningCount > 0
                                    && _recipes.Current.Pcb.GetFasteningPoints(_settings.FirstFasteningHead)
                                        .First(point => point.HeatSink == bolt.HeatSink && point.Head == FasteningHead.Pickup).Id == bolt.Id
                                    ? _settings.IpmRetighteningCount : 0;
                                BoltResult completed;
                                for (var run = 0; ; run++)
                                {
                                    if (run > 0)
                                    {
                                        result = null;
                                        feedStartZ = null;
                                        Station.RequireCurrentJob(job);
                                        CheckFasteningFeedback();
                                        fastening.Token.ThrowIfCancellationRequested();
                                        if (!_motion.IsReady || _motion.IsMoving || !Io.GetOutput(OutputIo.PickupTableDown)
                                            || !Io.GetOutput(OutputIo.PickupHeadDown) || Io.GetOutput(OutputIo.ShootingHeadDown))
                                            throw new MotionInterlockException(UiText.Get("Fastening head or table feedback was lost."));
                                        var stoppedZ = _motion.Position.Z;
                                        var liftZ = bolt.RetighteningZOffset is { } offset
                                            ? stoppedZ - offset : fasteningPosition.Z;
                                        _log?.LogInformation("Bolt {Bolt}: IPM retightening {Run}/{Count}, stopped Z={StoppedZ}, lift to Z={LiftZ}.",
                                            bolt.Id, run, extraRuns, stoppedZ, liftZ);
                                        if (liftZ < stoppedZ)
                                            await MoveZAsync(liftZ, fastening.Token);
                                        if (preset != _settings.PickupRetighteningPreset)
                                        {
                                            preset = _settings.PickupRetighteningPreset;
                                            await head.SelectPresetAsync(preset, fastening.Token, resetOnAlarm: false);
                                            _presetStage = BoltFasteningStage.Retightening;
                                        }
                                        fastening.Token.ThrowIfCancellationRequested();
                                        if (Io.GetOutput(OutputIo.PickupBoltStart))
                                            throw new MotionInterlockException(UiText.Get("Turn START OFF before fastening."));
                                    }
                                    var delayStarted = Stopwatch.GetTimestamp();
                                    if (startDelayMilliseconds > 0)
                                        await Task.Delay(startDelayMilliseconds, fastening.Token);
                                    fastening.Token.ThrowIfCancellationRequested();
                                    if (isFinal)
                                    {
                                        feedStartZ = _motion.Position.Z;
                                        if (run > 0)
                                        {
                                            // The lift follows the actual stop, but every repeat ends at the same taught target.
                                            feedDistance = fasteningPosition.Z + bolt.FeedDistance - feedStartZ.Value;
                                            feedSeconds = bolt.RetighteningFeedSeconds ?? bolt.FeedSeconds;
                                        }
                                    }
                                    _log?.LogInformation(
                                        "Bolt {Head}, {HeatSink}, point {Bolt}: starting {Controller}; dry run={DryRunMilliseconds} ms (0=wait for fastening result); "
                                            + "start delay configured={StartDelayMs} ms, actual={ActualDelayMs:F1} ms.",
                                        toolHead, bolt.HeatSink, bolt.Id, head.GetType().Name, dryRunMilliseconds,
                                        startDelayMilliseconds, Stopwatch.GetElapsedTime(delayStarted).TotalMilliseconds);
                                    ushort? compensation = torqueCompensations.TryGetValue((toolHead, preset), out var percent) ? percent : null;
                                    var started = Stopwatch.GetTimestamp();
                                    completed = await head.TightenAsync(
                                        fastening.Token,
                                        feedDistance > 0 ? FeedZAsync : null,
                                        dryRunMilliseconds, RecordControllerResult, compensation,
                                        stopFeedOnCompletion: _settings.StopZFeedOnCompletion,
                                        approachAsync: approachPending ? ApproachBoltAsync : null,
                                        stage: run == 0 ? stage : BoltFasteningStage.Retightening);
                                    _log?.LogInformation("Bolt timing {Bolt}: controller START/result/STOP, elapsed={ElapsedMs:F1} ms, controller time={ControllerMs} ms.",
                                        bolt.Id, Stopwatch.GetElapsedTime(started).TotalMilliseconds, completed.Controller?.FasteningTimeMilliseconds);
                                    if (result is null)
                                        RecordControllerResult(completed);
                                    if (run >= extraRuns || result is not { Success: true, Source: BoltResultSource.Controller })
                                        break;
                                }
                                completed = result! with { RecordedAt = result!.RecordedAt ?? DateTimeOffset.Now };
                                result = completed;
                                if (completed.IsFasteningTimeout)
                                    _presetStage = null; // Check READY and clear a latched 300 before the next pickup.
                                else if (approachPending)
                                    throw new MotionInterlockException(completed.Error!);
                                // Judge the recorded stage only. A controller NG must not initiate another RUN.
                                if (_settings.AcceptTorqueError335AtOrAboveTarget
                                    && completed is { Success: false, Source: BoltResultSource.Controller }
                                    && completed.Controller is { ErrorCode: TorqueLimitError, CompensatedTargetTorque: > 0 } adc
                                    && adc.Preset == preset && adc.DirectionCode == (ushort)AdcDirection.Fastening
                                    && (AdcEventStatus)adc.StatusCode is AdcEventStatus.FasteningNg or AdcEventStatus.Error
                                    && completed.CompensatedTorque >= adc.CompensatedTargetTorque)
                                {
                                    _log?.LogInformation(
                                        "Bolt {Bolt} {Stage}: ADC 335, program OK, torque={Torque}, target={Target}.",
                                        bolt.Id, stage, completed.CompensatedTorque, adc.CompensatedTargetTorque);
                                    completed = completed with { Success = true, IsPreliminaryNgExcluded = false };
                                    result = completed;
                                }
                                _log?.LogInformation(
                                    "Bolt {Head}, {HeatSink}, point {Bolt}: cycle completed; success={Success}, source={Source}, error={Error}.",
                                    toolHead, bolt.HeatSink, bolt.Id, completed.Success, completed.Source, completed.Error);
                                Station.RequireCurrentJob(job);
                                if (_settings.MonitorTorqueCurves && dryRunMilliseconds == 0
                                    && completed.Controller is { } controller && head.Monitor is { } monitor)
                                {
                                    receivingCurve = monitor.ReadTorqueCurveAsync(
                                        controller, completed.Torque, _settings.TorqueCurveTimeoutMilliseconds, curveCancellation.Token);
                                }
                            }
                            catch (OperationCanceledException) when (fastening.IsCancellationRequested && !token.IsCancellationRequested)
                            {
                                throw new MotionInterlockException(feedbackError ?? UiText.Get("Fastening head or table feedback was lost."));
                            }
                            finally
                            {
                                Changed -= CheckFasteningFeedback;
                            }
                        }

                        Exception? retractionFailure = null;
                        try
                        {
                            if (isPreliminary && result is { IsComplete: true })
                                _runBolts = _runBolts!.Where(item =>
                                    item.Stage != BoltFasteningStage.Final || item.Bolt.Id != bolt.Id).ToArray();
                            var nextBolt = _boltIndex + 1 < _runBolts!.Length ? _runBolts[_boltIndex + 1].Bolt : null;
                            var nextIsPickupFinal = nextBolt is { Head: FasteningHead.Pickup }
                                && (isFinal || nextBolt.Id == bolt.Id);
                            if (nextIsPickupFinal)
                            {
                                await SetVacuumAsync(toolHead, false, token);
                                await MoveZAsync(_settings.SafeZ, token);
                            }
                            else
                            {
                                TraceStep(step, target, job.Id, "head retraction");
                                var nextShootingBolt = _units.ShootingBoltFeeder
                                    && nextBolt is { Head: FasteningHead.Shooting } ? nextBolt.Id : (Guid?)null;
                                await ClearHeadAsync(toolHead, token, nextShootingBolt,
                                    retractZ: nextBolt is null ? 0 : _settings.SafeZ,
                                    keepPickupTableDown: isPreliminary && nextBolt?.Head == FasteningHead.Pickup);
                            }
                        }
                        catch (Exception exception)
                        {
                            retractionFailure = exception;
                        }

                        // Finish this bolt's graph before another START can replace it in the controller.
                        if (receivingCurve is not null)
                        {
                            if (retractionFailure is not null)
                                curveCancellation.Cancel();
                            try
                            {
                                torqueCurve = await receivingCurve;
                            }
                            catch (TimeoutException)
                            {
                                torqueCurveError = head.Monitor?.TorqueCurveError ?? UiText.Get("Torque curve not received");
                                _log?.LogWarning("Torque curve not received for carrier {Job}, bolt {Bolt}, stage {Stage}.",
                                    job.Id, bolt.Id, stage);
                            }
                            catch (OperationCanceledException) when (retractionFailure is not null && curveCancellation.IsCancellationRequested) { }
                            catch (Exception curveFailure) when (retractionFailure is not null)
                            {
                                throw new AggregateException(retractionFailure, curveFailure);
                            }
                        }
                        if (retractionFailure is not null)
                            ExceptionDispatchInfo.Throw(retractionFailure);
                    }
                    catch (Exception exception)
                    {
                        fasteningFailure = exception;
                    }

                    Io.OutputChanged -= TrackStart;
                    // Keep the measured result with its original carrier even if STOP or clearance
                    // fails. A storage failure must not hide the original hardware failure.
                    try
                    {
                        if (result is null && tighteningStarted)
                        {
                            result = new(false, null, BoltResultSource.Interrupted)
                            {
                                Stage = stage,
                                RecordedAt = DateTimeOffset.Now,
                                Error = UiText.Get("Remove interrupted bolts and confirm rework before starting."),
                            };
                            try
                            {
                                result = result with { ZFeedDistance = ReadFeedDistance() };
                            }
                            catch (Exception positionError)
                            {
                                // Keep the interrupted result even when current position cannot be read.
                                result = result with { Error = $"{result.Error} Z: {UiText.Get(positionError)}" };
                                _log?.LogWarning(positionError, "Bolt {Bolt}: interrupted Z feed distance unavailable.", bolt.Id);
                            }
                        }
                        if (result is not null)
                        {
                            result = result with
                            {
                                BoltId = bolt.Id,
                                ToolHead = toolHead,
                                PreliminaryResult = preliminary,
                                TorqueCurve = torqueCurve,
                                TorqueCurveError = torqueCurveError,
                            };
                            var recordStarted = Stopwatch.GetTimestamp();
                            result = assembly.RecordBolt(bolt.Head, bolt.Id, result);
                            resultReceived?.Invoke(bolt, result);
                            _log?.LogInformation("Bolt {Bolt}: stage={Stage}, program OK={Success}, turns={Turns}, preliminary NG excluded={Excluded}.",
                                bolt.Id, stage, result.Success, result.TotalTurns, result.IsPreliminaryNgExcluded);
                            _log?.LogInformation("Bolt timing {Job}/{Bolt}: result published, elapsed={ElapsedMs:F1} ms.",
                                job.Id, bolt.Id, Stopwatch.GetElapsedTime(recordStarted).TotalMilliseconds);
                        }
                    }
                    catch (Exception recordFailure) when (fasteningFailure is not null)
                    {
                        throw new AggregateException(fasteningFailure, recordFailure);
                    }
                    if (fasteningFailure is not null)
                        ExceptionDispatchInfo.Throw(fasteningFailure);

                    token.ThrowIfCancellationRequested();
                    Station.RequireCurrentJob(job);
                    _boltIndex++;
                    _log?.LogInformation("Bolt timing {Job}/{Bolt}: finished, total={ElapsedMs:F1} ms, success={Success}.",
                        job.Id, bolt.Id, Stopwatch.GetElapsedTime(cycleStarted).TotalMilliseconds, result?.Success);
                    NotifyChanged();
                    return true;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(step));
            }
        }
        catch (OperationCanceledException) when (operation?.IsCancellationRequested == true
            && !cancellationToken.IsCancellationRequested)
        {
            throw new MotionInterlockException(
                UiText.Get("The fastening carrier changed or lost its PCB presence feedback. Check the carrier before restarting."));
        }
    }

    private void CheckCarrier()
    {
        if (_carrierOperation is not { } operation)
            return;
        lock (operation)
        {
            if (ReferenceEquals(operation, _carrierOperation)
                && (!ReferenceEquals(_runJob, Station.CurrentJob)
                    || Enum.GetValues<HeatSinkSlot>().Any(heatSink =>
                        Station.IsHeatSinkPresent(heatSink) != _runTargets!.Contains(heatSink))))
                operation.Cancel();
        }
    }

    private async Task ClearCarrierOperationAsync()
    {
        Station.Changed -= CheckCarrier;
        var operation = _carrierOperation;
        var pendingFeed = _shootingFeed;
        _shootingFeed = null;
        try
        {
            if (operation is not null)
            {
                lock (operation)
                {
                    _carrierOperation = null;
                    operation.Cancel();
                }
            }
            if (pendingFeed is { } pending)
            {
                pending.Cancellation.Cancel();
                try
                {
                    await pending.Completion;
                }
                catch (OperationCanceledException) when (pending.Cancellation.IsCancellationRequested) { }
            }
        }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(
                    TimeSpan.FromMilliseconds(_settings.TorqueCurveStopTimeoutMilliseconds));
                try
                {
                    if (PickupHead.Monitor is { IsTorqueCurveMonitoringRequested: true } pickupMonitor)
                        await pickupMonitor.SetTorqueCurveMonitoringAsync(false, cleanup.Token);
                }
                finally
                {
                    if (ShootingHead.Monitor is { IsTorqueCurveMonitoringRequested: true } shootingMonitor)
                        await shootingMonitor.SetTorqueCurveMonitoringAsync(false, cleanup.Token);
                }
            }
            finally
            {
                pendingFeed?.Cancellation.Dispose();
                operation?.Dispose();
                _runJob = null;
                _runTargets = null;
                _runBolts = null;
                _boltIndex = 0;
                _presetStage = null;
            }
        }
    }

    internal async Task ShootBoltAsync(CancellationToken cancellationToken = default, Guid? boltId = null)
    {
        var started = Stopwatch.GetTimestamp();
        boltId ??= ActiveBolt?.Id;
        _log?.LogInformation("Bolt timing {Bolt}: shooting feed begin.", boltId);
        cancellationToken.ThrowIfCancellationRequested();
        if ((Io.GetInput(InputIo.ShootingEscapeForward), Io.GetInput(InputIo.ShootingEscapeBackward))
            is not (false, true))
            await Io.SetOutputAndWaitAsync(OutputIo.ShootingEscapeForward, false, cancellationToken);
        await WaitForBoltSupplyAsync(FasteningHead.Shooting, cancellationToken);
        await Io.WaitForInputAsync(
            InputIo.ShootingTubeBoltDetected, false, _settings.ShootingDetectionTimeoutMilliseconds,
            cancellationToken, requireCurrent: true);
        _log?.LogInformation("Bolt timing {Bolt}: feeder ready / tube clear, elapsed={ElapsedMs:F1} ms.",
            boltId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        using var passage = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? boltPassed = null;
        Exception? failure = null;
        try
        {
            started = Stopwatch.GetTimestamp();
            await Io.SetOutputAndWaitAsync(OutputIo.ShootingEscapeForward, true, cancellationToken);
            _log?.LogInformation("Bolt timing {Bolt}: escape FORWARD, elapsed={ElapsedMs:F1} ms.",
                boltId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
            Io.SetOutput(OutputIo.ShootingHeadVacuumPump, true);
            boltPassed = Io.WaitForInputAsync(
                InputIo.ShootingTubeBoltDetected, true, _settings.ShootingDetectionTimeoutMilliseconds, passage.Token);
            cancellationToken.ThrowIfCancellationRequested();
            Io.SetOutput(OutputIo.ShootBolt, true);
            await boltPassed;
            _log?.LogInformation("Bolt timing {Bolt}: shot to tube ON, elapsed={ElapsedMs:F1} ms.",
                boltId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            var arrivalStartedAt = Stopwatch.GetTimestamp();
            await Io.WaitForInputAsync(
                InputIo.ShootingTubeBoltDetected, false, _settings.ShootingDetectionTimeoutMilliseconds, cancellationToken);
            _log?.LogInformation("Bolt timing {Bolt}: tube passage OFF, elapsed={ElapsedMs:F1} ms.",
                boltId, Stopwatch.GetElapsedTime(arrivalStartedAt).TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
            cancellationToken.ThrowIfCancellationRequested();
            Io.SetOutput(OutputIo.ShootingEscapeForward, false);
            _log?.LogInformation("Bolt timing {Bolt}: escape BACKWARD requested, elapsed={ElapsedMs:F1} ms.",
                boltId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            var arrivalRemaining = TimeSpan.FromSeconds(_settings.ShootingArrivalDelaySeconds)
                - Stopwatch.GetElapsedTime(arrivalStartedAt);
            _log?.LogInformation("Bolt timing {Bolt}: remaining arrival wait={RemainingMs:F1} ms, configured={DelaySeconds} s.",
                boltId, Math.Max(0, arrivalRemaining.TotalMilliseconds), _settings.ShootingArrivalDelaySeconds);
            if (arrivalRemaining > TimeSpan.Zero)
                await Task.Delay(arrivalRemaining, cancellationToken);
            _log?.LogInformation("Bolt timing {Bolt}: shooting feed ready.", boltId);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
                StopShooting(failure);
            }
            finally
            {
                passage.Cancel();
                if (boltPassed is not null)
                    await boltPassed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    internal async Task FinishFasteningAsync(
        FasteningHead head,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        _log?.LogInformation("Bolt {Head}: requesting vacuum OFF.", head);
        await SetVacuumAsync(head, false, cancellationToken);
        _log?.LogInformation("Bolt timing {Head}: vacuum OFF request completed, elapsed={ElapsedMs:F1} ms; requesting head UP.",
            head, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        started = Stopwatch.GetTimestamp();
        var raising = SetHeadDownAsync(head, false, cancellationToken);
        if (head == FasteningHead.Pickup)
            await Task.WhenAll(raising, Io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken));
        else
            await raising;
        _log?.LogInformation("Bolt timing {Head}: head UP confirmed, elapsed={ElapsedMs:F1} ms.",
            head, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private async Task ClearHeadAsync(
        FasteningHead head, CancellationToken cancellationToken, Guid? nextShootingBolt = null,
        double? retractZ = null, bool keepPickupTableDown = false)
    {
        var targetZ = retractZ ?? _settings.SafeZ;
        var boltId = ActiveBolt?.Id;
        var clearanceStarted = Stopwatch.GetTimestamp();
        await SetVacuumAsync(head, false, cancellationToken);
        _log?.LogInformation("Bolt timing {Bolt}/{Head}: vacuum OFF request completed, elapsed={ElapsedMs:F1} ms.",
            boltId, head, Stopwatch.GetElapsedTime(clearanceStarted).TotalMilliseconds);

        using var clearance = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var zStarted = Stopwatch.GetTimestamp();
        _log?.LogInformation("Bolt timing {Bolt}/{Head}: parallel head UP / retract Z={Z} begin.",
            boltId, head, targetZ);
        var moving = MoveZAsync(targetZ, clearance.Token);
        if (moving.IsCompleted)
            await moving;
        var headStarted = Stopwatch.GetTimestamp();
        var raising = head == FasteningHead.Pickup && !keepPickupTableDown
            ? Task.WhenAll(RaiseCylindersAsync(clearance.Token),
                Io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, clearance.Token))
            : RaiseCylindersAsync(clearance.Token);
        if (nextShootingBolt is { } nextId && !raising.IsFaulted && !raising.IsCanceled)
        {
            _log?.LogInformation("Bolt timing {Bolt}: starting shooting supply for next bolt {NextBolt} during head UP / Z retraction.",
                boltId, nextId);
            var supplyCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _shootingFeed = (nextId, supplyCancellation, ShootBoltAsync(supplyCancellation.Token, nextId));
        }
        var first = await Task.WhenAny(moving, raising);
        var firstFinished = Stopwatch.GetTimestamp();
        if (!first.IsCompletedSuccessfully)
            clearance.Cancel();
        // No next XY move or result publication until both operations have finished.
        await WaitForBothAsync(moving, raising);
        var finished = Stopwatch.GetTimestamp();
        _log?.LogInformation(
            "Bolt timing {Bolt}/{Head}: clearance complete; cylinder return={HeadMs:F1} ms, retract Z={Z} in {ZMs:F1} ms, parallel={ParallelMs:F1} ms, total including vacuum OFF={TotalMs:F1} ms.",
            boltId, head,
            Stopwatch.GetElapsedTime(headStarted, first == raising ? firstFinished : finished).TotalMilliseconds,
            targetZ, Stopwatch.GetElapsedTime(zStarted, first == moving ? firstFinished : finished).TotalMilliseconds,
            Stopwatch.GetElapsedTime(zStarted, finished).TotalMilliseconds,
            Stopwatch.GetElapsedTime(clearanceStarted, finished).TotalMilliseconds);
    }

    public async Task CheckReadyAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await ShootingHead.CheckReadyAsync(cancellationToken);
        await PickupHead.CheckReadyAsync(cancellationToken);
    }

    public async Task ResetHeadsAsync(CancellationToken cancellationToken = default)
    {
        List<Exception>? failures = null;
        foreach (var head in new[] { ShootingHead, PickupHead })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await head.ResetAsync(cancellationToken);
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException(UiText.Get("Bolt controller reset failed."), failures);
        }
    }

    public Task SetHeadDownAsync(
        FasteningHead head,
        bool down,
        CancellationToken cancellationToken = default)
    {
        var output = head switch
        {
            FasteningHead.Pickup => OutputIo.PickupHeadDown,
            FasteningHead.Shooting => OutputIo.ShootingHeadDown,
            _ => throw new ArgumentOutOfRangeException(nameof(head)),
        };
        return Io.SetOutputAndWaitAsync(output, down, cancellationToken);
    }

    public async Task RaiseCylindersAsync(CancellationToken cancellationToken = default)
    {
        await WaitForBothAsync(
            SetHeadDownAsync(FasteningHead.Pickup, false, cancellationToken),
            SetHeadDownAsync(FasteningHead.Shooting, false, cancellationToken));
    }

    private static async Task WaitForBothAsync(Task first, Task second)
    {
        var completed = Task.WhenAll(first, second);
        try
        {
            await completed;
        }
        catch when (completed.Exception is { InnerExceptions.Count: > 1 } failures)
        {
            throw failures;
        }
    }

    internal async Task WaitForBoltSupplyAsync(FasteningHead head, CancellationToken cancellationToken)
    {
        var boltDetected = head switch
        {
            FasteningHead.Pickup => InputIo.PickupFeederBoltDetected,
            FasteningHead.Shooting => InputIo.ShootingFeederBoltDetected,
            _ => throw new ArgumentOutOfRangeException(nameof(head)),
        };
        var changed = new AsyncAutoResetEvent();
        void OnBoltInputChanged(InputIo input, bool value)
        {
            if (input == boltDetected)
                changed.Set();
        }
        _feeder.Changed += changed.Set;
        Io.InputChanged += OnBoltInputChanged;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (true)
            {
                var detected = Io.GetInput(boltDetected);
                cancellationToken.ThrowIfCancellationRequested();
                var alarm = head == FasteningHead.Pickup
                    ? _feeder.PickupEmptyAlarm : _feeder.ShootingEmptyAlarm;
                // A ready shooting supply can finish; a new pickup still requires RESET after its alarm.
                if (alarm is not null && (head == FasteningHead.Pickup || !detected))
                    throw new MaintenanceStopException(
                        UiText.Get("Bolt supply stopped. Refill the feeder and RESET before resuming."), alarm);
                if (detected)
                    return;
                await changed.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            _feeder.Changed -= changed.Set;
            Io.InputChanged -= OnBoltInputChanged;
        }
    }

    public void StopShooting(Exception? operationFailure = null)
    {
        Exception? cleanupFailure = null;
        try
        {
            Io.SetOutput(OutputIo.ShootBolt, false);
        }
        catch (Exception exception)
        {
            cleanupFailure = exception;
        }
        try
        {
            Io.SetOutput(OutputIo.ShootingEscapeForward, false);
        }
        catch (Exception exception)
        {
            cleanupFailure = cleanupFailure is null ? exception : new AggregateException(cleanupFailure, exception);
        }
        if (cleanupFailure is not null)
            throw operationFailure is null ? cleanupFailure : new AggregateException(operationFailure, cleanupFailure);
    }

    public void StopIoStart(FasteningHead head)
    {
        Io.SetOutput(
            head == FasteningHead.Pickup ? OutputIo.PickupBoltStart : OutputIo.ShootingBoltStart,
            false);
    }

    public async Task SetVacuumAsync(
        FasteningHead head,
        bool on,
        CancellationToken cancellationToken)
    {
        var output = head == FasteningHead.Pickup
            ? OutputIo.PickupHeadVacuumPump
            : OutputIo.ShootingHeadVacuumPump;
        cancellationToken.ThrowIfCancellationRequested();
        Io.SetOutput(output, on);
        if (head == FasteningHead.Pickup)
            await Io.WaitForInputAsync(InputIo.PickupHeadVacuumDetected, on, cancellationToken, requireCurrent: true);
    }

    public async Task<bool> HomeAxisAsync(MotionAxis axis, CancellationToken cancellationToken = default)
    {
        if (axis != MotionAxis.Z)
            EnsureCanMoveHorizontal(cancellationToken);
        return await _motion.HomeAsync(axis, _settings.Motion.Home(axis).SearchSpeed, cancellationToken);
    }

    public async Task<bool> HomeHorizontalAsync(CancellationToken cancellationToken = default)
    {
        EnsureCanMoveHorizontal(cancellationToken);
        return await _motion.HomeHorizontalAsync(
            _settings.Motion.HorizontalHome.SearchSpeed,
            cancellationToken);
    }

    public async Task MoveToXYAsync(double x, double y, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var safeZ = _settings.SafeZ;
        EnsureCanMoveHorizontal(cancellationToken);
        await MoveZAsync(safeZ, cancellationToken);
        var safeZFinished = Stopwatch.GetTimestamp();
        EnsureCanMoveHorizontal(cancellationToken);
        await _motion.MoveToXYAsync(x, y, _settings.Motion.HorizontalSpeed, cancellationToken);
        if (ActiveBolt is { } bolt)
            _log?.LogInformation("Bolt timing {Bolt}: travel Z={SafeZ} in {ZMs:F1} ms; XY=({X}, {Y}) in {XyMs:F1} ms.",
                bolt.Id, safeZ, Stopwatch.GetElapsedTime(started, safeZFinished).TotalMilliseconds,
                x, y, Stopwatch.GetElapsedTime(safeZFinished).TotalMilliseconds);
    }

    public Task MoveZAsync(double z, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_motion.GetAxisState(MotionAxis.Z).Homed)
            throw new MotionInterlockException(UiText.Get("Home fastening Z before moving to a taught height."));
        return _motion.MoveAxisAsync(MotionAxis.Z, z, _settings.Motion.ZSpeed, cancellationToken);
    }

    public async Task ReturnFromPickupAsync(CancellationToken cancellationToken = default)
    {
        var boltId = ActiveBolt?.Id;
        var returnStarted = Stopwatch.GetTimestamp();
        await MoveZAsync(_settings.SafeZ, cancellationToken);
        await RaiseCylindersAsync(cancellationToken);
        await Io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
        _log?.LogInformation("Bolt timing {Bolt}: return from feeder to Safe Z, elapsed={ElapsedMs:F1} ms.",
            boltId, Stopwatch.GetElapsedTime(returnStarted).TotalMilliseconds);
    }

    public async Task MoveToTeachingPositionAsync(
        TeachingPosition point,
        AxisPosition position,
        CancellationToken cancellationToken = default)
    {
        switch (point)
        {
            case { Target: TeachingTarget.BoltPickup }:
                if (!point.HasPosition)
                    throw new MotionInterlockException(UiText.Get("Record the teaching position before moving."));
                await MovePickupAsync(position, boltStage: null, cancellationToken);
                break;
            case { Target: TeachingTarget.BoltPosition, Bolt: not null }:
            {
                var head = point.Bolt.Head;
                _log?.LogInformation(
                    "Bolt teaching Move To: {Target}, bolt {Bolt}, {Head}; target X={X}, Y={Y}, Z={Z}; Safe Z={SafeZ}.",
                    point.Target, point.Bolt?.Id, head, position.X, position.Y, position.Z, _settings.SafeZ);
                if (!point.HasPosition)
                    throw new MotionInterlockException(UiText.Get("Record the teaching position before moving."));
                var tableDown = head == FasteningHead.Pickup;
                EnsureCanMoveHorizontal(cancellationToken);
                await MoveZAsync(_settings.SafeZ, cancellationToken);
                EnsureCanMoveHorizontal(cancellationToken);
                var expectedTable = PickupTablePosition;
                if (expectedTable == StationCylinderState.Between
                    || !tableDown && (expectedTable != StationCylinderState.Up || Io.GetOutput(OutputIo.PickupTableDown)))
                {
                    await Io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
                    expectedTable = StationCylinderState.Up;
                }
                using var move = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                void CheckTeachingClearance()
                {
                    if (!IsHorizontalMoveAllowed
                        || PickupTablePosition != expectedTable)
                        OperationCancellation.CancelIfNotDisposed(move);
                }

                Changed += CheckTeachingClearance;
                try
                {
                    CheckTeachingClearance();
                    EnsureCanMoveHorizontal(move.Token);
                    _log?.LogInformation("Bolt teaching Move To: requesting XY, X={X}, Y={Y}.", position.X, position.Y);
                    await _motion.MoveToXYAsync(position.X, position.Y, _settings.Motion.HorizontalSpeed, move.Token);
                    Changed -= CheckTeachingClearance;
                    await PositionCylindersAtXyAsync(tableDown, pickupHeadDown: false, move.Token);
                    expectedTable = tableDown ? StationCylinderState.Down : StationCylinderState.Up;
                    Changed += CheckTeachingClearance;
                    CheckTeachingClearance();
                    EnsureCanMoveHorizontal(move.Token);
                    await MoveZAsync(position.Z, move.Token);
                    move.Token.ThrowIfCancellationRequested();
                    _log?.LogInformation("Bolt teaching Move To: target Z completed.");
                }
                catch (OperationCanceledException) when (move.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new MotionInterlockException(
                        UiText.Format($"Keep both fastening heads up and the pickup table {(tableDown ? "down" : "up")} while moving to the teaching position."));
                }
                finally
                {
                    Changed -= CheckTeachingClearance;
                }
                break;
            }
            case { Mode: TeachMode.XYOnly }:
                await MoveToXYAsync(position.X, position.Y, cancellationToken);
                break;
            case { Mode: TeachMode.ZOnly }:
                await MoveZAsync(position.Z, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(point));
        }
    }

    public Task AdjustAxisAsync(
        MotionAxis axis,
        double position,
        double velocity,
        CancellationToken cancellationToken = default)
    {
        return _motion.AdjustAxisAsync(axis, position, velocity, cancellationToken);
    }

    public Task JogAsync(MotionAxis axis, double velocity, CancellationToken cancellationToken = default)
    {
        return _motion.JogAsync(axis, velocity, cancellationToken);
    }

    private async Task MovePickupAsync(AxisPosition position, BoltFasteningStage? boltStage, CancellationToken cancellationToken)
    {
        var atFeeder = boltStage is null;
        var keepHeadUp = boltStage == BoltFasteningStage.Preliminary && _settings.PickupPreliminaryKeepHeadUp;
        var started = Stopwatch.GetTimestamp();
        if (atFeeder)
            await RaiseCylindersAsync(cancellationToken);
        else if (ShootingHeadPosition != StationCylinderState.Up)
            await SetHeadDownAsync(FasteningHead.Shooting, false, cancellationToken);
        await MoveZAsync(_settings.SafeZ, cancellationToken);
        if (keepHeadUp && (PickupHeadPosition != StationCylinderState.Up || Io.GetOutput(OutputIo.PickupHeadDown)))
            await SetHeadDownAsync(FasteningHead.Pickup, false, cancellationToken);
        var expectedHead = atFeeder || keepHeadUp ? StationCylinderState.Up : PickupHeadPosition;
        var expectedTable = PickupTablePosition;
        if (atFeeder)
        {
            var tableDown = Io.GetOutput(OutputIo.PickupTableDown);
            if (ActiveStage == BoltFasteningStage.Preliminary && tableDown)
                expectedTable = StationCylinderState.Down;
            else if (tableDown || expectedTable != StationCylinderState.Up)
            {
                await Io.SetOutputAndWaitAsync(OutputIo.PickupTableDown, false, cancellationToken);
                expectedTable = StationCylinderState.Up;
            }
        }
        using var move = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void CheckClearance()
        {
            if (!IsHorizontalMoveAllowed || PickupHeadPosition != expectedHead || PickupTablePosition != expectedTable
                || expectedTable is not (StationCylinderState.Up or StationCylinderState.Down))
                OperationCancellation.CancelIfNotDisposed(move);
        }
        IsPickupTravelActive = !atFeeder;
        Changed += CheckClearance;
        try
        {
            CheckClearance();
            move.Token.ThrowIfCancellationRequested();
            var xyStarted = Stopwatch.GetTimestamp();
            await _motion.MoveToXYAsync(position.X, position.Y, _settings.Motion.HorizontalSpeed, move.Token);
            var xyFinished = Stopwatch.GetTimestamp();
            if (boltStage == BoltFasteningStage.Preliminary)
            {
                _log?.LogInformation("Bolt timing {Bolt}: pickup XY=({X}, {Y}) in {XyMs:F1} ms.",
                    ActiveBolt?.Id, position.X, position.Y, Stopwatch.GetElapsedTime(xyStarted, xyFinished).TotalMilliseconds);
                move.Token.ThrowIfCancellationRequested();
                return;
            }
            Changed -= CheckClearance;
            await PositionCylindersAtXyAsync(tableDown: true, pickupHeadDown: !atFeeder, move.Token);
            expectedHead = atFeeder ? StationCylinderState.Up : StationCylinderState.Down;
            expectedTable = StationCylinderState.Down;
            Changed += CheckClearance;
            CheckClearance();
            move.Token.ThrowIfCancellationRequested();
            var zStarted = Stopwatch.GetTimestamp();
            await MoveZAsync(position.Z, move.Token);
            move.Token.ThrowIfCancellationRequested();
            _log?.LogInformation("Bolt timing {Bolt}: pickup move, feeder={AtFeeder}, XY=({X}, {Y}) {XyMs:F1} ms, cylinders={CylinderMs:F1} ms, Z={Z} {ZMs:F1} ms, total={TotalMs:F1} ms.",
                ActiveBolt?.Id, atFeeder, position.X, position.Y, Stopwatch.GetElapsedTime(xyStarted, xyFinished).TotalMilliseconds,
                Stopwatch.GetElapsedTime(xyFinished, zStarted).TotalMilliseconds, position.Z,
                Stopwatch.GetElapsedTime(zStarted).TotalMilliseconds, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MotionInterlockException(UiText.Format($"Head or table feedback was lost while positioning the {FasteningHead.Pickup} head."));
        }
        finally
        {
            Changed -= CheckClearance;
            IsPickupTravelActive = false;
        }
    }

    private async Task PositionCylindersAtXyAsync(bool tableDown, bool pickupHeadDown, CancellationToken token)
    {
        void SetIfNeeded(OutputIo output, bool down)
        {
            token.ThrowIfCancellationRequested();
            if (Io.GetOutput(output) != down)
                Io.SetOutput(output, down);
        }

        SetIfNeeded(OutputIo.ShootingHeadDown, false);
        await Io.WaitForOutputFeedbackAsync(OutputIo.ShootingHeadDown, false, token);
        SetIfNeeded(OutputIo.PickupTableDown, tableDown);
        SetIfNeeded(OutputIo.PickupHeadDown, pickupHeadDown);

        await Task.WhenAll(
            Io.WaitForOutputFeedbackAsync(OutputIo.PickupTableDown, tableDown, token),
            Io.WaitForOutputFeedbackAsync(OutputIo.PickupHeadDown, pickupHeadDown, token));
        if (Io.GetOutput(OutputIo.PickupTableDown) != tableDown
            || Io.GetOutput(OutputIo.PickupHeadDown) != pickupHeadDown
            || Io.GetOutput(OutputIo.ShootingHeadDown)
            || PickupTablePosition != (tableDown ? StationCylinderState.Down : StationCylinderState.Up)
            || PickupHeadPosition != (pickupHeadDown ? StationCylinderState.Down : StationCylinderState.Up)
            || ShootingHeadPosition != StationCylinderState.Up)
            throw new MotionInterlockException(UiText.Get("Fastening head or table feedback was lost."));
    }

    private void EnsureCanMoveHorizontal(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsHorizontalMoveAllowed)
        {
            throw new MotionInterlockException(UiText.Get("Raise both fastening heads before moving X/Y."));
        }
    }
}
